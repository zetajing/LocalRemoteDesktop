using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LocalRemoteDesktop.Utils
{
    /// <summary>
    /// 帧链路计时统计。定位「帧率只有 30」这类问题必须看每一环的实际耗时，
    /// 否则只能靠猜。每 5 秒把统计写进日志，不影响主流程。
    /// </summary>
    internal static class FrameDiagnostics
    {
        private const int ReportIntervalMilliseconds = 5000;

        private static readonly object SyncRoot = new object();
        private static readonly List<long> CaptureSamples = new List<long>();
        private static readonly List<long> SendSamples = new List<long>();
        private static readonly List<long> _acquireSamples = new List<long>();
        private static readonly List<long> _copySamples = new List<long>();
        private static readonly List<long> _encodeSamples = new List<long>();

        /// <summary>记录 DXGI 取帧阶段耗时。</summary>
        internal static void RecordAcquire(long ms)
        {
            lock (SyncRoot)
                _acquireSamples.Add(ms);
        }

        /// <summary>记录 GPU→CPU 像素拷贝阶段耗时。</summary>
        internal static void RecordCopy(long ms)
        {
            lock (SyncRoot)
                _copySamples.Add(ms);
        }

        /// <summary>记录 JPEG 编码阶段耗时。</summary>
        internal static void RecordEncode(long ms)
        {
            lock (SyncRoot)
                _encodeSamples.Add(ms);
        }
        private static long _windowStartTicks;
        private static int _frameCount;
        private static long _pixelBytes;
        private static long _jpegBytes;
        private static string _captureMode;

        /// <summary>日志放在 exe 所在目录，便于现场直接找到，也不写进 C 盘用户目录。</summary>
        private static readonly string LogPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "frames.log");

        /// <summary>记录会话、采集方式和首帧结果，不写入图像内容。</summary>
        internal static void RecordEvent(string message)
        {
            lock (SyncRoot)
                AppendLog($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }

        internal static void SetCaptureMode(string mode)
        {
            lock (SyncRoot)
                _captureMode = mode;
        }

        /// <summary>只统计首帧亮度范围，区分源图纯白与显示失败，不保存桌面像素。</summary>
        internal static string DescribePixels(byte[] pixels, int width, int height)
        {
            int minimum = 255;
            int maximum = 0;
            int rowStep = Math.Max(1, height / 64);
            int columnStep = Math.Max(1, width / 64);
            for (int row = 0; row < height; row += rowStep)
            {
                for (int column = 0; column < width; column += columnStep)
                {
                    int offset = (row * width + column) * 4;
                    int brightness = (pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3;
                    minimum = Math.Min(minimum, brightness);
                    maximum = Math.Max(maximum, brightness);
                }
            }
            return $"亮度采样 {minimum}–{maximum}";
        }

        /// <summary>记录一帧的耗时。tiles 用于统计变化面积和压缩后的体积。</summary>
        internal static void Record(
            long captureMs,
            long sendMs,
            IList<Capture.ScreenCapture.TileInfo> tiles)
        {
            try
            {
                lock (SyncRoot)
                {
                    if (_windowStartTicks == 0)
                        _windowStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();

                    _frameCount++;
                    CaptureSamples.Add(captureMs);
                    SendSamples.Add(sendMs);

                    if (tiles != null)
                    {
                        foreach (var tile in tiles)
                        {
                            // 原图像素（BGRA 每像素 4 字节）与压缩后体积对比，
                            // 用来看脏矩形是否真的在省带宽。
                            _pixelBytes += (long)tile.Width * tile.Height * 4;
                            if (tile.JpegData != null)
                                _jpegBytes += tile.JpegData.Length;
                        }
                    }

                    var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _windowStartTicks)
                                    * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsedMs < ReportIntervalMilliseconds)
                        return;

                    WriteReport(elapsedMs);
                    Reset();
                }
            }
            catch (Exception ex)
            {
                // 诊断失败不能影响推流。
                System.Diagnostics.Debug.WriteLine(
                    $"[FrameDiagnostics] Record failed: {ex.Message}");
            }
        }

        private static void WriteReport(double elapsedMs)
        {
            if (_frameCount == 0)
                return;

            var seconds = elapsedMs / 1000.0;
            var fps = _frameCount / seconds;

            CaptureSamples.Sort();
            SendSamples.Sort();

            var builder = new StringBuilder();
            builder.AppendLine(
                $"{DateTime.Now:HH:mm:ss}  {seconds:F1}s  帧数={_frameCount}  " +
                $"采集帧率={fps:F1}fps  {_captureMode}");
            builder.AppendLine(
                $"  采集+编码: 平均={Average(CaptureSamples):F1}ms  " +
                $"中位={Percentile(CaptureSamples, 50)}ms  " +
                $"P95={Percentile(CaptureSamples, 95)}ms  最大={Max(CaptureSamples)}ms");
            builder.AppendLine(
                $"  发送入队:  平均={Average(SendSamples):F1}ms  " +
                $"中位={Percentile(SendSamples, 50)}ms  " +
                $"P95={Percentile(SendSamples, 95)}ms  最大={Max(SendSamples)}ms");

            if (_acquireSamples.Count > 0)
            {
                _acquireSamples.Sort();
                _copySamples.Sort();
                _encodeSamples.Sort();
                builder.AppendLine(
                    $"  阶段分解(中位): DXGI取帧={Percentile(_acquireSamples, 50)}ms  " +
                    $"CPU拷贝={Percentile(_copySamples, 50)}ms  " +
                    $"JPEG编码={Percentile(_encodeSamples, 50)}ms");
            }

            if (_pixelBytes > 0)
            {
                var ratio = _jpegBytes * 100.0 / _pixelBytes;
                builder.AppendLine(
                    $"  数据量: 原始={_pixelBytes / 1024.0:F0}KB  " +
                    $"压缩后={_jpegBytes / 1024.0:F0}KB  压缩比={ratio:F1}%  " +
                    $"带宽≈{_jpegBytes / 1024.0 / seconds:F0}KB/s");
            }

            AppendLog(builder.ToString());
        }

        private static void AppendLog(string message)
        {
            try
            {
                File.AppendAllText(LogPath, message, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[FrameDiagnostics] Write failed: {ex.Message}");
            }
        }

        private static void Reset()
        {
            CaptureSamples.Clear();
            SendSamples.Clear();
            _acquireSamples.Clear();
            _copySamples.Clear();
            _encodeSamples.Clear();
            _windowStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _frameCount = 0;
            _pixelBytes = 0;
            _jpegBytes = 0;
        }

        private static double Average(List<long> values)
        {
            if (values.Count == 0)
                return 0;

            long sum = 0;
            foreach (var v in values)
                sum += v;
            return sum / (double)values.Count;
        }

        private static long Percentile(List<long> sorted, int percentile)
        {
            if (sorted.Count == 0)
                return 0;

            var index = (int)Math.Ceiling(sorted.Count * percentile / 100.0) - 1;
            return sorted[Math.Max(0, Math.Min(sorted.Count - 1, index))];
        }

        private static long Max(List<long> sorted)
            => sorted.Count == 0 ? 0 : sorted[sorted.Count - 1];
    }
}
