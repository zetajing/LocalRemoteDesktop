using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>
    /// DXGI Desktop Duplication 屏幕捕获 + 全帧 JPEG 编码
    ///
    /// 核心改进 vs 旧版 GDI BitBlt 方案：
    /// ┌─────────────────────┬──────────────┬─────────────────┐
    /// │       项目          │  旧版 (GDI)   │  新版 (DXGI)     │
    /// ├─────────────────────┼──────────────┼─────────────────┤
    /// │ 截屏延迟            │ ~38ms         │ ~8ms             │
    /// │ 变化检测            │ GetPixel 逐像素│ 全帧自动检测     │
    /// │ 纹理拷贝            │ CPU 内存       │ GPU 显存         │
    /// │ VSync 同步          │ 无            │ 自带             │
    /// │ 编码方式            │ Tile JPEG     │ 全帧 JPEG        │
    /// └─────────────────────┴──────────────┴─────────────────┘
    /// </summary>
    public class ScreenCapture : IDisposable
    {
        public const int TileSize = 128; // 保持兼容性（不再实际使用）

        public const int DefaultJpegQuality = 85;
        private const int MinJpegQuality = 10;
        private const int MaxJpegQuality = 100;

        private int _monitorIndex;
        private int _jpegQuality;
        private MemoryStream _reusableStream;
        private readonly object _captureLock = new object();
        private bool _disposed;

        private DXGICapture _dxgiCapture;
        private bool _firstFrame = true;
        private bool _hasReportedGdiError;
        private DateTime _nextDxgiRetryUtc = DateTime.MinValue;
        private static readonly TimeSpan DxgiRetryDelay = TimeSpan.FromSeconds(5);

        /// <summary>分辨率是否在上次捕获后改变</summary>
        public bool SizeChanged { get; private set; }

        /// <summary>重置尺寸变化标记</summary>
        public void ResetSizeChanged() => SizeChanged = false;

        /// <summary>
        /// 让下一次捕获必定产出完整画面。
        /// 新会话不能依赖「画面发生变化」来出图：静止桌面上 DXGI 不再交付新帧，
        /// 控制端会一直黑屏。清掉变化缓存后，下一次捕获按首帧处理。
        /// </summary>
        public void RequestFullFrame()
        {
            lock (_captureLock)
            {
                _firstFrame = true;
                SizeChanged = true;
            }
        }

        private ImageCodecInfo _jpegEncoder;
        private EncoderParameters _encoderParams;

        public class TileInfo
        {
            public int X { get; set; }
            public int Y { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public byte[] JpegData { get; set; }
        }

        public ScreenCapture(int jpegQuality = DefaultJpegQuality, int monitorIndex = 0)
        {
            _monitorIndex = monitorIndex;
            _jpegQuality = Math.Max(MinJpegQuality, Math.Min(MaxJpegQuality, jpegQuality));

            // 缓存 JPEG 编码器
            _jpegEncoder = Array.Find(ImageCodecInfo.GetImageEncoders(),
                e => e.FormatID == ImageFormat.Jpeg.Guid);
            _encoderParams = new EncoderParameters(1);
            _encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)_jpegQuality);
        }

        /// <summary>当前 JPEG 质量（10-100）</summary>
        public int JpegQuality => _jpegQuality;

        /// <summary>
        /// 运行时修改 JPEG 质量。编码器参数是复用的，改完立即对下一帧生效。
        /// </summary>
        public void SetJpegQuality(int quality)
        {
            var clamped = Math.Max(MinJpegQuality, Math.Min(MaxJpegQuality, quality));
            lock (_captureLock)
            {
                if (_jpegQuality == clamped)
                    return;

                _jpegQuality = clamped;
                _encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)_jpegQuality);
            }
        }

        /// <summary>切换到指定显示器</summary>
        public void SetMonitor(int index)
        {
            if (index < 0 || index >= System.Windows.Forms.Screen.AllScreens.Length)
                return;

            lock (_captureLock)
            {
                _monitorIndex = index;
                _dxgiCapture?.Dispose();
                _dxgiCapture = null;
                _firstFrame = true;
                _nextDxgiRetryUtc = DateTime.MinValue;
            }
        }

        /// <summary>获取当前捕获的显示器索引</summary>
        public int GetMonitorIndex() => _monitorIndex;

        /// <summary>
        /// 捕获屏幕变化并返回变化的 Tile 列表。
        /// 使用 DXGI 变化区域，无可用元数据时编码整屏。
        /// </summary>
        public List<TileInfo> CaptureChangedTiles()
        {
            return CaptureChangedTiles(out _, out _);
        }

        // 返回本次实际采集的尺寸，避免切屏后取到另一个显示器的分辨率。
        internal List<TileInfo> CaptureChangedTiles(out int width, out int height)
        {
            width = 0;
            height = 0;
            var result = new List<TileInfo>();
            if (_disposed) return result;

            lock (_captureLock)
            {
                // 1. 延迟初始化 DXGI
                if (_dxgiCapture == null || !_dxgiCapture.Initialized)
                {
                    DateTime now = DateTime.UtcNow;
                    if (now < _nextDxgiRetryUtc)
                        return FallbackCapture(out width, out height);

                    _dxgiCapture?.Dispose();
                    _dxgiCapture = new DXGICapture();
                    if (!_dxgiCapture.Initialize(_monitorIndex))
                    {
                        // DXGI 不可用时回退 GDI，并限流重试，避免每帧反复创建设备。
                        Utils.FrameDiagnostics.SetCaptureMode("GDI");
                        _dxgiCapture.Dispose();
                        _dxgiCapture = null;
                        _nextDxgiRetryUtc = now.Add(DxgiRetryDelay);
                        return FallbackCapture(out width, out height);
                    }

                    _nextDxgiRetryUtc = DateTime.MinValue;
                }

                // 2. 捕获帧。dirtyRect 是本帧的变化区域；空表示无法判断，按整屏处理。
                if (!_dxgiCapture.TryAcquireNextFrame(_firstFrame,
                    out byte[] pixels, out bool sizeChanged, out SharpDX.Mathematics.Interop.RawRectangle dirtyRect))
                {
                    // 静止桌面重连时 DXGI 可能只返回超时，用一次实时截图补齐底图。
                    return _firstFrame ? FallbackCapture(out width, out height) : result;
                }

                try
                {
                    width = _dxgiCapture.Width;
                    height = _dxgiCapture.Height;

                    if (width <= 0 || height <= 0)
                        return result;

                    // DXGI 已经用脏矩形判定了变化范围，不需要再做全屏像素采样。
                    // 首帧、分辨率变化、脏矩形不可用（空）三种情况按全帧编码。
                    var isFullFrame = _firstFrame || sizeChanged ||
                        dirtyRect.Right <= dirtyRect.Left || dirtyRect.Bottom <= dirtyRect.Top;

                    if (sizeChanged || _firstFrame)
                    {
                        SizeChanged = true;
                        Utils.FrameDiagnostics.RecordEvent($"被控端 DXGI 首帧 {width}x{height}，" +
                            Utils.FrameDiagnostics.DescribePixels(pixels, width, height));
                    }

                    if (isFullFrame)
                    {
                        var region = new SharpDX.Mathematics.Interop.RawRectangle
                        {
                            Left = 0,
                            Top = 0,
                            Right = width,
                            Bottom = height
                        };

                        byte[] jpeg = EncodeJpeg(pixels, width, height, region);
                        result.Add(new TileInfo
                        {
                            X = 0,
                            Y = 0,
                            Width = width,
                            Height = height,
                            JpegData = jpeg
                        });
                    }
                    else
                    {
                        byte[] jpeg = EncodeJpeg(pixels, width, height, dirtyRect);
                        result.Add(new TileInfo
                        {
                            X = dirtyRect.Left,
                            Y = dirtyRect.Top,
                            Width = dirtyRect.Right - dirtyRect.Left,
                            Height = dirtyRect.Bottom - dirtyRect.Top,
                            JpegData = jpeg
                        });
                    }

                    _firstFrame = false;
                }
                finally
                {
                    _dxgiCapture.ReleaseFrame();
                }
            }

            return result;
        }

        /// <summary>
        /// 将 BGRA32 像素数据中指定区域编码为 JPEG。
        /// 只编码脏矩形时，JPEG 体积和编码耗时都随区域面积下降。
        /// </summary>
        private byte[] EncodeJpeg(byte[] pixels, int width, int height, SharpDX.Mathematics.Interop.RawRectangle region)
        {
            int regionWidth = Math.Min(region.Right - region.Left, width - region.Left);
            int regionHeight = Math.Min(region.Bottom - region.Top, height - region.Top);
            if (regionWidth <= 0 || regionHeight <= 0)
                return Array.Empty<byte>();

            var encodeWatch = System.Diagnostics.Stopwatch.StartNew();

            using (var bmp = new Bitmap(regionWidth, regionHeight,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                var bmpData = bmp.LockBits(
                    new Rectangle(0, 0, regionWidth, regionHeight),
                    ImageLockMode.WriteOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                try
                {
                    int sourceStride = width * 4;
                    int regionStride = regionWidth * 4;

                    // 按行从整屏缓冲区中截取区域，行首偏移到 region.Left。
                    for (int y = 0; y < regionHeight; y++)
                    {
                        int sourceOffset = (region.Top + y) * sourceStride + region.Left * 4;
                        IntPtr destinationRow = IntPtr.Add(bmpData.Scan0, y * bmpData.Stride);
                        Marshal.Copy(pixels, sourceOffset, destinationRow, regionStride);
                    }
                }
                finally
                {
                    bmp.UnlockBits(bmpData);
                }

                var jpeg = JpegEncode(bmp);
                encodeWatch.Stop();
                Utils.FrameDiagnostics.RecordEncode(encodeWatch.ElapsedMilliseconds);
                return jpeg;
            }
        }

        /// <summary>将 Bitmap 编码为 JPEG 字节数组（复用 MemoryStream）</summary>
        private byte[] JpegEncode(Image image)
        {
            if (_reusableStream == null)
                _reusableStream = new MemoryStream();
            else
                _reusableStream.SetLength(0);

            image.Save(_reusableStream, _jpegEncoder, _encoderParams);
            return _reusableStream.ToArray();
        }

        /// <summary>GDI 回退捕获（当 DXGI 不可用时）</summary>
        private List<TileInfo> FallbackCapture(out int width, out int height)
        {
            width = 0;
            height = 0;
            var result = new List<TileInfo>();
            try
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                int idx = Math.Max(0, Math.Min(_monitorIndex, screens.Length - 1));
                var bounds = screens[idx].Bounds;
                width = bounds.Width;
                height = bounds.Height;

                using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size,
                        CopyPixelOperation.SourceCopy);

                    byte[] jpeg = JpegEncode(bmp);
                    result.Add(new TileInfo { X = 0, Y = 0, Width = width, Height = height, JpegData = jpeg });
                    if (_firstFrame || _hasReportedGdiError)
                    {
                        SizeChanged = true;
                        Utils.FrameDiagnostics.RecordEvent($"被控端 GDI 截图 {width}x{height}，JPEG {jpeg.Length} 字节");
                    }
                    _firstFrame = false;
                    _hasReportedGdiError = false;
                }
            }
            catch (Exception ex)
            {
                if (!_hasReportedGdiError)
                    Utils.FrameDiagnostics.RecordEvent($"被控端 GDI 截图失败：{ex.Message}");
                _hasReportedGdiError = true;
            }
            return result;
        }

        /// <summary>获取当前捕获的显示器尺寸</summary>
        public (int w, int h) GetScreenSize()
        {
            if (_dxgiCapture?.Initialized == true && _dxgiCapture.Width > 0)
                return (_dxgiCapture.Width, _dxgiCapture.Height);

            var bounds = GetCaptureBounds();
            return (bounds.Width, bounds.Height);
        }

        /// <summary>
        /// 当前捕获的显示器在桌面坐标系中的边界。鼠标坐标换算必须用它，
        /// 保证与画面来源是同一块屏，而不是主屏。
        /// </summary>
        public System.Drawing.Rectangle GetCaptureBounds()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0)
                return new System.Drawing.Rectangle(0, 0, 1, 1);

            int index = Math.Max(0, Math.Min(_monitorIndex, screens.Length - 1));
            return screens[index].Bounds;
        }

        /// <summary>获取系统显示器数量</summary>
        public static int GetMonitorCount()
            => System.Windows.Forms.Screen.AllScreens.Length;

        /// <summary>获取各显示器信息</summary>
        public static (int index, int left, int top, int width, int height, bool isPrimary)[] GetMonitorInfo()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            var result = new (int, int, int, int, int, bool)[screens.Length];
            for (int i = 0; i < screens.Length; i++)
            {
                var s = screens[i];
                result[i] = (i, s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height, s.Primary);
            }
            return result;
        }

        public void Dispose()
        {
            lock (_captureLock)
            {
                _disposed = true;
                _dxgiCapture?.Dispose();
                _dxgiCapture = null;
                _reusableStream?.Dispose();
                _reusableStream = null;
            }
        }
    }
}
