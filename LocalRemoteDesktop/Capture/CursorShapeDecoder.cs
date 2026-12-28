using System;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>解码后的光标形状快照；更新时整体替换对象，供光标线程无锁读取。</summary>
    internal sealed class CursorShapeSnapshot
    {
        internal int Width;
        internal int Height;
        internal int HotspotX;
        internal int HotspotY;
        internal byte[] Bgra;
    }

    /// <summary>
    /// 把 DXGI Desktop Duplication 返回的三种光标形状转换为客户端可直接显示的 BGRA32 位图。
    /// 输入 buffer 为 DXGI 原始数据；输出按行紧密排列、top-down、非预乘 alpha。
    /// </summary>
    internal static class CursorShapeDecoder
    {
        internal const int SHAPE_MONOCHROME = 1;
        internal const int SHAPE_COLOR = 2;
        internal const int SHAPE_MASKED_COLOR = 4;
        private const int MAX_CURSOR_DIMENSION = 256;

        internal static byte[] Decode(int shape_type, int width, int height, int pitch, byte[] buffer, int length)
        {
            // DXGI 单色指针的高度包含上下两块等高的 AND 和 XOR 掩码。
            if (shape_type == SHAPE_MONOCHROME)
            {
                if (height % 2 != 0)
                    return null;
                height /= 2;
            }
            if (buffer == null || width <= 0 || height <= 0 || width > MAX_CURSOR_DIMENSION ||
                height > MAX_CURSOR_DIMENSION || pitch <= 0 || length <= 0 || length > buffer.Length)
                return null;

            if (shape_type == SHAPE_COLOR || shape_type == SHAPE_MASKED_COLOR)
            {
                if (pitch < width * 4 || length < (long)pitch * height)
                    return null;
                byte[] result = new byte[width * height * 4];
                bool has_alpha = false;
                for (int row = 0; row < height; row++)
                {
                    int source_row = row * pitch;
                    int dest_row = row * width * 4;
                    for (int col = 0; col < width; col++)
                    {
                        int s = source_row + col * 4;
                        int d = dest_row + col * 4;
                        byte blue = buffer[s];
                        byte green = buffer[s + 1];
                        byte red = buffer[s + 2];
                        byte alpha = buffer[s + 3];
                        if (shape_type == SHAPE_MASKED_COLOR)
                        {
                            // 掩码为 0 时 RGB 直接覆盖屏幕；为 0xFF 时是 XOR 反色，客户端无法直接叠加，按透明处理。
                            bool xor_pixel = alpha != 0;
                            result[d] = blue;
                            result[d + 1] = green;
                            result[d + 2] = red;
                            result[d + 3] = xor_pixel ? (byte)0 : (byte)255;
                        }
                        else
                        {
                            result[d] = blue;
                            result[d + 1] = green;
                            result[d + 2] = red;
                            result[d + 3] = alpha;
                            if (alpha != 0)
                                has_alpha = true;
                        }
                    }
                }
                if (shape_type == SHAPE_COLOR && !has_alpha)
                {
                    // 部分驱动给不透明彩色光标返回全 0 alpha，按不透明处理。
                    for (int i = 3; i < result.Length; i += 4)
                        result[i] = 255;
                }
                return result;
            }

            if (shape_type == SHAPE_MONOCHROME)
            {
                int row_bytes = ((width + 31) / 32) * 4;
                if (pitch < row_bytes || length < (long)pitch * height * 2)
                    return null;
                byte[] result = new byte[width * height * 4];
                int xor_base = pitch * height;
                for (int row = 0; row < height; row++)
                {
                    int and_row = row * pitch;
                    int xor_row = xor_base + row * pitch;
                    for (int col = 0; col < width; col++)
                    {
                        int byte_index = col >> 3;
                        int bit_mask = 1 << (7 - (col & 7));
                        bool and_bit = (buffer[and_row + byte_index] & bit_mask) != 0;
                        bool xor_bit = (buffer[xor_row + byte_index] & bit_mask) != 0;
                        int d = (row * width + col) * 4;
                        if (and_bit)
                        {
                            // AND=1 表示保留屏幕像素；典型箭头光标即透明区域。
                            result[d] = 0;
                            result[d + 1] = 0;
                            result[d + 2] = 0;
                            result[d + 3] = 0;
                        }
                        else
                        {
                            byte color = xor_bit ? (byte)255 : (byte)0;
                            result[d] = color;
                            result[d + 1] = color;
                            result[d + 2] = color;
                            result[d + 3] = 255;
                        }
                    }
                }
                return result;
            }

            return null;
        }
    }
}
