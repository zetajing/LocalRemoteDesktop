using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalRemoteDesktop.Capture;

// 用合成屏幕验证 WIC JPEG 4:4:4 / 4:2:0、PNG 无损编码和 GDI+ 回退，不采集真实桌面。
internal static partial class SessionTests
{
    private const int ENCODER_FULL_WIDTH = 1920;
    private const int ENCODER_FULL_HEIGHT = 1080;
    private const int ENCODER_REGION_X = 3;
    private const int ENCODER_REGION_Y = 5;
    private const int ENCODER_REGION_WIDTH = 257;
    private const int ENCODER_REGION_HEIGHT = 129;
    private const int ENCODER_JPEG_QUALITY = 90;

    private static readonly byte[][] ENCODER_TEST_COLORS = new byte[][]
    {
        new byte[] { 0, 0, 255 },
        new byte[] { 255, 0, 0 },
        new byte[] { 0, 200, 0 },
        new byte[] { 255, 0, 255 },
        new byte[] { 0, 255, 255 },
        new byte[] { 0, 128, 255 }
    };

    // 5x7 点阵字模，用于合成彩色小字（A-Z），每行用 0/1 表示笔画。
    private static readonly string[] ENCODER_TEST_FONT = new string[]
    {
        "01110/10001/10001/11111/10001/10001/10001",
        "11110/10001/10001/11110/10001/10001/11110",
        "01110/10001/10000/10000/10000/10001/01110",
        "11110/10001/10001/10001/10001/10001/11110",
        "11111/10000/10000/11110/10000/10000/11111",
        "11111/10000/10000/11110/10000/10000/10000",
        "01110/10001/10000/10111/10001/10001/01110",
        "10001/10001/10001/11111/10001/10001/10001",
        "01110/00100/00100/00100/00100/00100/01110",
        "00111/00010/00010/00010/00010/10010/01100",
        "10001/10010/10100/11000/10100/10010/10001",
        "10000/10000/10000/10000/10000/10000/11111",
        "10001/11011/10101/10101/10001/10001/10001",
        "10001/11001/10101/10011/10001/10001/10001",
        "01110/10001/10001/10001/10001/10001/01110",
        "11110/10001/10001/11110/10000/10000/10000",
        "01110/10001/10001/10001/10101/10010/01101",
        "11110/10001/10001/11110/10100/10010/10001",
        "01111/10000/10000/01110/00001/00001/11110",
        "11111/00100/00100/00100/00100/00100/00100",
        "10001/10001/10001/10001/10001/10001/01110",
        "10001/10001/10001/10001/10001/01010/00100",
        "10001/10001/10001/10101/10101/10101/01010",
        "10001/10001/01010/00100/01010/10001/10001",
        "10001/10001/01010/00100/00100/00100/00100",
        "11111/00001/00010/00100/01000/10000/11111"
    };

