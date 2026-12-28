using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalRemoteDesktop;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Models;

internal static partial class SessionTests
{
    private static void Snapshot(string label)
    {
        using (var process = Process.GetCurrentProcess())
        {
            Console.WriteLine("{0} privateMiB={1:F1} managedMiB={2:F1} handles={3} threads={4} Gen2={5} CPU={6:F1}s",
                label, process.PrivateMemorySize64 / 1048576.0, GC.GetTotalMemory(false) / 1048576.0,
                process.HandleCount, process.Threads.Count, GC.CollectionCount(2), process.TotalProcessorTime.TotalSeconds);
        }
    }

    // 使用固定随机种子的复杂画面，只比较协议打包到 WPF 画布的路径，不采集用户桌面。
    private static void TestVideo(int seconds)
    {
        var pixels = new byte[1920 * 1080 * 4];
        new Random(1).NextBytes(pixels);
        var bitmap = BitmapSource.Create(1920, 1080, 96, 96, PixelFormats.Bgr32, null, pixels, 7680);
        var encoder = new JpegBitmapEncoder { QualityLevel = 80 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = new MemoryStream())
        {
            encoder.Save(output);
            var jpeg = output.ToArray();
            Console.WriteLine("1920x1080 JPEG bytes={0}", jpeg.Length);
            RunVideo(jpeg, Math.Min(15, seconds), false);
            RunVideo(jpeg, seconds, true);
        }
    }

    private static void RunVideo(byte[] jpeg, int seconds, bool reuse)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var pool = Activator.CreateInstance(typeof(ProtocolFrame).Assembly.GetType("LocalRemoteDesktop.Models.FrameBuffers"));
        var read = typeof(ProtocolFrame).GetMethod("ReadIncoming", hidden);
        var fromBuffer = typeof(ProtocolFrame).GetMethod("FromTileBuffer", hidden);
        var tile = new ScreenCapture.TileInfo { Width = 1920, Height = 1080, JpegData = new byte[jpeg.Length + 128] };
        Buffer.BlockCopy(jpeg, 0, tile.JpegData, 0, jpeg.Length);
        tile.GetType().GetProperty("JpegLength", PRIVATE).SetValue(tile, jpeg.Length, null);
        var window = new ClientWindow("127.0.0.1", 8932);
        var tileType = typeof(ClientWindow).GetNestedType("TileFrame", BindingFlags.NonPublic);
        var stream = new MemoryStream();
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 128, 7, 56, 4 }));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int initial = GC.CollectionCount(2);
            int count = 0, next = 15;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                object image;
                ProtocolFrame received = null;
                if (reuse)
                {
                    stream.SetLength(0);
                    var frame = fromBuffer.Invoke(null, new object[] { tile });
                    Call(frame, "WriteTo", stream);
                    Check(stream.Length == jpeg.Length + 13, "pooled payload included unused bytes");
                    stream.Position = 0;
                    received = (ProtocolFrame)read.Invoke(null, new object[] { stream, pool });
                    image = Activator.CreateInstance(tileType, 1, 0, 0, 1920, 1080, received.Payload);
                    Field(image, "Offset").SetValue(image, 8);
                    Field(image, "Count").SetValue(image, jpeg.Length);
                }
                else
                {
                    var packet = ProtocolFrame.CreateTile(0, 0, 1920, 1080, jpeg).Serialize();
                    var raw = ProtocolFrame.ReadFrom(new MemoryStream(packet));
                    var copy = new byte[raw.Payload.Length - 8];
                    Buffer.BlockCopy(raw.Payload, 8, copy, 0, copy.Length);
                    image = Activator.CreateInstance(tileType, 1, 0, 0, 1920, 1080, copy);
                }
                Call(window, "DecodeAndDisplay", image);
                if (reuse)
                    Call(received, "ReleaseImage");
                count++;
                if (watch.Elapsed.TotalSeconds >= next)
                {
                    Snapshot(next + "s frames=" + count);
                    next += 15;
                }
            }
            Check((long)Field(window, "_totalDisplayed").GetValue(window) == count, "not displayed");
            Console.WriteLine("{0} seconds={1:F2} frames={2} fps={3:F2} Gen2 delta={4}",
                reuse ? "pooled" : "legacy", watch.Elapsed.TotalSeconds, count,
                count / watch.Elapsed.TotalSeconds, GC.CollectionCount(2) - initial);
        }
        finally
        {
            stream.Dispose();
            window.Close();
        }
    }

    // 新分块协议的持续解码/写画布压力测试，不采集真实桌面。
    private static void TestTileStream(int seconds)
    {
        if (seconds <= 0)
            return;
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 0, 2, 0, 2 }));
            PumpClient(window, 30);
            byte[] raw = BuildPatternBgr(128, 128, 21);
            var initial = new List<TestTile>();
            for (int row = 0; row < 4; row++)
            {
                for (int col = 0; col < 4; col++)
                {
                    initial.Add(new TestTile
                    {
                        X = col * 128, Y = row * 128, Width = 128, Height = 128,
                        Encoding = TileEncoding.RawBgr24, Version = 1, Data = raw,
                    });
                }
            }
            for (int batch = 0; batch < 4; batch++)
            {
                var tiles = initial.GetRange(batch * 4, 4);
                byte flags = (byte)((batch == 0 ? 1 : 0) | 2 | (batch == 3 ? 8 : 0));
                SendTileBatchOnBackground(window, BuildTileBatch(flags, 128, 1, tiles));
            }
            WaitClient(window, () => (long)Field(window, "_totalDisplayed").GetValue(window) == 1,
                3000, "tile stress initial frame");
            WaitClientIdle(window);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Snapshot("TileStream initial");
            int initial_gen2 = GC.CollectionCount(2);
            var watch = Stopwatch.StartNew();
            int frames = 0;
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                uint version = (uint)(frames + 2);
                var tiles = new List<TestTile>();
                for (int i = 0; i < 4; i++)
                {
                    int index = (frames * 4 + i) % 16;
                    tiles.Add(new TestTile
                    {
                        X = (index % 4) * 128, Y = (index / 4) * 128, Width = 128, Height = 128,
                        Encoding = TileEncoding.RawBgr24, Version = version, Data = raw,
                    });
                }
                SendTileBatchOnBackground(window, BuildTileBatch(8, 128, (uint)(frames + 2), tiles));
                frames++;
                if (frames % 100 == 0)
                    Snapshot("TileStream frames=" + frames);
            }
            WaitClientIdle(window);
            Snapshot("TileStream end frames=" + frames);
            Check((long)Field(window, "_totalDisplayed").GetValue(window) == 1 + frames,
                "tile stress frame count");
            Console.WriteLine("PASS tile stream seconds={0:F2} frames={1} fps={2:F1} Gen2 delta={3}",
                watch.Elapsed.TotalSeconds, frames, frames / watch.Elapsed.TotalSeconds,
                GC.CollectionCount(2) - initial_gen2);
        }
        finally
        {
            window.Close();
        }
    }
}
