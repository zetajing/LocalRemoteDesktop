using System;
using System.Runtime.InteropServices;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>把桌面线性 scRGB 半精度浮点像素转换为 JPEG 编码器需要的 8 位 BGRA。</summary>
    internal sealed class HdrConverter
    {
        private readonly byte[] _srgb = new byte[ushort.MaxValue + 1];
        private short[] _row;

        internal HdrConverter(double whiteScale)
        {
            // 初始化时预计算每个 FP16 位模式，逐像素转换时只查表。
            // 负值、NaN 和极小的非规格化数保留为黑色，超出 SDR 白点的高光截为白色。
            const int FIRST_NORMAL = 0x0400;
            const int POSITIVE_INFINITY = 0x7C00;
            for (int bits = FIRST_NORMAL; bits < POSITIVE_INFINITY; bits++)
            {
                int exponent = (bits >> 10) - 15;
                double significand = 1.0 + (bits & 0x03FF) / 1024.0;
                double linear = Math.Min(1.0, significand * Math.Pow(2, exponent) / whiteScale);
                double srgb = linear <= 0.0031308
                    ? 12.92 * linear
                    : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;
                _srgb[bits] = (byte)Math.Round(srgb * 255);
            }
            _srgb[POSITIVE_INFINITY] = 255;
        }

        internal void CopyToBgra(IntPtr source, int rowPitch, byte[] pixels, int width,
            int left, int top, int right, int bottom)
        {
            // FP16 每像素 4 个 short，行尾可能有 GPU 对齐填充。
            if (_row == null || _row.Length < width * 4)
                _row = new short[width * 4];

            int channelCount = (right - left) * 4;
            for (int row = top; row < bottom; row++)
            {
                var sourceRow = IntPtr.Add(source, row * rowPitch + left * 4 * sizeof(short));
                Marshal.Copy(sourceRow, _row, 0, channelCount);
                int destination = (row * width + left) * 4;
                for (int i = 0; i < channelCount; i += 4)
                {
                    pixels[destination] = _srgb[(ushort)_row[i + 2]];
                    pixels[destination + 1] = _srgb[(ushort)_row[i + 1]];
                    pixels[destination + 2] = _srgb[(ushort)_row[i]];
                    pixels[destination + 3] = 255;
                    destination += 4;
                }
            }
        }
    }
}