    private static void TestImageEncoder()
    {
        byte[] screen = BuildEncoderTestScreen(ENCODER_FULL_WIDTH, ENCODER_FULL_HEIGHT);
        using (var encoder = new ImageEncoder())
        {
            Check(encoder.IsWicAvailable, "WIC 不可用: " + encoder.Description);
            Check(!string.IsNullOrEmpty(encoder.Description), "缺少编码器描述");
            Console.WriteLine("INFO ImageEncoder: " + encoder.Description);

            bool expect_444 = encoder.IsJpeg444Supported;
            if (!expect_444)
                Console.WriteLine("WARN WIC 4:4:4 在本机不可用，仅验证 4:2:0 回退语义");
            var output = new MemoryStream();

            // 1. 局部区域 4:4:4 / 4:2:0：SOF0 采样因子、WPF 解码尺寸和彩色边缘保真。
            var watch = Stopwatch.StartNew();
            bool actual_444;
            bool ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X, ENCODER_REGION_Y,
                ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, ENCODER_JPEG_QUALITY, true, output, out actual_444);
            watch.Stop();
            Check(ok, "JPEG 4:4:4 编码失败: " + encoder.LastError);
            Check(encoder.LastError.Length == 0, "成功编码后 LastError 非空: " + encoder.LastError);
            Check(output.Position == output.Length, "编码后 output.Position 未位于末尾");
            byte[] jpeg_444 = output.ToArray();
            long jpeg_444_ms = watch.ElapsedMilliseconds;
            Check(actual_444 == expect_444, "actual444 与能力不一致: " + actual_444 + "/" + expect_444);
            string sampling_444 = ReadEncoderJpegSof0Sampling(jpeg_444);
            Check(sampling_444 == (expect_444 ? "11/11/11" : "22/11/11"),
                "444 输出采样因子异常: " + sampling_444);
            byte[] decoded_444 = DecodeEncoderImageToBgr24(jpeg_444, ENCODER_REGION_WIDTH,
                ENCODER_REGION_HEIGHT);
            double mae_444 = MeasureEncoderRegionMae(decoded_444, screen, ENCODER_FULL_WIDTH,
                ENCODER_REGION_X, ENCODER_REGION_Y, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT);

            watch.Restart();
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X, ENCODER_REGION_Y,
                ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, ENCODER_JPEG_QUALITY, false, output,
                out actual_444);
            watch.Stop();
            Check(ok, "JPEG 4:2:0 编码失败: " + encoder.LastError);
            Check(!actual_444, "4:2:0 编码错误返回 actual444=true");
            byte[] jpeg_420 = output.ToArray();
            long jpeg_420_ms = watch.ElapsedMilliseconds;
            Check(ReadEncoderJpegSof0Sampling(jpeg_420) == "22/11/11", "4:2:0 输出采样因子异常");
            byte[] decoded_420 = DecodeEncoderImageToBgr24(jpeg_420, ENCODER_REGION_WIDTH,
                ENCODER_REGION_HEIGHT);
            double mae_420 = MeasureEncoderRegionMae(decoded_420, screen, ENCODER_FULL_WIDTH,
                ENCODER_REGION_X, ENCODER_REGION_Y, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT);
            if (expect_444)
                Check(mae_444 < mae_420 * 0.75,
                    "4:4:4 保真未明显优于 4:2:0: MAE " + mae_444.ToString("F2") + " vs " + mae_420.ToString("F2"));

