using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalRemoteDesktop;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Network;

// 高清画质协议、分块编码、静止修复与显示比例离线测试。不采集真实桌面。
internal static partial class SessionTests
{
    private const BindingFlags QUALITY_PRIVATE = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags QUALITY_STATIC = BindingFlags.Static | BindingFlags.NonPublic;

    private sealed class TestTile
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public TileEncoding Encoding;
        public uint Version;
        public byte[] Data;
    }

    private static byte[] BuildTileBatch(byte flags, int tile_size, uint frame_sequence,
        IList<TestTile> tiles)
    {
        int length = 16;
        foreach (var tile in tiles)
            length += 18 + tile.Data.Length;
        var data = new byte[length];
        data[0] = 1;
        data[1] = flags;
        Buffer.BlockCopy(BitConverter.GetBytes((ushort)tile_size), 0, data, 2, 2);
        Buffer.BlockCopy(BitConverter.GetBytes(frame_sequence), 0, data, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes((ushort)tiles.Count), 0, data, 8, 2);
        int cursor = 16;
        foreach (var tile in tiles)
        {
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)tile.X), 0, data, cursor, 2);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)tile.Y), 0, data, cursor + 2, 2);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)tile.Width), 0, data, cursor + 4, 2);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)tile.Height), 0, data, cursor + 6, 2);
            data[cursor + 8] = (byte)tile.Encoding;
            data[cursor + 9] = 0;
            Buffer.BlockCopy(BitConverter.GetBytes(tile.Version), 0, data, cursor + 10, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((uint)tile.Data.Length), 0, data, cursor + 14, 4);
            cursor += 18;
            Buffer.BlockCopy(tile.Data, 0, data, cursor, tile.Data.Length);
            cursor += tile.Data.Length;
        }
        return data;
    }

    private static TestTile SolidTile(int x, int y, int width, int height, byte blue, byte green,
        byte red, uint version)
    {
        return new TestTile
        {
            X = x, Y = y, Width = width, Height = height, Encoding = TileEncoding.SolidColor,
            Version = version, Data = new[] { blue, green, red },
        };
    }

    private static byte[] BuildPatternBgr(int width, int height, int seed)
    {
        var data = new byte[width * height * 3];
        var random = new Random(seed);
        random.NextBytes(data);
        return data;
    }

    private static byte[] EncodePngBgr(byte[] bgr, int width, int height)
    {
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, bgr, width * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using (var stream = new MemoryStream())
        {
            encoder.Save(stream);
            return stream.ToArray();
        }
    }

    private static byte[] EncodeJpegColor(int width, int height, byte blue, byte green, byte red)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            pixels[i * 4] = blue;
            pixels[i * 4 + 1] = green;
            pixels[i * 4 + 2] = red;
            pixels[i * 4 + 3] = 255;
        }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels,
            width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using (var stream = new MemoryStream())
        {
            encoder.Save(stream);
            return stream.ToArray();
        }
    }

    private static void PumpClient(ClientWindow window, int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(5);
        }
    }

    // 模拟真实接收线程：HandleTileBatch 在后台等待解码线程，UI 线程保持消息循环。
    private static void SendTileBatchOnBackground(ClientWindow window, byte[] payload)
    {
        Exception error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch, payload));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.IsBackground = true;
        thread.Start();
        while (thread.IsAlive)
        {
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(2);
        }
        thread.Join();
        if (error != null)
            throw new InvalidOperationException("background HandleTileBatch failed", error);
    }

    private static void WaitClient(ClientWindow window, Func<bool> condition, int timeout_ms, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeout_ms)
                Check(false, message);
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(5);
        }
    }

    private static void WaitClientIdle(ClientWindow window)
    {
        WaitClient(window, () =>
        {
            bool decoding = (bool)Field(window, "_isDecodingFrame").GetValue(window);
            object pending = Field(window, "_pendingFrame").GetValue(window);
            bool decoding_batch = (bool)Field(window, "_isDecodingBatch").GetValue(window);
            object queue = Field(window, "_batchQueue").GetValue(window);
            int queued = (int)queue.GetType().GetProperty("Count").GetValue(queue, null);
            return !decoding && pending == null && !decoding_batch && queued == 0;
        }, 3000, "client decode did not become idle");
        PumpClient(window, 20);
    }

    private static byte[] ReadCanvas(ClientWindow window, out int width, out int height)
    {
        byte[] pixels = null;
        int pixel_width = 0, pixel_height = 0;
        window.Dispatcher.Invoke(new Action(() =>
        {
            var canvas = (WriteableBitmap)Field(window, "_canvas").GetValue(window);
            Check(canvas != null, "canvas not created");
            pixel_width = canvas.PixelWidth;
            pixel_height = canvas.PixelHeight;
            pixels = new byte[pixel_width * pixel_height * 3];
            canvas.CopyPixels(pixels, pixel_width * 3, 0);
        }));
        width = pixel_width;
        height = pixel_height;
        return pixels;
    }

    private static void CheckBgrAt(byte[] canvas, int width, int x, int y, byte blue, byte green,
        byte red, int tolerance, string label)
    {
        int offset = (y * width + x) * 3;
        Check(Math.Abs(canvas[offset] - blue) <= tolerance &&
              Math.Abs(canvas[offset + 1] - green) <= tolerance &&
              Math.Abs(canvas[offset + 2] - red) <= tolerance,
            label + " color mismatch: actual=" + canvas[offset] + "," + canvas[offset + 1] + "," +
            canvas[offset + 2] + " expected=" + blue + "," + green + "," + red);
    }

    private static void TestScrollBacklog()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 0, 2, 0, 2 }));
            var initial = new List<TestTile>();
            for (int i = 0; i < 16; i++)
                initial.Add(SolidTile(i % 4 * 128, i / 4 * 128, 128, 128, 0, 0, 0, 1));
            SendTileBatchOnBackground(window, BuildTileBatch(11, 128, 1, initial));
            WaitClientIdle(window);

            // 画布顶部的工具栏只变一次，下方内容逐行平移。模拟 UI 暂时繁忙后追上最新画面。
            var frames = new List<ProtocolFrame>();
            byte[] expected = null;
            for (int step = 0; step < 40; step++)
            {
                var tiles = new List<TestTile>();
                uint version = (uint)step + 2;
                if (step == 0)
                    tiles.Add(SolidTile(0, 0, 128, 128, 77, 88, 99, version));
                expected = new byte[128 * 128 * 3];
                for (int row = 0; row < 128; row++)
                {
                    for (int col = 0; col < 128; col++)
                    {
                        int offset = (row * 128 + col) * 3;
                        expected[offset] = (byte)((row + step * 5) % 251);
                        expected[offset + 1] = (byte)col;
                        expected[offset + 2] = 37;
                    }
                }
                byte[] png = EncodePngBgr(expected, 128, 128);
                for (int i = 1; i < 16; i++)
                {
                    tiles.Add(new TestTile { X = i % 4 * 128, Y = i / 4 * 128, Width = 128, Height = 128,
                        Encoding = TileEncoding.Png, Data = png, Version = version });
                }
                frames.Add(new ProtocolFrame(FrameType.TileBatch, BuildTileBatch(8, 128, version, tiles)));
            }
            lock (Field(window, "_pendingFrameLock").GetValue(window))
            {
                foreach (var frame in frames)
                    Call(window, "HandleTileBatch", frame);
            }
            var watch = Stopwatch.StartNew();
            WaitClient(window, () => !(bool)Field(window, "_isDecodingBatch").GetValue(window), 5000, "scroll stall");
            double elapsed = watch.Elapsed.TotalMilliseconds;
            int width, height;
            var canvas = ReadCanvas(window, out width, out height);
            CheckBgrAt(canvas, width, 0, 0, 77, 88, 99, 0, "unique toolbar change");
            for (int i = 1; i < 16; i++)
            {
                for (int row = 0; row < 128; row++)
                {
                    int offset = ((i / 4 * 128 + row) * width + i % 4 * 128) * 3;
                    for (int j = 0; j < 128 * 3; j++)
                        Check(canvas[offset + j] == expected[row * 128 * 3 + j], "stale scrolling pixels");
                }
            }
            Check((long)Field(window, "_totalDisplayed").GetValue(window) == 3,
                "scroll backlog should display only the base, unique toolbar and latest update");
            Console.WriteLine("PASS scroll backlog 40 batches to WPF canvas {0:F2}ms, displayed={1}",
                elapsed, Field(window, "_totalDisplayed").GetValue(window));
            CheckWindowDrag(window);
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckWindowDrag(ClientWindow window)
    {
        // 提前触发一次控制端耗时报告，无需等待完整的 5 秒统计周期。
        long report_start = Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency;
        Field(window, "_batchReportStart").SetValue(window, report_start);
        // 拖动一块窗口，旧位置必须恢复背景。每个批次只有部分区域会被之后的更新覆盖。
        lock (Field(window, "_pendingFrameLock").GetValue(window))
        {
            for (int i = 1; i < 16; i++)
            {
                uint version = (uint)i + 42;
                var tiles = new List<TestTile>();
                if (i > 1)
                    tiles.Add(SolidTile((i - 1) % 4 * 128, (i - 1) / 4 * 128, 128, 128, 10, 20, 30, version));
                tiles.Add(SolidTile(i % 4 * 128, i / 4 * 128, 128, 128, 50, 60, 70, version));
                Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                    BuildTileBatch(8, 128, version, tiles)));
            }
        }
        WaitClientIdle(window);
        int width, height;
        var canvas = ReadCanvas(window, out width, out height);
        CheckBgrAt(canvas, width, 0, 0, 77, 88, 99, 0, "toolbar after drag");
        for (int i = 1; i < 15; i++)
            CheckBgrAt(canvas, width, i % 4 * 128, i / 4 * 128, 10, 20, 30, 0, "drag trail");
        CheckBgrAt(canvas, width, 511, 511, 50, 60, 70, 0, "drag destination");
        Check((long)Field(window, "_batchReportStart").GetValue(window) > report_start, "missing display timing report");
        Console.WriteLine("PASS drag destination, background restoration and unchanged toolbar");
    }

    private static void TestClientTileBatch()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 0, 1, 0, 1 })); // 256x256
            PumpClient(window, 30);

            byte[] raw = BuildPatternBgr(128, 128, 3);
            byte[] png = EncodePngBgr(BuildPatternBgr(128, 128, 5), 128, 128);
            byte[] jpeg = EncodeJpegColor(128, 128, 0, 200, 0);
            var first_batch = new List<TestTile>
            {
                SolidTile(0, 0, 128, 128, 10, 20, 30, 1),
                new TestTile { X = 128, Y = 0, Width = 128, Height = 128, Encoding = TileEncoding.RawBgr24,
                    Version = 1, Data = raw },
            };
            var second_batch = new List<TestTile>
            {
                new TestTile { X = 0, Y = 128, Width = 128, Height = 128, Encoding = TileEncoding.Png,
                    Version = 1, Data = png },
                new TestTile { X = 128, Y = 128, Width = 128, Height = 128, Encoding = TileEncoding.Jpeg,
                    Version = 1, Data = jpeg },
            };
            byte flags_first = 1 | 2;
            byte flags_second = 2 | 8;
            // 两个完整底图批次连续到达，第二个不能被第一个覆盖丢失。
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(flags_first, 128, 1, first_batch)));
            PumpClient(window, 15);
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(flags_second, 128, 1, second_batch)));
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == 1,
                3000, "full tile batch not displayed");
            WaitClientIdle(window);
            int width, height;
            var canvas = ReadCanvas(window, out width, out height);
            Check(width == 256 && height == 256, "batch canvas size");
            CheckBgrAt(canvas, width, 10, 10, 10, 20, 30, 0, "solid tile");
            for (int row = 0; row < 128; row++)
            {
                for (int col = 0; col < 128; col++)
                {
                    int canvas_offset = (row * width + 128 + col) * 3;
                    int raw_offset = (row * 128 + col) * 3;
                    Check(canvas[canvas_offset] == raw[raw_offset] &&
                          canvas[canvas_offset + 1] == raw[raw_offset + 1] &&
                          canvas[canvas_offset + 2] == raw[raw_offset + 2],
                        "raw tile pixel mismatch at row " + row + " col " + col);
                }
            }
            byte[] png_decoded = DecodeEncoderImageToBgr24(png, 128, 128);
            for (int row = 0; row < 128; row++)
            {
                for (int col = 0; col < 128; col++)
                {
                    int canvas_offset = ((row + 128) * width + col) * 3;
                    int png_offset = (row * 128 + col) * 3;
                    Check(canvas[canvas_offset] == png_decoded[png_offset] &&
                          canvas[canvas_offset + 1] == png_decoded[png_offset + 1] &&
                          canvas[canvas_offset + 2] == png_decoded[png_offset + 2],
                        "png tile pixel mismatch at row " + row + " col " + col);
                }
            }
            CheckBgrAt(canvas, width, 200, 200, 0, 200, 0, 12, "jpeg tile");
            Check((int)Field(window, "_needsFullFrame").GetValue(window) == 0, "full batch did not clear recovery");

            // 版本保护：先发版本 2 的 JPEG 局部更新，再发版本 1 的过期修复，必须丢弃。
            byte[] jpeg_red = EncodeJpegColor(128, 128, 0, 0, 220);
            var patch = new List<TestTile>
            {
                new TestTile { X = 0, Y = 0, Width = 128, Height = 128, Encoding = TileEncoding.Jpeg,
                    Version = 2, Data = jpeg_red },
            };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(8, 128, 2, patch)));
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == 2,
                3000, "patch not displayed");
            WaitClientIdle(window);
            canvas = ReadCanvas(window, out width, out height);
            CheckBgrAt(canvas, width, 10, 10, 0, 0, 220, 15, "new patch");

            var stale_repair = new List<TestTile>
            {
                SolidTile(0, 0, 128, 128, 0, 0, 255, 1),
            };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(4 | 8, 128, 3, stale_repair)));
            WaitClientIdle(window);
            canvas = ReadCanvas(window, out width, out height);
            CheckBgrAt(canvas, width, 10, 10, 0, 0, 220, 15, "stale repair applied");

            var current_repair = new List<TestTile>
            {
                SolidTile(0, 0, 128, 128, 0, 220, 0, 2),
            };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(4 | 8, 128, 4, current_repair)));
            WaitClientIdle(window);
            Check((long)Field(window, "_totalDisplayed").GetValue(window) == 2,
                "repair update must not increase displayed frame count");
            canvas = ReadCanvas(window, out width, out height);
            CheckBgrAt(canvas, width, 10, 10, 0, 220, 0, 0, "current repair");

            // 再次发送同版本修复必须被丢弃（该块已经无损）。
            var duplicate_repair = new List<TestTile>
            {
                SolidTile(0, 0, 128, 128, 255, 0, 0, 2),
            };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(4 | 8, 128, 5, duplicate_repair)));
            WaitClientIdle(window);
            canvas = ReadCanvas(window, out width, out height);
            CheckBgrAt(canvas, width, 10, 10, 0, 220, 0, 0, "duplicate repair");

            // 分辨率切换：旧尺寸画布与分块版本作废，新底图必须按新尺寸重建。
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 128, 0, 128, 0 }));
            PumpClient(window, 30);
            var resized = new List<TestTile> { SolidTile(0, 0, 128, 128, 9, 8, 7, 1) };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2 | 8, 128, 6, resized)));
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == 3,
                3000, "resized full batch not displayed");
            WaitClientIdle(window);
            canvas = ReadCanvas(window, out width, out height);
            Check(width == 128 && height == 128, "resized canvas size");
            CheckBgrAt(canvas, width, 10, 10, 9, 8, 7, 0, "resized full frame");
            Console.WriteLine("PASS tile batch full/partial, PNG/Raw/Solid/JPEG, resize and version guard");
        }
        finally
        {
            window.Close();
        }
    }

    private static byte[] BuildQualityState(QualityStateInfo state)
    {
        var description = System.Text.Encoding.UTF8.GetBytes(state.Description ?? string.Empty);
        var data = new byte[12 + description.Length];
        data[0] = 1;
        data[1] = (byte)state.Mode;
        data[2] = (byte)state.JpegQuality;
        data[3] = state.Chroma;
        data[4] = state.EncoderType;
        data[5] = state.Flags;
        data[6] = (byte)state.TileSize;
        Buffer.BlockCopy(BitConverter.GetBytes((ushort)state.StaticRefreshMilliseconds), 0, data, 7, 2);
        Buffer.BlockCopy(BitConverter.GetBytes((ushort)state.TargetFps), 0, data, 9, 2);
        data[11] = state.UpdateFlags;
        Buffer.BlockCopy(description, 0, data, 12, description.Length);
        return data;
    }

    private static void TestQualityNegotiation(TcpListener listener, int port)
    {
        // 1. 旧被控端只发 1 字节 SessionInfo：控制端不得发送 QualityRequest，仍能显示旧 JPEG。
        var legacy_window = new ClientWindow("127.0.0.1", port);
        try
        {
            var client = new RemoteClient();
            Field(legacy_window, "_client").SetValue(legacy_window, client);
            client.FrameReceived += frame => Call(legacy_window, "OnFrameReceived", frame);
            Check(client.Connect("127.0.0.1", port), "legacy negotiation connect");
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 300;
                var stream = peer.GetStream();
                WriteFrame(stream, ProtocolFrame.CreateSessionInfo(SessionPermissions.All));
                bool received_quality = false;
                try
                {
                    var frame = ProtocolFrame.ReadFrom(stream);
                    received_quality = frame.Type == FrameType.QualityRequest;
                }
                catch (IOException)
                {
                    // 预期：旧版服务端没有收到任何画质请求，读超时。
                }
                Check(!received_quality, "legacy server received QualityRequest");
                peer.ReceiveTimeout = 2000;
                WriteFrame(stream, new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 0, 1, 0, 1 }));
                var jpeg = EncodeJpegColor(256, 256, 30, 60, 90);
                WriteFrame(stream, ProtocolFrame.CreateTile(0, 0, 256, 256, jpeg));
                WaitClient(legacy_window, () => (long)Field(legacy_window, "_totalDisplayed").GetValue(legacy_window) >= 1,
                    3000, "legacy JPEG not displayed");
                WaitClientIdle(legacy_window);
                int lw, lh;
                var legacy_canvas = ReadCanvas(legacy_window, out lw, out lh);
                Check(lw == 256 && lh == 256, "legacy canvas size");
                CheckBgrAt(legacy_canvas, lw, 128, 128, 30, 60, 90, 15, "legacy JPEG");
                bool enabled = true;
                legacy_window.Dispatcher.Invoke(new Action(() =>
                    enabled = ((System.Windows.Controls.ComboBox)legacy_window.FindName("QualityCombo")).IsEnabled));
                Check(!enabled, "legacy server should disable quality selector");
            }
        }
        finally
        {
            legacy_window.Close();
        }

        // 2. 新被控端发 3 字节 SessionInfo：控制端发 QualityRequest，收到 QualityState 和分块底图后显示。
        var window = new ClientWindow("127.0.0.1", port);
        try
        {
            object settings = Field(window, "_settings").GetValue(window);
            var requested_mode = (ImageQualityMode)settings.GetType()
                .GetProperty("QualityMode", QUALITY_PRIVATE).GetValue(settings, null);
            int requested_quality = (int)settings.GetType()
                .GetMethod("GetRequestedJpegQuality", QUALITY_PRIVATE).Invoke(settings, null);
            var client = new RemoteClient();
            Field(window, "_client").SetValue(window, client);
            client.FrameReceived += frame => Call(window, "OnFrameReceived", frame);
            Check(client.Connect("127.0.0.1", port), "new negotiation connect");
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 3000;
                peer.SendTimeout = 3000;
                peer.NoDelay = true;
                var stream = peer.GetStream();
                WriteFrame(stream, new ProtocolFrame(FrameType.SessionInfo,
                    new byte[] { (byte)SessionPermissions.All, 1, 2 }));
                var request = ProtocolFrame.ReadFrom(stream);
                Check(request.Type == FrameType.QualityRequest && request.Payload.Length >= 3 &&
                    request.Payload[0] == 1 && request.Payload[1] == (byte)requested_mode &&
                    request.Payload[2] == requested_quality, "quality request payload");

                var state = new QualityStateInfo
                {
                    Mode = ImageQualityMode.HighDefinition,
                    JpegQuality = 95,
                    Chroma = QualityStateInfo.Chroma444,
                    EncoderType = QualityStateInfo.EncoderWic,
                    Flags = QualityStateInfo.FeaturesAll,
                    TileSize = 128,
                    StaticRefreshMilliseconds = 300,
                    TargetFps = 60,
                    Description = "WIC JPEG 4:4:4 Q95，静止后无损修复",
                };
                WriteFrame(stream, new ProtocolFrame(FrameType.QualityState, BuildQualityState(state)));
                WriteFrame(stream, new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 0, 1, 0, 1 }));
                var tiles = new List<TestTile>
                {
                    SolidTile(0, 0, 128, 128, 11, 22, 33, 5),
                    SolidTile(128, 0, 128, 128, 44, 55, 66, 5),
                    SolidTile(0, 128, 128, 128, 77, 88, 99, 5),
                    SolidTile(128, 128, 128, 128, 111, 122, 133, 5),
                };
                WriteFrame(stream, new ProtocolFrame(FrameType.TileBatch,
                    BuildTileBatch(1 | 2 | 8, 128, 1, tiles)));
                WriteFrame(stream, new ProtocolFrame(FrameType.TileEnd, Array.Empty<byte>()));
                WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) >= 1,
                    3000, "new protocol full frame not displayed");
                WaitClientIdle(window);
                int cw, ch;
                var canvas = ReadCanvas(window, out cw, out ch);
                Check(cw == 256 && ch == 256, "new protocol canvas size");
                CheckBgrAt(canvas, cw, 10, 10, 11, 22, 33, 0, "new protocol tile 0");
                CheckBgrAt(canvas, cw, 200, 200, 111, 122, 133, 0, "new protocol tile 3");
                string status = null;
                bool enabled = false;
                window.Dispatcher.Invoke(new Action(() =>
                {
                    status = ((System.Windows.Controls.TextBlock)window.FindName("QualityStatusText")).Text;
                    enabled = ((System.Windows.Controls.ComboBox)window.FindName("QualityCombo")).IsEnabled;
                }));
                Check(enabled && status.Contains("4:4:4"), "effective quality status: " + status);
                Check((int)Field(window, "_needsFullFrame").GetValue(window) == 0, "new full frame recovery flag");
            }
        }
        finally
        {
            window.Close();
        }
        Console.WriteLine("PASS legacy/new session negotiation, QualityState and first tiled frame");
    }

    private static void TestDisplayLayout()
    {
        var method = typeof(ClientWindow).GetMethod("CalculateDisplayLayout", QUALITY_STATIC);
        Check(method != null, "missing CalculateDisplayLayout");
        Func<double, double, bool, bool, bool, double, double[]> calc = (view_w, view_h, is_fit_arg,
            is_hd_fit_arg, is_one_to_one_arg, percent) =>
        {
            object[] args = { 1920, 1080, view_w, view_h, 1.5, 1.5, is_fit_arg, is_hd_fit_arg,
                is_one_to_one_arg, percent,
                0.0, 0.0, 0.0, 0.0 };
            method.Invoke(null, args);
            return new[] { (double)args[10], (double)args[11], (double)args[12], (double)args[13] };
        };
        var fit = calc(1280, 720, true, false, false, 0);
        Check(Math.Abs(fit[0] - 1280) < 0.01 && Math.Abs(fit[1] - 720) < 0.01, "fit size");
        var hd_fit = calc(1000, 1000, false, true, false, 0);
        Check(Math.Abs(hd_fit[0] - 1000) < 0.01 && Math.Abs(hd_fit[1] - 562.5) < 0.01, "hd fit size");
        // DPI 150%：1920x1080 远程像素在 WPF 中应为 1280x720 DIP，即 1:1 物理像素。
        var one_to_one = calc(1280, 720, false, false, true, 0);
        Check(Math.Abs(one_to_one[0] - 1280) < 0.01 && Math.Abs(one_to_one[1] - 720) < 0.01,
            "1:1 physical pixels at 150% DPI");
        var scroll = calc(1280, 720, false, false, true, 0);
        Check(Math.Abs(scroll[2] - 1280) < 0.01 && Math.Abs(scroll[3] - 720) < 0.01, "1:1 host size");
        var two_x = calc(1280, 720, false, false, false, 200);
        Check(Math.Abs(two_x[0] - 2560) < 0.01 && Math.Abs(two_x[1] - 1440) < 0.01 &&
            Math.Abs(two_x[2] - 2560) < 0.01, "200% zoom at 150% DPI");
        var small = calc(1280, 720, false, false, false, 75);
        Check(Math.Abs(small[0] - 960) < 0.01 && Math.Abs(small[1] - 540) < 0.01, "75% zoom at 150% DPI");

        // 1:1 时鼠标反向换算：DIP 坐标 (640,360) 对应远程像素 (960,540)。
        var map = typeof(ClientWindow).GetMethod("TryMapPointer", QUALITY_STATIC);
        object[] pointer = { new Point(640, 360), new Size(1280, 720), 1920, 1080, false, 0f, 0f };
        Check((bool)map.Invoke(null, pointer), "1:1 pointer mapping rejected");
        Check(Math.Round((float)pointer[5] * 1919) == 960 && Math.Round((float)pointer[6] * 1079) == 540,
            "1:1 pointer mapping mismatch");
        Console.WriteLine("PASS fit / 1:1 physical pixel / custom zoom layout and DPI pointer mapping");
    }

    private static object[] EncodeTestTile(object tile_encoder, MethodInfo encode, byte[] pixels,
        int x, int y, ImageQualityMode mode, bool repair)
    {
        var output = new MemoryStream();
        object[] args = { pixels, 256, x, y, 128, 128, mode, 95, 95, repair, 1u, output, false, false };
        var tile = (ScreenCapture.TileInfo)encode.Invoke(tile_encoder, args);
        tile.JpegData = output.ToArray();
        return new object[] { tile, args[12], args[13] };
    }

    private static void TestTileEncoderModes()
    {
        var encoder_type = typeof(ScreenCapture).Assembly.GetType("LocalRemoteDesktop.Capture.TileEncoder");
        Check(encoder_type != null, "missing TileEncoder");
        var image_encoder = new ImageEncoder();
        object tile_encoder = Activator.CreateInstance(encoder_type, QUALITY_PRIVATE, null,
            new object[] { image_encoder }, null);
        try
        {
            var encode = encoder_type.GetMethod("EncodeTile", QUALITY_PRIVATE);
            Check(encode != null, "missing EncodeTile");
            var pixels = new byte[256 * 256 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 240; pixels[i + 1] = 240; pixels[i + 2] = 240; pixels[i + 3] = 255;
            }
            // (0,0) 纯色； (128,0) 少量颜色文字/细线； (0,128) 随机噪声照片； (128,128) 渐变+噪声。
            for (int y = 0; y < 128; y++)
                for (int x = 0; x < 128; x++)
                {
                    int offset = ((y + 0) * 256 + x) * 4;
                    pixels[offset] = 12; pixels[offset + 1] = 34; pixels[offset + 2] = 56;
                }
            for (int y = 0; y < 128; y++)
            {
                for (int x = 0; x < 128; x++)
                {
                    int offset = ((y) * 256 + 128 + x) * 4;
                    bool line = y == 10 || x == 10 || (x + y == 100);
                    bool text = y >= 30 && y < 80 && x >= 20 && x < 100 && ((x / 3 + y / 5) % 4 == 0);
                    if (line || text)
                    {
                        pixels[offset] = 20; pixels[offset + 1] = 30; pixels[offset + 2] = 220;
                    }
                }
            }
            var random = new Random(11);
            for (int y = 128; y < 256; y++)
                for (int x = 0; x < 128; x++)
                {
                    int offset = (y * 256 + x) * 4;
                    pixels[offset] = (byte)random.Next(256);
                    pixels[offset + 1] = (byte)random.Next(256);
                    pixels[offset + 2] = (byte)random.Next(256);
                }
            for (int y = 128; y < 256; y++)
                for (int x = 128; x < 256; x++)
                {
                    int offset = (y * 256 + x) * 4;
                    pixels[offset] = (byte)(x - 128);
                    pixels[offset + 1] = (byte)(y - 128);
                    pixels[offset + 2] = (byte)((x + y) / 2);
                }

            var solid = EncodeTestTile(tile_encoder, encode, pixels, 0, 0, ImageQualityMode.HighDefinition, false);
            var solid_tile = (ScreenCapture.TileInfo)solid[0];
            Check(solid_tile.Encoding == TileEncoding.SolidColor && solid_tile.JpegData.Length == 3 &&
                solid_tile.JpegData[0] == 12 && solid_tile.JpegData[1] == 34 && solid_tile.JpegData[2] == 56,
                "solid tile encoding");
            Check(!(bool)solid[1], "solid should be lossless");

            var text_hd = EncodeTestTile(tile_encoder, encode, pixels, 128, 0, ImageQualityMode.HighDefinition, false);
            var text_tile = (ScreenCapture.TileInfo)text_hd[0];
            Check(text_tile.Encoding == TileEncoding.Png || text_tile.Encoding == TileEncoding.RawBgr24,
                "HD text tile should be lossless, got " + text_tile.Encoding);
            Check(!(bool)text_hd[1], "HD text tile should not be lossy");
            var text_smooth = EncodeTestTile(tile_encoder, encode, pixels, 128, 0, ImageQualityMode.Smooth, false);
            Check(((ScreenCapture.TileInfo)text_smooth[0]).Encoding == TileEncoding.Jpeg &&
                !(bool)text_smooth[2], "smooth text tile should be 4:2:0 JPEG");

            var noise_hd = EncodeTestTile(tile_encoder, encode, pixels, 0, 128, ImageQualityMode.HighDefinition, false);
            var noise_tile = (ScreenCapture.TileInfo)noise_hd[0];
            Check(noise_tile.Encoding == TileEncoding.Jpeg && (bool)noise_hd[1],
                "HD noise tile should be lossy JPEG");
            Check((bool)noise_hd[2] == image_encoder.IsJpeg444Supported,
                "HD noise actual444 mismatch");
            var noise_smooth = EncodeTestTile(tile_encoder, encode, pixels, 0, 128, ImageQualityMode.Smooth, false);
            Check(((ScreenCapture.TileInfo)noise_smooth[0]).Encoding == TileEncoding.Jpeg &&
                !(bool)noise_smooth[2], "smooth noise tile should be 4:2:0 JPEG");
            var noise_lossless = EncodeTestTile(tile_encoder, encode, pixels, 0, 128, ImageQualityMode.Lossless, false);
            var noise_lossless_tile = (ScreenCapture.TileInfo)noise_lossless[0];
            Check(noise_lossless_tile.Encoding == TileEncoding.Png ||
                noise_lossless_tile.Encoding == TileEncoding.RawBgr24, "lossless mode must not use JPEG");
            Check(!(bool)noise_lossless[1], "lossless mode flagged lossy");

            var repair_hd = EncodeTestTile(tile_encoder, encode, pixels, 0, 128, ImageQualityMode.HighDefinition, true);
            var repair_hd_tile = (ScreenCapture.TileInfo)repair_hd[0];
            Check(repair_hd_tile.Encoding == TileEncoding.Png ||
                repair_hd_tile.Encoding == TileEncoding.RawBgr24, "HD static repair must be lossless");
            Check(!(bool)repair_hd[1], "HD static repair flagged lossy");
            var repair_smooth = EncodeTestTile(tile_encoder, encode, pixels, 0, 128, ImageQualityMode.Smooth, true);
            Check(((ScreenCapture.TileInfo)repair_smooth[0]).Encoding == TileEncoding.Jpeg,
                "smooth static repair should be high quality JPEG");

            // PNG/Raw 解码后必须与原始 BGR24 逐字节一致。
            byte[] expected = new byte[128 * 128 * 3];
            for (int row = 0; row < 128; row++)
                for (int col = 0; col < 128; col++)
                {
                    int source = (row * 256 + 128 + col) * 4;
                    int dest = (row * 128 + col) * 3;
                    expected[dest] = pixels[source];
                    expected[dest + 1] = pixels[source + 1];
                    expected[dest + 2] = pixels[source + 2];
                }
            byte[] decoded = text_tile.Encoding == TileEncoding.Png
                ? DecodeEncoderImageToBgr24(text_tile.JpegData, 128, 128) : text_tile.JpegData;
            CheckEncoderBytesEqual(expected, decoded, "HD text lossless bytes");

            // 编码器彻底失败时必须回退 Raw 并标记为无损，不能把 Raw 数据错标成 JPEG。
            var broken_image_encoder = new ImageEncoder();
            broken_image_encoder.Dispose();
            object broken_tile_encoder = Activator.CreateInstance(encoder_type, QUALITY_PRIVATE, null,
                new object[] { broken_image_encoder }, null);
            try
            {
                var broken = EncodeTestTile(broken_tile_encoder, encode, pixels, 0, 128,
                    ImageQualityMode.HighDefinition, false);
                var broken_tile = (ScreenCapture.TileInfo)broken[0];
                Check(broken_tile.Encoding == TileEncoding.RawBgr24 && !(bool)broken[1],
                    "JPEG failure must fall back to RawBgr24, got " + broken_tile.Encoding);
                Check(broken_tile.JpegData.Length == 128 * 128 * 3, "Raw fallback length");
                int source_first = (128 * 256 + 0) * 4;
                int source_last = (255 * 256 + 127) * 4;
                Check(broken_tile.JpegData[0] == pixels[source_first] &&
                    broken_tile.JpegData[1] == pixels[source_first + 1] &&
                    broken_tile.JpegData[2] == pixels[source_first + 2] &&
                    broken_tile.JpegData[broken_tile.JpegData.Length - 3] == pixels[source_last] &&
                    broken_tile.JpegData[broken_tile.JpegData.Length - 2] == pixels[source_last + 1] &&
                    broken_tile.JpegData[broken_tile.JpegData.Length - 1] == pixels[source_last + 2],
                    "Raw fallback pixels");
            }
            finally
            {
                ((IDisposable)broken_tile_encoder).Dispose();
            }
            Console.WriteLine("PASS tile analysis: solid/text lossless, dynamic JPEG 444, repair lossless/HD");
        }
        finally
        {
            ((IDisposable)tile_encoder).Dispose();
        }
    }

    private static void TestClickRedraw()
    {
        // 模拟应用响应点击：驱动上报大面积重绘，实际只有一个控件改变。
        const int width = 1920;
        const int height = 1080;
        byte[] pixels = BuildEncoderTestScreen(width, height);
        using (var capture = new ScreenCapture())
        using (var output = new MemoryStream())
        {
            Call(capture, "ConfigureTileSession", ImageQualityMode.HighDefinition, 95, 95, 300);
            Call(capture, "EnsureTileStateLocked", width, height, 128);
            var config = Field(capture, "_qualityConfig").GetValue(capture);
            var frame_type = typeof(ScreenCapture).GetNestedType("CaptureFrame", BindingFlags.NonPublic);
            var mask = (bool[])Field(capture, "_tileChangedMask").GetValue(capture);
            var watch = Stopwatch.StartNew();
            Call(capture, "EncodeTiledFullFrameLocked", output, pixels, width, height, config,
                Activator.CreateInstance(frame_type));
            Console.WriteLine("INFO full HD screen {0}ms, {1} bytes", watch.ElapsedMilliseconds, output.Length);
            for (int i = 0; i < mask.Length; i++)
                mask[i] = true;
            var timings = new List<double>();
            int count = 0;
            for (int i = 0; i < 7; i++)
            {
                pixels[(height * width - 1) * 4] ^= 1;
                var frame = Activator.CreateInstance(frame_type);
                output.SetLength(0);
                watch.Restart();
                Call(capture, "EncodeChangedTilesLocked", output, pixels, width, height, config, frame);
                timings.Add(watch.Elapsed.TotalMilliseconds);
                count = ((System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(frame, null)).Count;
            }
            long changed_bytes = output.Length;
            Check(count == 1, "unchanged tiles encoded again");
            var versions = (uint[])Field(capture, "_tileVersions").GetValue(capture);
            Check(versions[0] == 1 && versions[versions.Length - 1] == 8, "incorrect redraw versions");
            output.SetLength(0);
            Call(capture, "EncodeChangedTilesLocked", output, pixels, width, height, config,
                Activator.CreateInstance(frame_type));
            Check(output.Length == 0, "identical redraw must not send tiles");
            timings.Sort();
            Console.WriteLine("PASS click redraw median={0:F2}ms, tiles={1}, bytes={2}", timings[3], count, changed_bytes);
        }
    }

    // 模拟窗口内 512×256 区域每次上下滚动 12 行，脏矩形覆盖范围大于实际变化区域。
    private static void TestMovingRegion()
    {
        const int width = 1920;
        const int height = 1080;
        byte[] pixels = BuildEncoderTestScreen(width, height);
        byte[] original = (byte[])pixels.Clone();
        using (var capture = new ScreenCapture())
        using (var output = new MemoryStream())
        {
            Call(capture, "ConfigureTileSession", ImageQualityMode.HighDefinition, 95, 95, 300);
            Call(capture, "EnsureTileStateLocked", width, height, 128);
            var config = Field(capture, "_qualityConfig").GetValue(capture);
            var frame_type = typeof(ScreenCapture).GetNestedType("CaptureFrame", BindingFlags.NonPublic);
            var mask = (bool[])Field(capture, "_tileChangedMask").GetValue(capture);
            Call(capture, "EncodeTiledFullFrameLocked", output, pixels, width, height, config,
                Activator.CreateInstance(frame_type));
            var timings = new List<double>();
            for (int step = 1; step <= 41; step++)
            {
                for (int i = 0; i < mask.Length; i++)
                    mask[i] = i % 15 < 8 && i / 15 < 5;
                for (int row = 0; row < 256; row++)
                {
                    int source_row = (row + step * 12) % 256;
                    Buffer.BlockCopy(original, source_row * width * 4, pixels, row * width * 4, 512 * 4);
                }
                object frame = Activator.CreateInstance(frame_type);
                output.SetLength(0);
                var watch = Stopwatch.StartNew();
                Call(capture, "EncodeChangedTilesLocked", output, pixels, width, height, config, frame);
                timings.Add(watch.Elapsed.TotalMilliseconds);
                var tiles = (List<ScreenCapture.TileInfo>)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(frame, null);
                Check(tiles.Count == 8, "moving region changed tile count");
                foreach (var tile in tiles)
                    Check(tile.X < 512 && tile.Y < 256 && tile.TileVersion == step + 1, "moving region coordinates");
            }
            CheckEncoderBytesEqual(pixels, (byte[])Field(capture, "_encodedPixels").GetValue(capture), "scroll cache");
            timings.Sort();
            Console.WriteLine("PASS 41 scroll steps, 8 changed / 40 marked, median={0:F2}ms P95={1:F2}ms",
                timings[20], timings[38]);
        }
    }

    private static void TestStaticRepairScheduling()
    {
        using (var capture = new ScreenCapture())
        {
            var config_state = Call(capture, "ConfigureTileSession", ImageQualityMode.HighDefinition, 95, 95, 300);
            var state = (QualityStateInfo)config_state;
            Check(state.Mode == ImageQualityMode.HighDefinition && state.TileSize == 128 &&
                state.StaticRefreshMilliseconds == 300, "quality state config");
            bool can_444 = state.Chroma == QualityStateInfo.Chroma444;
            if (!can_444)
                Check(state.Description.Contains("回退"), "fallback state must describe 4:2:0 fallback");

            byte[] pixels = new byte[256 * 256 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 240; pixels[i + 1] = 240; pixels[i + 2] = 240; pixels[i + 3] = 255;
            }
            var random = new Random(17);
            for (int y = 0; y < 128; y++)
                for (int x = 128; x < 256; x++)
                {
                    int offset = (y * 256 + x) * 4;
                    pixels[offset] = (byte)random.Next(256);
                    pixels[offset + 1] = (byte)random.Next(256);
                    pixels[offset + 2] = (byte)random.Next(256);
                }
            Field(capture, "_latestPixels").SetValue(capture, pixels);
            Field(capture, "_latestWidth").SetValue(capture, 256);
            Field(capture, "_latestHeight").SetValue(capture, 256);
            Call(capture, "EnsureTileStateLocked", 256, 256, 128);
            object config = Field(capture, "_qualityConfig").GetValue(capture);
            var frame_type = typeof(ScreenCapture).GetNestedType("CaptureFrame", BindingFlags.NonPublic);
            object frame = Activator.CreateInstance(frame_type);
            using (var output = new MemoryStream())
            {
                Call(capture, "EncodeTiledFullFrameLocked", output, pixels, 256, 256, config, frame);
                var full_tiles = (System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(frame, null);
                Check(full_tiles.Count == 4, "full frame should have 4 tiles");
                var tile0 = (ScreenCapture.TileInfo)full_tiles[0];
                var tile1 = (ScreenCapture.TileInfo)full_tiles[1];
                Check(tile0.Encoding == TileEncoding.SolidColor, "tile0 solid");
                Check(tile1.Encoding == TileEncoding.Jpeg, "tile1 noise should be JPEG");
                Check((bool)Field(capture, "_tileBaseValid").GetValue(capture), "tile base valid");
            }

            using (var repair_output = new MemoryStream())
            {
                object immediate_frame = Call(capture, "CaptureDueRepairs", repair_output, 4, 256 * 1024);
                var immediate_tiles = (System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(immediate_frame, null);
                Check(immediate_tiles.Count == 0, "repair must wait 300ms before scheduling");
                var last_changed = (long[])Field(capture, "_tileLastChangedTicks").GetValue(capture);
                last_changed[1] = Stopwatch.GetTimestamp() - 310L * Stopwatch.Frequency / 1000;
                object repair_frame = Call(capture, "CaptureDueRepairs", repair_output, 4, 256 * 1024);
                var repair_tiles = (System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(repair_frame, null);
                Check(repair_tiles.Count == 1, "only noise tile should need repair, got " + repair_tiles.Count);
                var repair_tile = (ScreenCapture.TileInfo)repair_tiles[0];
                Check(repair_tile.IsRepair && repair_tile.X == 128 && repair_tile.Y == 0, "repair tile position");
                Check(repair_tile.Encoding == TileEncoding.Png || repair_tile.Encoding == TileEncoding.RawBgr24,
                    "HD repair must be lossless");
                Check(repair_tile.TileVersion == 1, "repair version");

                // 模拟修复帧被新画面替换：同版本可以重新排队。
                Call(capture, "RequeueRepairs", repair_tiles);
                System.Collections.IList second_tiles = null;
                using (var second_output = new MemoryStream())
                {
                    object second_frame = Call(capture, "CaptureDueRepairs", second_output, 4, 256 * 1024);
                    second_tiles = (System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                        .GetValue(second_frame, null);
                    Check(second_tiles.Count == 1, "requeued repair should be scheduled again");
                }

                // 模拟该分块变成纯色并发生新变化：旧版本修复重新排队时必须被丢弃。
                for (int y = 0; y < 128; y++)
                    for (int x = 128; x < 256; x++)
                    {
                        int offset = (y * 256 + x) * 4;
                        pixels[offset] = 5; pixels[offset + 1] = 6; pixels[offset + 2] = 7;
                    }
                var changed = new bool[4];
                changed[1] = true; // 索引 1 = (128,0)
                Field(capture, "_tileChangedMask").SetValue(capture, changed);
                using (var changed_output = new MemoryStream())
                {
                    Call(capture, "EncodeChangedTilesLocked", changed_output, pixels, 256, 256, config,
                        Activator.CreateInstance(frame_type));
                }
                Call(capture, "RequeueRepairs", second_tiles);
                var needs = (bool[])Field(capture, "_tileNeedsLosslessRefresh").GetValue(capture);
                var queued = (bool[])Field(capture, "_tileIsQueued").GetValue(capture);
                Check(!needs[1] && !queued[1], "stale repair requeued after newer tile version");
            }

            // 连续动画场景：修复分块追加到已有实时帧缓冲，偏移必须接在实时数据之后。
            Call(capture, "ConfigureTileSession", ImageQualityMode.HighDefinition, 95, 95, 300);
            config = Field(capture, "_qualityConfig").GetValue(capture);
            var random2 = new Random(19);
            for (int y = 0; y < 128; y++)
                for (int x = 128; x < 256; x++)
                {
                    int offset = (y * 256 + x) * 4;
                    pixels[offset] = (byte)random2.Next(256);
                    pixels[offset + 1] = (byte)random2.Next(256);
                    pixels[offset + 2] = (byte)random2.Next(256);
                }
            Field(capture, "_latestPixels").SetValue(capture, pixels);
            Field(capture, "_latestWidth").SetValue(capture, 256);
            Field(capture, "_latestHeight").SetValue(capture, 256);
            Call(capture, "EnsureTileStateLocked", 256, 256, 128);
            using (var full_output = new MemoryStream())
            {
                Call(capture, "EncodeTiledFullFrameLocked", full_output, pixels, 256, 256, config,
                    Activator.CreateInstance(frame_type));
            }
            for (int y = 0; y < 128; y++)
                for (int x = 0; x < 128; x++)
                {
                    int offset = (y * 256 + x) * 4;
                    pixels[offset] = 9; pixels[offset + 1] = 8; pixels[offset + 2] = 7;
                }
            var live_changed = new bool[4];
            live_changed[0] = true;
            Field(capture, "_tileChangedMask").SetValue(capture, live_changed);
            using (var live_output = new MemoryStream())
            {
                object live_frame = Activator.CreateInstance(frame_type);
                Call(capture, "EncodeChangedTilesLocked", live_output, pixels, 256, 256, config,
                    live_frame);
                var live_tiles = (System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(live_frame, null);
                Check(live_tiles.Count == 1, "live changed tile");
                long live_length = live_output.Length;
                var last_changed2 = (long[])Field(capture, "_tileLastChangedTicks").GetValue(capture);
                last_changed2[1] = Stopwatch.GetTimestamp() - 310L * Stopwatch.Frequency / 1000;
                object appended = Call(capture, "AppendDueRepairs", live_output, 4, 256 * 1024);
                var appended_tiles = (System.Collections.IList)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(appended, null);
                Check(appended_tiles.Count == 1, "append due repair");
                var appended_tile = (ScreenCapture.TileInfo)appended_tiles[0];
                Check(appended_tile.IsRepair && appended_tile.X == 128 && appended_tile.Y == 0,
                    "append repair position");
                int appended_offset = (int)typeof(ScreenCapture.TileInfo)
                    .GetProperty("DataOffset", QUALITY_PRIVATE).GetValue(appended_tile, null);
                Check(appended_offset >= live_length && live_output.Length > live_length,
                    "appended repair data must follow live data");
                Check(appended_tile.Encoding == TileEncoding.Png ||
                    appended_tile.Encoding == TileEncoding.RawBgr24, "appended repair lossless");
            }
            Console.WriteLine("PASS static repair scheduling, lossless repair, requeue and version drop");
        }
    }

    private static void VerifyLargeFrameBytes(ScreenCapture capture, byte[] pixels, ImageQualityMode mode,
        List<byte[]> packets)
    {
        // 用原单块编码器独立重编码，逐块核对实际收到的字节、编码类型、坐标及版本。
        object encoder = Field(capture, "_tileEncoder").GetValue(capture);
        var encode = encoder.GetType().GetMethod("EncodeTile", QUALITY_PRIVATE);
        var seen = new HashSet<int>();
        using (var expected = new MemoryStream())
        {
            foreach (var packet in packets)
            {
                int cursor = 16;
                for (int i = 0; i < BitConverter.ToUInt16(packet, 8); i++)
                {
                    int x = BitConverter.ToUInt16(packet, cursor);
                    int y = BitConverter.ToUInt16(packet, cursor + 2);
                    int w = BitConverter.ToUInt16(packet, cursor + 4);
                    int h = BitConverter.ToUInt16(packet, cursor + 6);
                    Check(x % 128 == 0 && y % 128 == 0 && x < 1920 && y < 1080 &&
                        w == 128 && h == Math.Min(128, 1080 - y) && seen.Add(y * 1920 + x), "tile geometry");
                    expected.SetLength(0);
                    object[] args = { pixels, 1920, x, y, w, h, mode, 95, 95, false, 2u, expected, false, false };
                    var tile = (ScreenCapture.TileInfo)encode.Invoke(encoder, args);
                    Check((TileEncoding)packet[cursor + 8] == tile.Encoding &&
                        BitConverter.ToUInt32(packet, cursor + 10) == 2, "tile type/version");
                    int length = BitConverter.ToInt32(packet, cursor + 14);
                    cursor += 18;
                    var actual = new byte[length];
                    Buffer.BlockCopy(packet, cursor, actual, 0, length);
                    CheckEncoderBytesEqual(expected.ToArray(), actual, "parallel vs serial");
                    if (mode == ImageQualityMode.Lossless)
                    {
                        Check(tile.Encoding == TileEncoding.Png || tile.Encoding == TileEncoding.RawBgr24,
                            "unexpected lossy tile");
                        var decoded = tile.Encoding == TileEncoding.Png
                            ? DecodeEncoderImageToBgr24(actual, w, h) : actual;
                        for (int row = 0; row < h; row++)
                        {
                            int source = ((y + row) * 1920 + x) * 4;
                            int target = row * w * 3;
                            for (int col = 0; col < w; col++)
                            {
                                Check(decoded[target] == pixels[source] && decoded[target + 1] == pixels[source + 1] &&
                                    decoded[target + 2] == pixels[source + 2], "lossless pixel mismatch");
                                source += 4;
                                target += 3;
                            }
                        }
                    }
                    cursor += length;
                }
                Check(cursor == packet.Length, "trailing tile data");
            }
        }
        Check(seen.Count == 135, "incomplete large frame");
        Console.WriteLine("PASS {0} 135 transmitted tiles byte-identical to serial encoding", mode);
    }

    // 每个分块都有实际变化。计时覆盖编码、排队、网络写入和回环对端收齐数据。
    private static void TestLargeRedraw(ServerRunner runner, ScreenCapture capture, NetworkStream stream,
        long session, ImageQualityMode mode)
    {
        const int width = 1920;
        const int height = 1080;
        byte[] pixels = BuildEncoderTestScreen(width, height);
        var random = new Random(872);
        // 左侧模拟带抗锯齿的文字，右侧混入照片类像素，覆盖 PNG、JPEG 和 Raw。
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                if (x >= 1664)
                {
                    pixels[offset] = (byte)random.Next(256);
                    pixels[offset + 1] = (byte)random.Next(256);
                    pixels[offset + 2] = (byte)random.Next(256);
                }
                else if (y % 18 < 12 && x % 9 < 3)
                {
                    byte shade = (byte)random.Next(32);
                    pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
                }
            }
        }
        Call(capture, "ConfigureTileSession", mode, 95, 95, 300);
        Call(capture, "EnsureTileStateLocked", width, height, 128);
        var config = Field(capture, "_qualityConfig").GetValue(capture);
        int generation = (int)typeof(ScreenCapture).GetProperty("QualityGeneration", QUALITY_PRIVATE)
            .GetValue(capture, null);
        var frame_type = typeof(ScreenCapture).GetNestedType("CaptureFrame", BindingFlags.NonPublic);
        var pending_type = typeof(ServerRunner).GetNestedType("PendingFrame", BindingFlags.NonPublic);
        var mask = (bool[])Field(capture, "_tileChangedMask").GetValue(capture);
        var encode_times = new List<double>();
        var total_times = new List<double>();
        var first_times = new List<double>();
        long bytes = 0;
        for (int pass = 0; pass <= 7; pass++)
        {
            for (int index = 0; index < mask.Length; index++)
                mask[index] = true;
            // 交替两张全屏画面，改变全部像素的蓝色通道，生成画面不计入编码耗时。
            for (int i = 0; i < pixels.Length; i += 4)
                pixels[i] ^= 127;
            var packets = new List<byte[]>();
            Field(runner, "_clickX").SetValue(runner, 1f);
            Field(runner, "_clickY").SetValue(runner, 1f);
            Field(runner, "_clickTicks").SetValue(runner, Stopwatch.GetTimestamp());
            object frame = Activator.CreateInstance(frame_type);
            var output = new MemoryStream();
            var watch = Stopwatch.StartNew();
            Call(capture, pass == 0 ? "EncodeTiledFullFrameLocked" : "EncodeChangedTilesLocked",
                output, pixels, width, height, config, frame);
            double encoded = watch.Elapsed.TotalMilliseconds;
            var tiles = (List<ScreenCapture.TileInfo>)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                .GetValue(frame, null);
            Check(tiles.Count == 135, "missing changed tiles");
            bytes = output.Length;
            object pending = Activator.CreateInstance(pending_type, QUALITY_PRIVATE, null,
                new object[] { session, width, height, tiles, output, generation, true, pass == 0, false }, null);
            Check((bool)Call(runner, "EnqueueFrame", pending, false), "large frame enqueue");
            int received = 0;
            long received_bytes = 0;
            while (true)
            {
                var packet = ProtocolFrame.ReadFrom(stream);
                if (packet.Type == FrameType.TileEnd)
                    break;
                if (packet.Type == FrameType.ScreenInfo)
                    continue;
                Check(packet.Type == FrameType.TileBatch, "unexpected large redraw packet");
                int records = BitConverter.ToUInt16(packet.Payload, 8);
                if (received == 0 && pass > 0)
                {
                    first_times.Add(watch.Elapsed.TotalMilliseconds);
                    Check(records == 1 && BitConverter.ToUInt16(packet.Payload, 16) == 1792 &&
                        BitConverter.ToUInt16(packet.Payload, 18) == 1024, "click tile not sent first");
                }
                if (pass == 1)
                    packets.Add(packet.Payload);
                received += records;
                received_bytes += packet.Payload.Length - 16 - records * 18;
            }
            Check(received == tiles.Count && received_bytes == bytes, "partial redraw transmission");
            if (pass > 0)
            {
                encode_times.Add(encoded);
                total_times.Add(watch.Elapsed.TotalMilliseconds);
            }
            if (pass == 1)
                VerifyLargeFrameBytes(capture, pixels, mode, packets);
        }
        first_times.Sort();
        Console.WriteLine("INFO {0} first click tile={1:F2}ms", mode, first_times[3]);
        encode_times.Sort();
        total_times.Sort();
        Console.WriteLine("PASS 1080p {0} 135 tiles median encode={1:F2}ms through TCP={2:F2}ms bytes={3}",
            mode, encode_times[3], total_times[3], bytes);
    }

    private static void TestServerTileSender()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            using (var runner = new ServerRunner())
            using (var server = new RemoteServer())
            using (var capture = new ScreenCapture())
            {
                Field(runner, "_server").SetValue(runner, server);
            Field(runner, "_capture").SetValue(runner, capture);
            Field(runner, "_running").SetValue(runner, true);
            Field(server, "_listener").SetValue(server, listener);
            Field(server, "_running").SetValue(server, true);
            server.SessionStarted += permissions => Call(runner, "BeginSession", permissions);
            server.FrameReceived += frame => Call(runner, "OnFrameReceived", frame);
            Call(runner, "StartFrameSender");
            var accept = new Thread(() => Call(server, "AcceptLoop", listener));
            accept.IsBackground = true;
            accept.Start();
            using (var peer = new TcpClient("127.0.0.1", port))
            {
                peer.ReceiveTimeout = 3000;
                peer.SendTimeout = 3000;
                peer.NoDelay = true;
                var stream = peer.GetStream();
                var info = ProtocolFrame.ReadFrom(stream);
                Check(info.Type == FrameType.SessionInfo && info.Payload.Length >= 3 &&
                    info.Payload[0] == (byte)SessionPermissions.All && info.Payload[1] == 1 &&
                    info.Payload[2] == 2, "server SessionInfo extension");
                Check(SpinWait.SpinUntil(() => server.IsConnected, 2000), "server not connected");
                peer.ReceiveTimeout = 300;
                bool unsolicited = false;
                try
                {
                    ProtocolFrame.ReadFrom(stream);
                    unsolicited = true;
                }
                catch (IOException)
                {
                    // 预期：未收到 QualityRequest 前，被控端保持旧版协议，不主动发送新帧。
                }
                Check(!unsolicited, "server sent unsolicited frame before QualityRequest");
                peer.ReceiveTimeout = 3000;
                long session = GetSession(server);

                WriteFrame(stream, new ProtocolFrame(FrameType.QualityRequest, new byte[] { 1, 1, 95, 0 }));
                var quality_frame = ProtocolFrame.ReadFrom(stream);
                Check(quality_frame.Type == FrameType.QualityState && quality_frame.Payload.Length >= 12,
                    "missing QualityState");
                Check(quality_frame.Payload[0] == 1 && quality_frame.Payload[1] == 1 &&
                    quality_frame.Payload[2] == 95 && quality_frame.Payload[6] == 128,
                    "QualityState fields");
                Check(quality_frame.Payload[3] == QualityStateInfo.Chroma444 ||
                    (quality_frame.Payload[3] == QualityStateInfo.Chroma420 &&
                     System.Text.Encoding.UTF8.GetString(quality_frame.Payload, 12,
                         quality_frame.Payload.Length - 12).Contains("回退")),
                    "QualityState chroma/fallback description");

                int generation = (int)typeof(ScreenCapture).GetProperty("QualityGeneration", QUALITY_PRIVATE)
                    .GetValue(capture, null);
                var buffer = new MemoryStream();
                var solid_data = new byte[] { 1, 2, 3 };
                var raw_data = BuildPatternBgr(128, 128, 9);
                long offset_solid = buffer.Position;
                buffer.Write(solid_data, 0, solid_data.Length);
                long offset_raw = buffer.Position;
                buffer.Write(raw_data, 0, raw_data.Length);
                var tile0 = new ScreenCapture.TileInfo { X = 0, Y = 0, Width = 128, Height = 128,
                    Encoding = TileEncoding.SolidColor, TileVersion = 7, JpegData = buffer.GetBuffer() };
                typeof(ScreenCapture.TileInfo).GetProperty("JpegLength", QUALITY_PRIVATE)
                    .SetValue(tile0, solid_data.Length, null);
                typeof(ScreenCapture.TileInfo).GetProperty("DataOffset", QUALITY_PRIVATE)
                    .SetValue(tile0, (int)offset_solid, null);
                var tile1 = new ScreenCapture.TileInfo { X = 128, Y = 0, Width = 128, Height = 128,
                    Encoding = TileEncoding.RawBgr24, TileVersion = 7, JpegData = buffer.GetBuffer() };
                typeof(ScreenCapture.TileInfo).GetProperty("JpegLength", QUALITY_PRIVATE)
                    .SetValue(tile1, raw_data.Length, null);
                typeof(ScreenCapture.TileInfo).GetProperty("DataOffset", QUALITY_PRIVATE)
                    .SetValue(tile1, (int)offset_raw, null);
                var tiles = new List<ScreenCapture.TileInfo>
                {
                    tile0,
                    tile1,
                };
                var pending_type = typeof(ServerRunner).GetNestedType("PendingFrame", BindingFlags.NonPublic);
                object pending = Activator.CreateInstance(pending_type, QUALITY_PRIVATE, null,
                    new object[] { session, 256, 256, tiles, buffer, generation, true, true, false }, null);
                // 模拟 GDI 在部分编码后失败，检查旧缓存、重试间隔和暂停通知。
                var frame_type = typeof(ScreenCapture).GetNestedType("CaptureFrame", BindingFlags.NonPublic);
                object failed = Activator.CreateInstance(frame_type);
                var partial = (List<ScreenCapture.TileInfo>)frame_type.GetProperty("Tiles", QUALITY_PRIVATE)
                    .GetValue(failed, null);
                partial.Add(tile0);
                Field(capture, "_latestPixels").SetValue(capture, raw_data);
                Field(capture, "_tileBaseValid").SetValue(capture, true);
                Field(capture, "_firstFrame").SetValue(capture, false);
                Call(capture, "HandleCaptureFailureLocked", failed, new IOException("invalid handle"));
                Check(partial.Count == 0 && (bool)frame_type.GetProperty("CaptureUnavailable", QUALITY_PRIVATE)
                    .GetValue(failed, null), "failure returned a partial image");
                Check(Field(capture, "_latestPixels").GetValue(capture) == null &&
                    !(bool)Field(capture, "_tileBaseValid").GetValue(capture) &&
                    (bool)Field(capture, "_firstFrame").GetValue(capture) &&
                    (long)Field(capture, "_retryCaptureAt").GetValue(capture) > Stopwatch.GetTimestamp(),
                    "capture retry state");
                object notice = Activator.CreateInstance(pending_type, QUALITY_PRIVATE, null,
                    new object[] { session, 0, 0, partial, new MemoryStream(), generation, true, true, false }, null);
                Check((bool)Call(runner, "EnqueueFrame", notice, false), "enqueue capture loss");
                var paused = ProtocolFrame.ReadFrom(stream);
                Check(paused.Type == FrameType.ScreenInfo && BitConverter.ToInt32(paused.Payload, 0) == 0,
                    "missing capture loss notice");
                Console.WriteLine("PASS capture failure, retry delay and ordered pause notice");

                // 模拟采集线程正在等下一帧，已编码的点击反馈必须仍能发到对端。
                ProtocolFrame screen_info;
                lock (Field(capture, "_captureLock").GetValue(capture))
                {
                    Check((bool)Call(runner, "EnqueueFrame", pending, false), "enqueue synthetic tile frame");
                    screen_info = ProtocolFrame.ReadFrom(stream);
                }
                Console.WriteLine("PASS frame sent while capture lock held");
                Check(screen_info.Type == FrameType.ScreenInfo &&
                    BitConverter.ToUInt16(screen_info.Payload, 0) == 256 &&
                    BitConverter.ToUInt16(screen_info.Payload, 2) == 256, "server ScreenInfo");
                var batch = ProtocolFrame.ReadFrom(stream);
                Check(batch.Type == FrameType.TileBatch, "expected TileBatch, got " + batch.Type);
                Check(batch.Payload[0] == 1 && (batch.Payload[1] & (1 | 2 | 8)) == (1 | 2 | 8) &&
                    BitConverter.ToUInt16(batch.Payload, 2) == 128 &&
                    BitConverter.ToUInt16(batch.Payload, 8) == 2, "TileBatch header");
                int cursor = 16;
                for (int i = 0; i < 2; i++)
                {
                    int x = BitConverter.ToUInt16(batch.Payload, cursor);
                    int y = BitConverter.ToUInt16(batch.Payload, cursor + 2);
                    int w = BitConverter.ToUInt16(batch.Payload, cursor + 4);
                    int h = BitConverter.ToUInt16(batch.Payload, cursor + 6);
                    var encoding = (TileEncoding)batch.Payload[cursor + 8];
                    uint version = BitConverter.ToUInt32(batch.Payload, cursor + 10);
                    int data_length = (int)BitConverter.ToUInt32(batch.Payload, cursor + 14);
                    cursor += 18;
                    Check(x == i * 128 && y == 0 && w == 128 && h == 128 && version == 7,
                        "server record geometry/version");
                    byte[] expected_data = i == 0 ? solid_data : raw_data;
                    Check(encoding == (i == 0 ? TileEncoding.SolidColor : TileEncoding.RawBgr24) &&
                        data_length == expected_data.Length, "server record encoding/length");
                    for (int j = 0; j < data_length; j++)
                        Check(batch.Payload[cursor + j] == expected_data[j], "server record data");
                    cursor += data_length;
                }
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.TileEnd, "missing TileEnd");

                // 运行期 WIC 4:4:4 失败回退：发送提示性 QualityState，不要求重发底图。
                Field(capture, "_observedJpeg444Fallback").SetValue(capture, true);
                Field(capture, "_qualityStateChanged").SetValue(capture, true);
                Call(runner, "CheckQualityStateChange", session);
                var runtime_state = ProtocolFrame.ReadFrom(stream);
                Check(runtime_state.Type == FrameType.QualityState && runtime_state.Payload.Length >= 12,
                    "runtime fallback QualityState missing");
                Check((runtime_state.Payload[11] & QualityStateInfo.UpdateNoFullRefresh) != 0 &&
                    runtime_state.Payload[3] == QualityStateInfo.Chroma420,
                    "runtime fallback QualityState flags");
                Check(System.Text.Encoding.UTF8.GetString(runtime_state.Payload, 12,
                    runtime_state.Payload.Length - 12).Contains("回退"),
                    "runtime fallback QualityState description");

                // 实时分块 + 静止修复分块混合在同一帧：发送线程必须拆批并给修复批设置 Repair 标志。
                var mixed_buffer = new MemoryStream();
                mixed_buffer.Write(solid_data, 0, solid_data.Length);
                long repair_offset = mixed_buffer.Position;
                mixed_buffer.Write(raw_data, 0, raw_data.Length);
                var live_tile = new ScreenCapture.TileInfo { X = 0, Y = 0, Width = 128, Height = 128,
                    Encoding = TileEncoding.SolidColor, TileVersion = 8, JpegData = mixed_buffer.GetBuffer() };
                typeof(ScreenCapture.TileInfo).GetProperty("JpegLength", QUALITY_PRIVATE)
                    .SetValue(live_tile, solid_data.Length, null);
                typeof(ScreenCapture.TileInfo).GetProperty("DataOffset", QUALITY_PRIVATE)
                    .SetValue(live_tile, 0, null);
                var repair_tile = new ScreenCapture.TileInfo { X = 128, Y = 0, Width = 128, Height = 128,
                    Encoding = TileEncoding.RawBgr24, TileVersion = 7, IsRepair = true,
                    JpegData = mixed_buffer.GetBuffer() };
                typeof(ScreenCapture.TileInfo).GetProperty("JpegLength", QUALITY_PRIVATE)
                    .SetValue(repair_tile, raw_data.Length, null);
                typeof(ScreenCapture.TileInfo).GetProperty("DataOffset", QUALITY_PRIVATE)
                    .SetValue(repair_tile, (int)repair_offset, null);
                var mixed_tiles = new List<ScreenCapture.TileInfo> { live_tile, repair_tile };
                object mixed_pending = Activator.CreateInstance(pending_type, QUALITY_PRIVATE, null,
                    new object[] { session, 256, 256, mixed_tiles, mixed_buffer, generation, true, false, false }, null);
                Check((bool)Call(runner, "EnqueueFrame", mixed_pending, false), "enqueue mixed live/repair frame");
                var live_batch = ProtocolFrame.ReadFrom(stream);
                Check(live_batch.Type == FrameType.TileBatch &&
                    (live_batch.Payload[1] & 4) == 0 &&
                    (live_batch.Payload[1] & 8) == 0 &&
                    BitConverter.ToUInt16(live_batch.Payload, 8) == 1, "mixed live batch flags");
                Check(BitConverter.ToUInt32(live_batch.Payload, 16 + 10) == 8, "mixed live batch version");
                var repair_batch = ProtocolFrame.ReadFrom(stream);
                Check(repair_batch.Type == FrameType.TileBatch &&
                    (repair_batch.Payload[1] & 4) != 0 &&
                    (repair_batch.Payload[1] & 8) != 0 &&
                    BitConverter.ToUInt16(repair_batch.Payload, 8) == 1, "mixed repair batch flags");
                Check(BitConverter.ToUInt32(repair_batch.Payload, 16 + 10) == 7, "mixed repair batch version");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.TileEnd, "mixed frame TileEnd");
                // 与程序一致：窗口线程创建 ScreenCapture，后台 MTA 线程执行采集编码。
                System.Threading.Tasks.Task.Run(() =>
                {
                    TestLargeRedraw(runner, capture, stream, session, ImageQualityMode.HighDefinition);
                    TestLargeRedraw(runner, capture, stream, session, ImageQualityMode.Lossless);
                    Call(capture, "ReleaseIdleResources");
                    var encoders = (Array)Field(capture, "_encoders").GetValue(capture);
                    var streams = (MemoryStream[])Field(capture, "_workerStreams").GetValue(capture);
                    for (int i = 0; i < streams.Length; i++)
                        Check(encoders.GetValue(i) == null && streams[i] == null, "idle encoder not released");
                    Console.WriteLine("PASS release idle worker encoders and buffers");
                }).GetAwaiter().GetResult();
                Console.WriteLine("PASS server SessionInfo, QualityRequest/State and batched TileBatch send");
            }
            Check(SpinWait.SpinUntil(() => !server.IsConnected, 3000), "first session did not close");

            // 旧控制端：不发送 QualityRequest，只接收旧版 TileImage 与 8 字节区域头。
            using (var legacy_peer = new TcpClient("127.0.0.1", port))
            {
                legacy_peer.ReceiveTimeout = 3000;
                legacy_peer.SendTimeout = 3000;
                legacy_peer.NoDelay = true;
                var legacy_stream = legacy_peer.GetStream();
                var legacy_info = ProtocolFrame.ReadFrom(legacy_stream);
                Check(legacy_info.Type == FrameType.SessionInfo && legacy_info.Payload.Length >= 3,
                    "legacy session SessionInfo");
                Check(SpinWait.SpinUntil(() => server.IsConnected, 2000), "legacy session not ready");
                long legacy_session = GetSession(server);
                int legacy_generation = (int)typeof(ScreenCapture)
                    .GetProperty("QualityGeneration", QUALITY_PRIVATE).GetValue(capture, null);
                object legacy_config = Field(capture, "_qualityConfig").GetValue(capture);
                bool uses_tile = (bool)legacy_config.GetType().GetProperty("UseTileProtocol",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .GetValue(legacy_config, null);
                Check(!uses_tile, "legacy client session must stay on legacy JPEG protocol");

                var legacy_jpeg = EncodeJpegColor(256, 256, 40, 50, 60);
                var legacy_buffer = new MemoryStream();
                legacy_buffer.Write(legacy_jpeg, 0, legacy_jpeg.Length);
                var legacy_tile = new ScreenCapture.TileInfo { X = 0, Y = 0, Width = 256, Height = 256,
                    Encoding = TileEncoding.Jpeg, JpegData = legacy_buffer.GetBuffer() };
                typeof(ScreenCapture.TileInfo).GetProperty("JpegLength", QUALITY_PRIVATE)
                    .SetValue(legacy_tile, legacy_jpeg.Length, null);
                typeof(ScreenCapture.TileInfo).GetProperty("DataOffset", QUALITY_PRIVATE)
                    .SetValue(legacy_tile, 0, null);
                var legacy_tiles = new List<ScreenCapture.TileInfo> { legacy_tile };
                var pending_type = typeof(ServerRunner).GetNestedType("PendingFrame", BindingFlags.NonPublic);
                object legacy_pending = Activator.CreateInstance(pending_type, QUALITY_PRIVATE, null,
                    new object[] { legacy_session, 256, 256, legacy_tiles, legacy_buffer,
                        legacy_generation, false, true, false }, null);
                Check((bool)Call(runner, "EnqueueFrame", legacy_pending, false), "enqueue legacy frame");
                Check(ProtocolFrame.ReadFrom(legacy_stream).Type == FrameType.ScreenInfo,
                    "legacy ScreenInfo");
                var legacy_image = ProtocolFrame.ReadFrom(legacy_stream);
                Check(legacy_image.Type == FrameType.TileImage &&
                    legacy_image.Payload.Length == 8 + legacy_jpeg.Length, "legacy TileImage");
                Check(BitConverter.ToUInt16(legacy_image.Payload, 0) == 0 &&
                    BitConverter.ToUInt16(legacy_image.Payload, 2) == 0 &&
                    BitConverter.ToUInt16(legacy_image.Payload, 4) == 256 &&
                    BitConverter.ToUInt16(legacy_image.Payload, 6) == 256, "legacy tile header");
                for (int i = 0; i < legacy_jpeg.Length; i++)
                    Check(legacy_image.Payload[8 + i] == legacy_jpeg[i], "legacy tile data");
                Check(ProtocolFrame.ReadFrom(legacy_stream).Type == FrameType.TileEnd, "legacy TileEnd");
                Console.WriteLine("PASS old-client compatibility: no unsolicited new frames and legacy TileImage path");
            }
        }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void TestQualityFallbackAndSettings()
    {
        // 1. 强制 4:4:4 不可用：QualityState 必须明确报告 4:2:0 回退，不能假装高清。
        using (var capture = new ScreenCapture())
        {
            object tile_encoder = Field(capture, "_tileEncoder").GetValue(capture);
            object image_encoder = tile_encoder.GetType().GetProperty("ImageEncoder", QUALITY_PRIVATE)
                .GetValue(tile_encoder, null);
            Field(image_encoder, "_is_jpeg_444_supported").SetValue(image_encoder, false);
            var fallback_state = (QualityStateInfo)Call(capture, "ConfigureTileSession",
                ImageQualityMode.HighDefinition, 95, 95, 300);
            Check(fallback_state.Chroma == QualityStateInfo.Chroma420 &&
                fallback_state.Description.Contains("回退"),
                "forced 444 fallback must be reported: " + fallback_state.Description);

            var smooth_state = (QualityStateInfo)Call(capture, "ConfigureTileSession",
                ImageQualityMode.Smooth, 80, 95, 300);
            Check(smooth_state.Mode == ImageQualityMode.Smooth &&
                smooth_state.Chroma == QualityStateInfo.Chroma420 && smooth_state.JpegQuality == 80 &&
                smooth_state.Description.Contains("补图"), "smooth state description");
            Check((bool)Field(capture, "_firstFrame").GetValue(capture) &&
                !(bool)Field(capture, "_tileBaseValid").GetValue(capture),
                "quality switch must request a full frame");

            var lossless_state = (QualityStateInfo)Call(capture, "ConfigureTileSession",
                ImageQualityMode.Lossless, 0, 95, 300);
            Check(lossless_state.Mode == ImageQualityMode.Lossless &&
                lossless_state.Chroma == QualityStateInfo.ChromaLossless &&
                lossless_state.JpegQuality == 0, "lossless state");

            // 运行期编码回退标记必须能更新实际画质并只消费一次。
            Call(capture, "ConfigureTileSession", ImageQualityMode.HighDefinition, 95, 95, 300);
            Field(capture, "_observedJpeg444Fallback").SetValue(capture, true);
            Field(capture, "_qualityStateChanged").SetValue(capture, true);
            var runtime_state = (QualityStateInfo)Call(capture, "GetEffectiveQuality");
            Check(runtime_state.Chroma == QualityStateInfo.Chroma420 &&
                runtime_state.Description.Contains("回退"), "runtime fallback state: " + runtime_state.Description);
            Check((bool)Call(capture, "ConsumeQualityChanged") &&
                !(bool)Call(capture, "ConsumeQualityChanged"), "quality change flag consumption");
        }

        // 2. 控制端收到高清 4:2:0 回退状态时显示明确提示。
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            var fallback = new QualityStateInfo
            {
                Mode = ImageQualityMode.HighDefinition,
                JpegQuality = 95,
                Chroma = QualityStateInfo.Chroma420,
                EncoderType = QualityStateInfo.EncoderGdiFallback,
                Flags = QualityStateInfo.FeaturesAll,
                TileSize = 128,
                StaticRefreshMilliseconds = 300,
                TargetFps = 60,
                Description = "GDI+ JPEG 4:2:0 Q95（4:4:4 回退）",
            };
            Call(window, "HandleQualityState", new ProtocolFrame(FrameType.QualityState,
                BuildQualityState(fallback)));
            PumpClient(window, 30);
            string status = null;
            window.Dispatcher.Invoke(new Action(() =>
                status = ((System.Windows.Controls.TextBlock)window.FindName("QualityStatusText")).Text));
            Check(status != null && status.Contains("回退"), "client fallback status: " + status);

            // 提示性 QualityState（运行期回退）不能打断当前画面或触发完整底图。
            var old_quality = new QualityStateInfo
            {
                Mode = ImageQualityMode.HighDefinition, JpegQuality = 95,
                Chroma = QualityStateInfo.Chroma444, EncoderType = QualityStateInfo.EncoderWic,
                Description = "WIC JPEG 4:4:4 Q95",
            };
            Field(window, "_effectiveQuality").SetValue(window, old_quality);
            Field(window, "_hasTileBase").SetValue(window, true);
            Field(window, "_needsFullFrame").SetValue(window, 0);
            Field(window, "_screenVersion").SetValue(window, 7);
            fallback.UpdateFlags = QualityStateInfo.UpdateNoFullRefresh;
            Call(window, "HandleQualityState", new ProtocolFrame(FrameType.QualityState,
                BuildQualityState(fallback)));
            PumpClient(window, 30);
            Check((int)Field(window, "_screenVersion").GetValue(window) == 7 &&
                (int)Field(window, "_needsFullFrame").GetValue(window) == 0,
                "informational quality state reset canvas");
            window.Dispatcher.Invoke(new Action(() =>
                status = ((System.Windows.Controls.TextBlock)window.FindName("QualityStatusText")).Text));
            Check(status != null && status.Contains("回退"), "informational fallback status: " + status);
        }
        finally
        {
            window.Close();
        }

        // 3. 每个新会话重置为旧版兼容协议，不继承上一个会话的高清状态。
        using (var runner = new ServerRunner())
        using (var server = new RemoteServer())
        using (var capture = new ScreenCapture())
        {
            Field(runner, "_server").SetValue(runner, server);
            Field(runner, "_capture").SetValue(runner, capture);
            Field(runner, "_running").SetValue(runner, true);
            Call(capture, "ConfigureTileSession", ImageQualityMode.HighDefinition, 95, 95, 300);
            Call(runner, "BeginSession", SessionPermissions.All);
            object config = Field(capture, "_qualityConfig").GetValue(capture);
            bool uses_tile = (bool)config.GetType().GetProperty("UseTileProtocol",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .GetValue(config, null);
            Check(!uses_tile, "new session must start on legacy protocol");
            Check(Field(runner, "_pendingQualityState").GetValue(runner) == null,
                "new session retained old quality state");
        }

        // 4. 配置持久化：画质模式、显示比例、质量与静止等待时间可保存并重新加载。
        string settings_path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini");
        try
        {
            var settings_type = typeof(ClientWindow).Assembly.GetType("LocalRemoteDesktop.Utils.AppSettings");
            Check(settings_type != null, "missing AppSettings");
            object settings = Activator.CreateInstance(settings_type, true);
            settings_type.GetProperty("QualityMode", QUALITY_PRIVATE).SetValue(settings,
                ImageQualityMode.Lossless, null);
            settings_type.GetProperty("SmoothJpegQuality", QUALITY_PRIVATE).SetValue(settings, 77, null);
            settings_type.GetProperty("HighJpegQuality", QUALITY_PRIVATE).SetValue(settings, 93, null);
            settings_type.GetProperty("LegacyJpegQuality", QUALITY_PRIVATE).SetValue(settings, 90, null);
            settings_type.GetProperty("StaticRefreshMilliseconds", QUALITY_PRIVATE).SetValue(settings, 450, null);
            settings_type.GetProperty("DisplayScale", QUALITY_PRIVATE).SetValue(settings, "125", null);
            settings_type.GetMethod("Save", QUALITY_PRIVATE).Invoke(settings, null);
            object loaded = settings_type.GetMethod("Load", QUALITY_STATIC).Invoke(null, null);
            Check((ImageQualityMode)settings_type.GetProperty("QualityMode", QUALITY_PRIVATE)
                .GetValue(loaded, null) == ImageQualityMode.Lossless, "persist quality mode");
            Check((string)settings_type.GetProperty("DisplayScale", QUALITY_PRIVATE)
                .GetValue(loaded, null) == "125", "persist display scale");
            Check((int)settings_type.GetProperty("HighJpegQuality", QUALITY_PRIVATE)
                .GetValue(loaded, null) == 93, "persist high quality");
            Check((int)settings_type.GetProperty("SmoothJpegQuality", QUALITY_PRIVATE)
                .GetValue(loaded, null) == 77, "persist smooth quality");
            Check((int)settings_type.GetProperty("StaticRefreshMilliseconds", QUALITY_PRIVATE)
                .GetValue(loaded, null) == 450, "persist static refresh");
        }
        finally
        {
            if (File.Exists(settings_path))
                File.Delete(settings_path);
        }

        // 5. 发送变慢时暂停后台修复。
        using (var runner = new ServerRunner())
        using (var server = new RemoteServer())
        using (var capture = new ScreenCapture())
        {
            Field(runner, "_server").SetValue(runner, server);
            Field(runner, "_capture").SetValue(runner, capture);
            Field(runner, "_running").SetValue(runner, true);
            Call(runner, "NoteViewportMotion");
            var motion = Field(runner, "_motionUntilTicks");
            Check((long)motion.GetValue(runner) > Stopwatch.GetTimestamp(), "missing drag priority");
            Call(runner, "EndSessionState", "test");
            Check((long)motion.GetValue(runner) == 0, "drag priority leaked across sessions");
            Call(runner, "NoteSendLatency", 50L);
            long pause = (long)Field(runner, "_repairPauseUntilTicks").GetValue(runner);
            Check(pause > Stopwatch.GetTimestamp(), "slow send should pause repair scheduling");
            Check(!(bool)Call(runner, "TryScheduleRepairs", 1L), "repair scheduled during congestion pause");
        }
        Console.WriteLine("PASS 4:4:4 fallback diagnostics, session reset, settings persistence and repair backpressure");
    }

    private static void TestFullFrameRecovery()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 0, 1, 0, 1 }));
            PumpClient(window, 30);
            var all = new List<TestTile>
            {
                SolidTile(0, 0, 128, 128, 1, 2, 3, 1),
                SolidTile(128, 0, 128, 128, 4, 5, 6, 1),
                SolidTile(0, 128, 128, 128, 7, 8, 9, 1),
                SolidTile(128, 128, 128, 128, 10, 11, 12, 1),
            };

            // 采集中断时清空画布。同一分辨率恢复时必须等完整新底图。
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2 | 8, 128, 9, all)));
            WaitClientIdle(window);
            Check(Field(window, "_canvas").GetValue(window) != null, "initial capture");
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[4]));
            Check(Field(window, "_canvas").GetValue(window) == null &&
                !(bool)Field(window, "_hasReceivedFrame").GetValue(window), "stale desktop after capture loss");
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 0, 1, 0, 1 }));
            long displayed_before = (long)Field(window, "_totalDisplayed").GetValue(window);

            // 1. 缺最后一块的完整底图不能算完成，也不能清除补图请求。
            var missing = new List<TestTile> { all[0], all[1], all[2] };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2 | 8, 128, 10, missing)));
            WaitClientIdle(window);
            Check(!(bool)Field(window, "_hasTileBase").GetValue(window), "incomplete full frame marked complete");
            Check((int)Field(window, "_needsFullFrame").GetValue(window) == 1,
                "incomplete full frame cleared recovery");
            Check((bool)Field(window, "_skipPatches").GetValue(window),
                "incomplete full frame did not block later patches");
            Check((long)Field(window, "_totalDisplayed").GetValue(window) == displayed_before &&
                Field(window, "_canvas").GetValue(window) == null, "incomplete full frame displayed");

            // 2. 完整重发后恢复。
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2 | 8, 128, 11, all)));
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == displayed_before + 1,
                3000, "complete resend not displayed");
            WaitClientIdle(window);
            Check((bool)Field(window, "_hasTileBase").GetValue(window) &&
                (int)Field(window, "_needsFullFrame").GetValue(window) == 0, "complete resend state");

            // 3. 没有 FullFrameStart 的 FullFramePart 必须丢弃并要求完整底图。
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(2 | 8, 128, 12, all)));
            WaitClientIdle(window);
            Check(!(bool)Field(window, "_hasTileBase").GetValue(window) &&
                (int)Field(window, "_needsFullFrame").GetValue(window) == 1,
                "part without start was accepted");

            // 4. 多批完整底图缺少最后一块，已显示的完整画面不能被半帧污染。
            var previous_canvas = Field(window, "_canvas").GetValue(window);
            var first = new List<TestTile> { all[0], all[1] };
            var second = new List<TestTile> { all[2], all[3] };
            var changed = new List<TestTile> { SolidTile(0, 0, 128, 128, 83, 84, 85, 2), all[1] };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2, 128, 13, changed)));
            PumpClient(window, 15);
            WaitClientIdle(window);
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(2 | 8, 128, 13, new List<TestTile> { all[2] })));
            WaitClientIdle(window);
            Check(!(bool)Field(window, "_hasTileBase").GetValue(window) &&
                (int)Field(window, "_needsFullFrame").GetValue(window) == 1,
                "multi-batch incomplete full frame accepted");
            int width, height;
            Check(previous_canvas == Field(window, "_canvas").GetValue(window), "incomplete canvas swap");
            CheckBgrAt(ReadCanvas(window, out width, out height), width, 0, 0, 1, 2, 3, 0, "partial overwrite");

            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2, 128, 14, first)));
            PumpClient(window, 15);
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(2 | 8, 128, 14, second)));
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == displayed_before + 2,
                3000, "multi-batch resend not displayed");
            WaitClientIdle(window);
            Check((bool)Field(window, "_hasTileBase").GetValue(window) &&
                (int)Field(window, "_needsFullFrame").GetValue(window) == 0,
                "multi-batch complete state");
            var canvas = ReadCanvas(window, out width, out height);
            CheckBgrAt(canvas, width, 200, 200, 10, 11, 12, 0, "multi-batch tile 3");

            // 5. 完整底图中某批解码失败：后续批次丢弃，必须重新请求完整底图。
            var bad = new TestTile { X = 0, Y = 0, Width = 128, Height = 128,
                Encoding = TileEncoding.Jpeg, Version = 1, Data = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 } };
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2, 128, 15, new List<TestTile> { bad, all[1] })));
            PumpClient(window, 15);
            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(2 | 8, 128, 15, new List<TestTile> { all[2], all[3] })));
            WaitClientIdle(window);
            Check(!(bool)Field(window, "_hasTileBase").GetValue(window) &&
                (int)Field(window, "_needsFullFrame").GetValue(window) == 1,
                "corrupt full batch did not require recovery");

            Call(window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch,
                BuildTileBatch(1 | 2 | 8, 128, 16, all)));
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == displayed_before + 3,
                3000, "recovery after corrupt full batch");
            WaitClientIdle(window);
            Check((bool)Field(window, "_hasTileBase").GetValue(window), "recovery after corrupt base");
        }
        finally
        {
            window.Close();
        }

        // 6. 解码队列积压到上限时，接收线程不做同步等待，立即丢弃并请求完整底图。
        var blocked_window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(blocked_window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 0, 1, 0, 1 }));
            PumpClient(blocked_window, 20);
            Field(blocked_window, "_isDecodingBatch").SetValue(blocked_window, true);
            var one_tile = new List<TestTile> { SolidTile(0, 0, 128, 128, 1, 2, 3, 1) };
            byte[] start_payload = BuildTileBatch(1 | 2, 128, 20, one_tile);
            byte[] part_payload = BuildTileBatch(2, 128, 20, one_tile);
            var watch = Stopwatch.StartNew();
            Call(blocked_window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch, start_payload));
            for (int i = 0; i < 256; i++)
                Call(blocked_window, "HandleTileBatch", new ProtocolFrame(FrameType.TileBatch, part_payload));
            watch.Stop();
            Check(watch.ElapsedMilliseconds < 1000,
                "receive thread blocked on full decode queue: " + watch.ElapsedMilliseconds + "ms");
            Check((bool)Field(blocked_window, "_skipPatches").GetValue(blocked_window) &&
                (int)Field(blocked_window, "_needsFullFrame").GetValue(blocked_window) == 1,
                "full decode queue did not request recovery");
            object blocked_queue = Field(blocked_window, "_batchQueue").GetValue(blocked_window);
            Check((int)blocked_queue.GetType().GetProperty("Count").GetValue(blocked_queue, null) == 0,
                "full decode queue was not cleared");
        }
        finally
        {
            blocked_window.Close();
        }
        Console.WriteLine("PASS incomplete/corrupt full-frame recovery and non-blocking bounded decode queue");
    }
}
