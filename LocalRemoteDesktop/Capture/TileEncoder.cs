using System;
using System.Collections.Generic;
using System.IO;
using LocalRemoteDesktop.Models;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>
    /// 单个 128x128 分块的内容分析和编码。每个并行工作槽独占一个实例，
    /// 复用一套临时缓冲，避免为每个分块长期保留图片或反复分配大数组。
    /// </summary>
    internal sealed class TileEncoder : IDisposable
    {
        // ClearType 子像素抗锯齿和彩色细线会产生数百种边缘颜色；256 色阈值会把代码编辑器误判成图片走 JPEG。
        // 提高到 1024 色：覆盖抗锯齿文字和表格，而照片/视频/随机噪点分块仍远超该阈值。
        private const int MaxLosslessColors = 1024;
        private const int MinPngPixels = 1024;

        private readonly ImageEncoder _image_encoder;
        private readonly MemoryStream _scratch = new MemoryStream(64 * 1024);
        private readonly HashSet<int> _colors = new HashSet<int>();
        private byte[] _bgr = new byte[128 * 128 * 3];
        private bool _has_reported_444_fallback;

        internal TileEncoder(ImageEncoder image_encoder)
        {
            _image_encoder = image_encoder ?? throw new ArgumentNullException(nameof(image_encoder));
        }

        internal ImageEncoder ImageEncoder => _image_encoder;

        /// <summary>
        /// 编码一个分块，数据追加到 output 末尾。
        /// isRepair=true 表示静止修复：高清/原画模式输出无损，流畅模式输出高质量 4:4:4 JPEG。
        /// </summary>
        internal ScreenCapture.TileInfo EncodeTile(byte[] pixels, int full_width, int x, int y,
            int width, int height, ImageQualityMode mode, int jpeg_quality, int high_jpeg_quality,
            bool is_repair, uint tile_version, MemoryStream output,
            out bool is_lossy, out bool actual_444)
        {
            if (pixels == null || width <= 0 || height <= 0)
                throw new InvalidDataException("分块尺寸无效");

            is_lossy = false;
            actual_444 = false;
            TileEncoding encoding;
            int data_offset;
            int data_length;

            if (IsSolidColor(pixels, full_width, x, y, width, height, out byte blue, out byte green, out byte red))
            {
                encoding = TileEncoding.SolidColor;
                data_offset = (int)output.Position;
                output.WriteByte(blue);
                output.WriteByte(green);
                output.WriteByte(red);
                data_length = 3;
            }
            else if (mode == ImageQualityMode.Smooth && !is_repair)
            {
                bool jpeg_ok = EncodeJpeg(pixels, full_width, x, y, width, height, jpeg_quality, false,
                    output, out data_offset, out data_length, out actual_444);
                encoding = jpeg_ok ? TileEncoding.Jpeg : TileEncoding.RawBgr24;
                is_lossy = jpeg_ok;
            }
            else if (mode == ImageQualityMode.Smooth && is_repair)
            {
                // 流畅模式静止后用高质量 4:4:4 补图；4:4:4 不可用时明确记录并回退 4:2:0。
                bool jpeg_ok = EncodeJpeg(pixels, full_width, x, y, width, height, high_jpeg_quality,
                    true, output, out data_offset, out data_length, out actual_444);
                encoding = jpeg_ok ? TileEncoding.Jpeg : TileEncoding.RawBgr24;
                is_lossy = jpeg_ok;
            }
            else if (mode == ImageQualityMode.HighDefinition && !is_repair &&
                     CountDistinctColors(pixels, full_width, x, y, width, height) > MaxLosslessColors)
            {
                bool jpeg_ok = EncodeJpeg(pixels, full_width, x, y, width, height, jpeg_quality, true,
                    output, out data_offset, out data_length, out actual_444);
                encoding = jpeg_ok ? TileEncoding.Jpeg : TileEncoding.RawBgr24;
                is_lossy = jpeg_ok;
            }
            else
            {
                encoding = EncodeLossless(pixels, full_width, x, y, width, height, output,
                    out data_offset, out data_length);
            }

            return new ScreenCapture.TileInfo
            {
                X = x,
                Y = y,
                Width = width,
                Height = height,
                Encoding = encoding,
                TileVersion = tile_version,
                IsRepair = is_repair,
                JpegData = output.GetBuffer(),
                JpegLength = data_length,
                DataOffset = data_offset,
                IsLossy = is_lossy,
                Actual444 = actual_444,
            };
        }

        private bool EncodeJpeg(byte[] pixels, int full_width, int x, int y, int width, int height,
            int quality, bool requested_444, MemoryStream output,
            out int data_offset, out int data_length, out bool actual_444)
        {
            _scratch.SetLength(0);
            _scratch.Position = 0;
            bool succeeded = false;
            actual_444 = false;
            try
            {
                succeeded = _image_encoder.EncodeJpeg(pixels, full_width, x, y, width, height,
                    quality, requested_444, _scratch, out actual_444);
            }
            catch (Exception ex)
            {
                Utils.FrameDiagnostics.RecordEvent("JPEG 编码异常，回退无损分块：" + ex.Message);
                succeeded = false;
            }

            if (succeeded && _scratch.Length > 0)
            {
                if (requested_444 && !actual_444 && !_has_reported_444_fallback)
                {
                    _has_reported_444_fallback = true;
                    Utils.FrameDiagnostics.RecordEvent("JPEG 4:4:4 不可用，高清模式实际回退 4:2:0");
                }
                data_offset = (int)output.Position;
                data_length = (int)_scratch.Length;
                output.Write(_scratch.GetBuffer(), 0, data_length);
                return true;
            }

            // 编码器彻底失败时不能丢画面，退回 Raw 无损分块，至少保证内容到达。
            data_length = width * height * 3;
            data_offset = (int)output.Position;
            CopyBgr24(pixels, full_width, x, y, width, height);
            output.Write(_bgr, 0, data_length);
            actual_444 = false;
            return false;
        }

        private TileEncoding EncodeLossless(byte[] pixels, int full_width, int x, int y, int width,
            int height, MemoryStream output, out int data_offset, out int data_length)
        {
            int raw_length = checked(width * height * 3);
            CopyBgr24(pixels, full_width, x, y, width, height);
            data_offset = (int)output.Position;

            if (width * height >= MinPngPixels)
            {
                _scratch.SetLength(0);
                _scratch.Position = 0;
                try
                {
                    if (_image_encoder.EncodePng(_bgr, width, height, _scratch) &&
                        _scratch.Length > 0 && _scratch.Length < raw_length)
                    {
                        data_length = (int)_scratch.Length;
                        output.Write(_scratch.GetBuffer(), 0, data_length);
                        return TileEncoding.Png;
                    }
                }
                catch (Exception ex)
                {
                    Utils.FrameDiagnostics.RecordEvent("PNG 编码异常，回退 Raw：" + ex.Message);
                }
            }

            data_length = raw_length;
            output.Write(_bgr, 0, raw_length);
            return TileEncoding.RawBgr24;
        }

        private bool IsSolidColor(byte[] pixels, int full_width, int x, int y, int width, int height,
            out byte blue, out byte green, out byte red)
        {
            int first = (y * full_width + x) * 4;
            blue = pixels[first];
            green = pixels[first + 1];
            red = pixels[first + 2];
            int first_rgb = blue | (green << 8) | (red << 16);
            for (int row = 0; row < height; row++)
            {
                int offset = ((y + row) * full_width + x) * 4;
                int end = offset + width * 4;
                for (; offset < end; offset += 4)
                {
                    int rgb = pixels[offset] | (pixels[offset + 1] << 8) | (pixels[offset + 2] << 16);
                    if (rgb != first_rgb)
                        return false;
                }
            }
            return true;
        }

        // 超过阈值立即返回，避免为照片/视频分块扫描全部像素并构建大集合。
        private int CountDistinctColors(byte[] pixels, int full_width, int x, int y, int width, int height)
        {
            _colors.Clear();
            int previous_rgb = -1;
            for (int row = 0; row < height; row++)
            {
                int offset = ((y + row) * full_width + x) * 4;
                int end = offset + width * 4;
                for (; offset < end; offset += 4)
                {
                    int rgb = pixels[offset] | (pixels[offset + 1] << 8) | (pixels[offset + 2] << 16);
                    // 文字背景中连续相同的颜色只查一次，保持原有的精确颜色计数和无损阈值。
                    if (rgb == previous_rgb)
                        continue;
                    previous_rgb = rgb;
                    _colors.Add(rgb);
                    if (_colors.Count > MaxLosslessColors)
                        return _colors.Count;
                }
            }
            return _colors.Count;
        }

        private void CopyBgr24(byte[] pixels, int full_width, int x, int y, int width, int height)
        {
            int length = checked(width * height * 3);
            if (_bgr.Length < length)
                _bgr = new byte[length];
            for (int row = 0; row < height; row++)
            {
                int source = ((y + row) * full_width + x) * 4;
                int destination = row * width * 3;
                int source_end = source + width * 4;
                for (; source < source_end; source += 4)
                {
                    _bgr[destination++] = pixels[source];
                    _bgr[destination++] = pixels[source + 1];
                    _bgr[destination++] = pixels[source + 2];
                }
            }
        }

        public void Dispose()
        {
            _scratch.Dispose();
            _image_encoder.Dispose();
        }
    }
}