            // 2. 复用 output：预填垃圾后编码，结果必须只含本次有效 JPEG。
            output.SetLength(0);
            output.Position = 0;
            output.Write(new byte[4096], 0, 4096);
            bool reused_444;
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X, ENCODER_REGION_Y,
                ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, ENCODER_JPEG_QUALITY, false, output,
                out reused_444);
            Check(ok, "复用流编码失败: " + encoder.LastError);
            Check(output.Length == jpeg_420.Length,
                "复用流长度未清空: " + output.Length + " != " + jpeg_420.Length);
            CheckEncoderBytesEqual(jpeg_420, output.ToArray(), "复用流 JPEG 内容");

            // 3. 质量参数生效（同一实例切换质量）。
            bool quality_444;
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X, ENCODER_REGION_Y,
                ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, 30, true, output, out quality_444);
            Check(ok, "低质量编码失败: " + encoder.LastError);
            int size_q30 = (int)output.Length;
            Check(ReadEncoderJpegSof0Sampling(output.ToArray()) == (expect_444 ? "11/11/11" : "22/11/11"),
                "低质量 4:4:4 采样因子异常");
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X, ENCODER_REGION_Y,
                ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, 95, true, output, out quality_444);
            Check(ok, "高质量编码失败: " + encoder.LastError);
            int size_q95 = (int)output.Length;
            Check(ReadEncoderJpegSof0Sampling(output.ToArray()) == (expect_444 ? "11/11/11" : "22/11/11"),
                "高质量 4:4:4 采样因子异常");
            Check(size_q30 < size_q95, "质量参数未生效: q30=" + size_q30 + " q95=" + size_q95);

            // 4. 整宽区域（直接固定整屏缓冲区并偏移到 y 行）验证行偏移。
            const int strip_y = 100;
            const int strip_height = 64;
            bool strip_444;
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, 0, strip_y, ENCODER_FULL_WIDTH, strip_height,
                90, false, output, out strip_444);
            Check(ok, "整宽区域编码失败: " + encoder.LastError);
            byte[] strip_jpeg = output.ToArray();
            Check(ReadEncoderJpegSof0Sampling(strip_jpeg) == "22/11/11", "整宽区域采样因子异常");
            byte[] strip_decoded = DecodeEncoderImageToBgr24(strip_jpeg, ENCODER_FULL_WIDTH, strip_height);
            double strip_mae = MeasureEncoderRegionMae(strip_decoded, screen, ENCODER_FULL_WIDTH, 0, strip_y,
                ENCODER_FULL_WIDTH, strip_height);
            double strip_wrong_mae = MeasureEncoderRegionMae(strip_decoded, screen, ENCODER_FULL_WIDTH, 0, 0,
                ENCODER_FULL_WIDTH, strip_height);
            Check(strip_mae < 35, "整宽区域行偏移错误: MAE=" + strip_mae.ToString("F2"));
            Check(strip_mae < strip_wrong_mae, "整宽区域未按 y 偏移取行");

            // 5. 全屏 1920x1080 编码尺寸、耗时与 WPF 解码。
            watch.Restart();
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, 0, 0, ENCODER_FULL_WIDTH, ENCODER_FULL_HEIGHT,
                85, true, output, out actual_444);
            watch.Stop();
            Check(ok, "全屏 4:4:4 编码失败: " + encoder.LastError);
            byte[] full_444 = output.ToArray();
            long full_444_ms = watch.ElapsedMilliseconds;
            Check(actual_444 == expect_444, "全屏 actual444 不一致");
            Check(ReadEncoderJpegSof0Sampling(full_444) == (expect_444 ? "11/11/11" : "22/11/11"),
                "全屏 4:4:4 采样因子异常");
            DecodeEncoderImageToBgr24(full_444, ENCODER_FULL_WIDTH, ENCODER_FULL_HEIGHT);

            watch.Restart();
            ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, 0, 0, ENCODER_FULL_WIDTH, ENCODER_FULL_HEIGHT,
                85, false, output, out actual_444);
            watch.Stop();
            Check(ok, "全屏 4:2:0 编码失败: " + encoder.LastError);
            byte[] full_420 = output.ToArray();
            long full_420_ms = watch.ElapsedMilliseconds;
            Check(!actual_444 && ReadEncoderJpegSof0Sampling(full_420) == "22/11/11",
                "全屏 4:2:0 采样因子异常");
            DecodeEncoderImageToBgr24(full_420, ENCODER_FULL_WIDTH, ENCODER_FULL_HEIGHT);
            Console.WriteLine("INFO 1080p JPEG: 444={0}B/{1}ms 420={2}B/{3}ms", full_444.Length, full_444_ms,
                full_420.Length, full_420_ms);

            // 6. PNG 无损：局部奇数宽度图案、随机噪声（触发内部缓冲扩容）和 1x1 边界。
            byte[] region_bgr = ExtractEncoderBgr24(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X,
                ENCODER_REGION_Y, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT);
            output.SetLength(0);
            output.Position = 0;
            output.Write(new byte[2048], 0, 2048);
            watch.Restart();
            bool png_ok = encoder.EncodePng(region_bgr, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, output);
            watch.Stop();
            Check(png_ok, "PNG 局部编码失败: " + encoder.LastError);
            Check(output.Position == output.Length, "PNG 编码后 Position 未位于末尾");
            byte[] png_region = output.ToArray();
            long png_region_ms = watch.ElapsedMilliseconds;
            Check(png_region.Length > 8 && png_region[0] == 0x89 && png_region[1] == 0x50 &&
                png_region[2] == 0x4E && png_region[3] == 0x47, "PNG 文件头无效");
            byte[] png_region_decoded = DecodeEncoderImageToBgr24(png_region, ENCODER_REGION_WIDTH,
                ENCODER_REGION_HEIGHT);
            CheckEncoderBytesEqual(region_bgr, png_region_decoded, "PNG 局部像素");

            int noise_width = 640;
            int noise_height = 360;
            byte[] noise_bgr = new byte[noise_width * noise_height * 3];
            new Random(7).NextBytes(noise_bgr);
            watch.Restart();
            png_ok = encoder.EncodePng(noise_bgr, noise_width, noise_height, output);
            watch.Stop();
            Check(png_ok, "PNG 噪声图编码失败: " + encoder.LastError);
            byte[] png_noise = output.ToArray();
            long png_noise_ms = watch.ElapsedMilliseconds;
            Check(png_noise.Length > 256 * 1024, "PNG 噪声图未覆盖缓冲扩容场景: " + png_noise.Length);
            byte[] png_noise_decoded = DecodeEncoderImageToBgr24(png_noise, noise_width, noise_height);
            CheckEncoderBytesEqual(noise_bgr, png_noise_decoded, "PNG 噪声图像素");

            byte[] one_bgr = new byte[] { 10, 20, 30 };
            png_ok = encoder.EncodePng(one_bgr, 1, 1, output);
            Check(png_ok, "PNG 1x1 编码失败: " + encoder.LastError);
            CheckEncoderBytesEqual(one_bgr, DecodeEncoderImageToBgr24(output.ToArray(), 1, 1), "PNG 1x1 像素");
            Console.WriteLine("INFO PNG: region={0}B/{1}ms noise640x360={2}B/{3}ms", png_region.Length,
                png_region_ms, png_noise.Length, png_noise_ms);

            // 7. GDI+ 回退：通过内部入口 allow_wic=false 强制走回退路径（公开 API 语义不变）。
            MethodInfo core = typeof(ImageEncoder).GetMethod("EncodeJpegCore", PRIVATE);
            Check(core != null, "缺少 EncodeJpegCore 测试入口");
            output.SetLength(0);
            output.Position = 0;
            output.Write(new byte[2048], 0, 2048);
            object[] fallback_args = new object[]
            {
                screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X, ENCODER_REGION_Y, ENCODER_REGION_WIDTH,
                ENCODER_REGION_HEIGHT, ENCODER_JPEG_QUALITY, true, output, false, false
            };
            watch.Restart();
            bool fallback_ok = (bool)core.Invoke(encoder, fallback_args);
            watch.Stop();
            bool fallback_444 = (bool)fallback_args[10];
            byte[] fallback_jpeg = output.ToArray();
            long fallback_ms = watch.ElapsedMilliseconds;
            Check(fallback_ok, "GDI+ 回退编码失败: " + encoder.LastError);
            Check(!fallback_444, "GDI+ 回退错误返回 actual444=true");
            Check(ReadEncoderJpegSof0Sampling(fallback_jpeg) == "22/11/11", "GDI+ 回退采样因子不是 4:2:0");
            Check(fallback_jpeg[fallback_jpeg.Length - 2] == 0xFF &&
                fallback_jpeg[fallback_jpeg.Length - 1] == 0xD9, "GDI+ 回退输出尾部残留垃圾数据");
            byte[] fallback_decoded = DecodeEncoderImageToBgr24(fallback_jpeg, ENCODER_REGION_WIDTH,
                ENCODER_REGION_HEIGHT);
            double fallback_mae = MeasureEncoderRegionMae(fallback_decoded, screen, ENCODER_FULL_WIDTH,
                ENCODER_REGION_X, ENCODER_REGION_Y, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT);
            Check(fallback_mae < 60, "GDI+ 回退图像内容异常: MAE=" + fallback_mae.ToString("F2"));

            fallback_args[6] = 30;
            Check((bool)core.Invoke(encoder, fallback_args), "GDI+ 回退低质量编码失败");
            int fallback_q30 = (int)output.Length;
            fallback_args[6] = 95;
            Check((bool)core.Invoke(encoder, fallback_args), "GDI+ 回退高质量编码失败");
            int fallback_q95 = (int)output.Length;
            Check(fallback_q30 < fallback_q95,
                "GDI+ 回退质量参数未生效: " + fallback_q30 + " vs " + fallback_q95);

            // 8. 模拟 WIC 工厂失效：公开 EncodeJpeg 必须自动回退 GDI+ 并保留原因。
            using (var broken = new ImageEncoder())
            {
                object old_factory = Field(broken, "_wic_factory").GetValue(broken);
                Field(broken, "_wic_factory").SetValue(broken, null);
                if (old_factory != null)
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(old_factory);
                bool broken_444;
                bool broken_ok = broken.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X,
                    ENCODER_REGION_Y, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, ENCODER_JPEG_QUALITY,
                    true, output, out broken_444);
                byte[] broken_jpeg = output.ToArray();
                Check(broken_ok, "WIC 失效时未回退 GDI+: " + broken.LastError);
                Check(!broken_444, "WIC 失效回退后 actual444 应为 false");
                Check(ReadEncoderJpegSof0Sampling(broken_jpeg) == "22/11/11", "WIC 失效回退采样因子异常");
                Check(broken.LastError.Contains("回退"), "WIC 失效回退原因未记录: " + broken.LastError);
                DecodeEncoderImageToBgr24(broken_jpeg, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT);
            }

            // 9. PNG 失败路径：返回 false 并清空 output，调用方回退 RawBgr24。
            MethodInfo png_core = typeof(ImageEncoder).GetMethod("EncodePngCore", PRIVATE);
            Check(png_core != null, "缺少 EncodePngCore 测试入口");
            output.SetLength(0);
            output.Position = 0;
            output.Write(new byte[16], 0, 16);
            bool png_failed = (bool)png_core.Invoke(encoder, new object[]
            {
                region_bgr, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, output, false
            });
            Check(!png_failed, "禁用 WIC 时 PNG 应返回 false");
            Check(output.Length == 0 && output.Position == 0, "PNG 失败后 output 未清空");
            Check(encoder.LastError.Length > 0, "PNG 失败未记录原因");

            // 10. 参数校验：区域越界、BGR24 缓冲区不足必须明确抛异常。
            bool dummy_444;
            bool threw = false;
            try
            {
                encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_FULL_WIDTH - 10, 0, 20, 10, 85,
                    false, output, out dummy_444);
            }
            catch (ArgumentOutOfRangeException)
            {
                threw = true;
            }
            Check(threw, "区域越界未抛 ArgumentOutOfRangeException");
            threw = false;
            try
            {
                encoder.EncodePng(new byte[10], 4, 4, output);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Check(threw, "PNG 缓冲区不足未抛 ArgumentException");

            // 11. 同一实例连续复用：验证 COM 对象释放、缓冲复用和输出稳定。
            for (int i = 0; i < 60; i++)
            {
                bool loop_444;
                bool loop_ok = encoder.EncodeJpeg(screen, ENCODER_FULL_WIDTH, ENCODER_REGION_X,
                    ENCODER_REGION_Y, ENCODER_REGION_WIDTH, ENCODER_REGION_HEIGHT, 85, (i & 1) == 0,
                    output, out loop_444);
                Check(loop_ok, "连续 JPEG 编码失败 i=" + i + ": " + encoder.LastError);
                Check(loop_444 == (expect_444 && (i & 1) == 0), "连续编码采样不一致 i=" + i);
                if (i % 10 == 0)
                {
                    bool loop_png = encoder.EncodePng(region_bgr, ENCODER_REGION_WIDTH,
                        ENCODER_REGION_HEIGHT, output);
                    Check(loop_png, "连续 PNG 编码失败 i=" + i + ": " + encoder.LastError);
                }
            }
            Check(ReadEncoderJpegSof0Sampling(output.ToArray()) == "22/11/11", "连续编码后输出异常");

            Console.WriteLine("PASS ImageEncoder WIC={0} 444={1} region 444={2}B/{3}ms(MAE {4:F2}) " +
                "420={5}B/{6}ms(MAE {7:F2}) PNG={8}B/{9}ms GDI+={10}B/{11}ms", encoder.IsWicAvailable,
                encoder.IsJpeg444Supported, jpeg_444.Length, jpeg_444_ms, mae_444, jpeg_420.Length,
                jpeg_420_ms, mae_420, png_region.Length, png_region_ms, fallback_jpeg.Length, fallback_ms);
        }
    }

    // 合成 1920x1080 BGRA 整屏画面：浅色渐变底 + 彩色 1px 细线 + 彩色点阵小字 + 1px 彩色棋盘格。
    private static byte[] BuildEncoderTestScreen(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                pixels[offset] = (byte)(235 - (x * 20 / width));
                pixels[offset + 1] = (byte)(238 - (y * 20 / height));
                pixels[offset + 2] = 240;
                pixels[offset + 3] = 255;
            }
        }
        for (int k = 0; k < 40; k++)
        {
            int line_y = (k * 7 + 3) % height;
            byte[] color = ENCODER_TEST_COLORS[k % ENCODER_TEST_COLORS.Length];
            for (int x = 0; x < width; x++)
            {
                int offset = (line_y * width + x) * 4;
                pixels[offset] = color[0];
                pixels[offset + 1] = color[1];
                pixels[offset + 2] = color[2];
            }
            int line_x = (k * 11 + 2) % width;
            color = ENCODER_TEST_COLORS[(k + 3) % ENCODER_TEST_COLORS.Length];
            for (int y = 0; y < height; y++)
            {
                int offset = (y * width + line_x) * 4;
                pixels[offset] = color[0];
                pixels[offset + 1] = color[1];
                pixels[offset + 2] = color[2];
            }
        }
        for (int y = 20; y < 60; y++)
        {
            for (int x = 80; x < 140; x++)
            {
                int offset = (y * width + x) * 4;
                bool is_even = ((x + y) & 1) == 0;
                pixels[offset] = (byte)(is_even ? 0 : 255);
                pixels[offset + 1] = 0;
                pixels[offset + 2] = (byte)(is_even ? 255 : 0);
            }
        }
        string text = "REMOTE DESKTOP 444 TEST 0123456789";
        for (int line = 0; line < 4; line++)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == ' ')
                    continue;
                int glyph = ch >= 'A' && ch <= 'Z' ? ch - 'A' : 0;
                byte[] color = ENCODER_TEST_COLORS[(line + i) % ENCODER_TEST_COLORS.Length];
                DrawEncoderTestChar(pixels, width, height, 6 + i * 6, 66 + line * 10, glyph,
                    color[0], color[1], color[2]);
            }
        }
        return pixels;
    }

    private static void DrawEncoderTestChar(byte[] pixels, int full_width, int full_height, int origin_x,
        int origin_y, int glyph, byte blue, byte green, byte red)
    {
        string[] rows = ENCODER_TEST_FONT[glyph % ENCODER_TEST_FONT.Length].Split('/');
        for (int row = 0; row < 7; row++)
        {
            for (int col = 0; col < 5; col++)
            {
                if (rows[row][col] != '1')
                    continue;
                int x = origin_x + col;
                int y = origin_y + row;
                if (x < 0 || x >= full_width || y < 0 || y >= full_height)
                    continue;
                int offset = (y * full_width + x) * 4;
                pixels[offset] = blue;
                pixels[offset + 1] = green;
                pixels[offset + 2] = red;
                pixels[offset + 3] = 255;
            }
        }
    }

    // 解析 JPEG 的 SOF0 段，返回三个分量的采样因子字符串，如 "11/11/11" 或 "22/11/11"。
    private static string ReadEncoderJpegSof0Sampling(byte[] jpeg)
    {
        Check(jpeg.Length > 4 && jpeg[0] == 0xFF && jpeg[1] == 0xD8, "JPEG 缺少 SOI");
        int position = 2;
        while (position + 3 < jpeg.Length)
        {
            if (jpeg[position] != 0xFF)
            {
                position++;
                continue;
            }
            while (position < jpeg.Length && jpeg[position] == 0xFF)
                position++;
            if (position >= jpeg.Length)
                break;
            byte marker = jpeg[position++];
            if (marker == 0xD8 || marker == 0xD9 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                continue;
            if (position + 1 >= jpeg.Length)
                break;
            int segment_length = (jpeg[position] << 8) | jpeg[position + 1];
            if (segment_length < 2 || position + segment_length > jpeg.Length)
                break;
            if (marker == 0xC0)
            {
                Check(segment_length >= 8, "JPEG SOF0 段长度无效");
                int component_count = jpeg[position + 7];
                Check(component_count == 3, "JPEG 分量数异常: " + component_count);
                string sampling = string.Empty;
                for (int i = 0; i < component_count; i++)
                {
                    byte factor = jpeg[position + 9 + i * 3];
                    sampling += factor.ToString("X2");
                    if (i + 1 < component_count)
                        sampling += "/";
                }
                return sampling;
            }
            position += segment_length;
        }
        Check(false, "JPEG 未找到 SOF0 段");
        return string.Empty;
    }

    // 用 WPF 解码任意受支持格式（JPEG/PNG），校验尺寸并统一转换为 top-down BGR24。
    private static byte[] DecodeEncoderImageToBgr24(byte[] encoded, int expected_width, int expected_height)
    {
        using (var stream = new MemoryStream(encoded))
        {
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            Check(decoder.Frames.Count > 0, "解码结果没有图像帧");
            BitmapSource frame = decoder.Frames[0];
            Check(frame.PixelWidth == expected_width && frame.PixelHeight == expected_height,
                "解码尺寸错误: " + frame.PixelWidth + "x" + frame.PixelHeight + " != " + expected_width +
                "x" + expected_height);
            BitmapSource source = frame;
            if (frame.Format != PixelFormats.Bgr24)
                source = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
            byte[] pixels = new byte[expected_width * expected_height * 3];
            source.CopyPixels(pixels, expected_width * 3, 0);
            return pixels;
        }
    }

    private static double MeasureEncoderRegionMae(byte[] decoded_bgr24, byte[] full_bgra, int full_width,
        int x, int y, int width, int height)
    {
        long sum = 0;
        for (int row = 0; row < height; row++)
        {
            for (int col = 0; col < width; col++)
            {
                int decoded_offset = (row * width + col) * 3;
                int source_offset = ((y + row) * full_width + (x + col)) * 4;
                sum += Math.Abs(decoded_bgr24[decoded_offset] - full_bgra[source_offset]);
                sum += Math.Abs(decoded_bgr24[decoded_offset + 1] - full_bgra[source_offset + 1]);
                sum += Math.Abs(decoded_bgr24[decoded_offset + 2] - full_bgra[source_offset + 2]);
            }
        }
        return (double)sum / (width * height * 3);
    }

    private static byte[] ExtractEncoderBgr24(byte[] full_bgra, int full_width, int x, int y, int width,
        int height)
    {
        byte[] bgr24 = new byte[width * height * 3];
        for (int row = 0; row < height; row++)
        {
            for (int col = 0; col < width; col++)
            {
                int source_offset = ((y + row) * full_width + (x + col)) * 4;
                int dest_offset = (row * width + col) * 3;
                bgr24[dest_offset] = full_bgra[source_offset];
                bgr24[dest_offset + 1] = full_bgra[source_offset + 1];
                bgr24[dest_offset + 2] = full_bgra[source_offset + 2];
            }
        }
        return bgr24;
    }

    private static void CheckEncoderBytesEqual(byte[] expected, byte[] actual, string label)
    {
        Check(expected.Length == actual.Length, label + " 长度不一致: " + actual.Length + " != " + expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
                Check(false, label + " 第 " + i + " 字节不一致: " + actual[i] + " != " + expected[i]);
        }
    }
}
