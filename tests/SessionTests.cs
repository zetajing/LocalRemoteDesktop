using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Windows.Media.Imaging;
using LocalRemoteDesktop;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Network;

// 只使用回环地址和未显示的窗口，不启动桌面采集或真实键鼠注入。
internal static class SessionTests
{
    private const BindingFlags PRIVATE = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Check(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }

    private static FieldInfo Field(object target, string name)
    {
        return target.GetType().GetField(name, PRIVATE);
    }

    private static object Call(object target, string method, params object[] args)
    {
        return target.GetType().GetMethod(method, PRIVATE).Invoke(target, args);
    }

    private static void TestCanvas()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            var tileType = typeof(ClientWindow).GetNestedType("TileFrame", BindingFlags.NonPublic);
            var oldTile = Activator.CreateInstance(tileType, 1, 0, 0, 1920, 1080, new byte[0]);
            var newTile = Activator.CreateInstance(tileType, 2, 0, 0, 1280, 720, new byte[0]);
            Field(window, "_decodedPixels").SetValue(window, new byte[1920 * 1080 * 4]);
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 128, 7, 56, 4 }));
            Call(window, "DisplayPixels", oldTile, 1920, 1080);
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 0, 5, 208, 2 }));
            Call(window, "DisplayPixels", oldTile, 1920, 1080);
            Check(Field(window, "_canvas").GetValue(window) == null, "stale frame after resize");
            Call(window, "ReportFirstFrameError", "test");
            Call(window, "DisplayPixels", newTile, 1280, 720);
            var canvas = (WriteableBitmap)Field(window, "_canvas").GetValue(window);
            Check(canvas.PixelWidth == 1280 && canvas.PixelHeight == 720, "wrong resolution");
            Check((int)Field(window, "_needsFullFrame").GetValue(window) == 0, "recovery flag");
            var patch = Activator.CreateInstance(tileType, 2, 1279, 719, 1, 1, new byte[0]);
            Call(window, "DisplayPixels", patch, 1, 1);
            Check(Field(window, "_canvas").GetValue(window) == canvas, "unexpected canvas reset");
            Console.WriteLine("PASS resize, stale frame, full refresh and edge tile");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestRecovery(TcpListener listener, int port)
    {
        var window = new ClientWindow("127.0.0.1", port);
        try
        {
            var client = new RemoteClient();
            Field(window, "_client").SetValue(window, client);
            Check(client.Connect("127.0.0.1", port), "recovery connect");
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 3000;
                Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 8, 0, 8, 0 }));
                var corrupt = new byte[] { 255, 216, 255, 0 };
                Call(window, "HandleTileImage", ProtocolFrame.CreateTile(0, 0, 8, 8, corrupt));
                Check(ProtocolFrame.ReadFrom(peer.GetStream()).Type == FrameType.RequestFullFrame, "missing request");

                var bitmap = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgr32, null, new byte[256], 32);
                var encoder = new JpegBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    Call(window, "HandleTileImage", ProtocolFrame.CreateTile(0, 0, 8, 8, stream.ToArray()));
                }

                var watch = System.Diagnostics.Stopwatch.StartNew();
                while ((int)Field(window, "_needsFullFrame").GetValue(window) != 0 && watch.ElapsedMilliseconds < 3000)
                {
                    window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                    Thread.Sleep(5);
                }
                Check((long)Field(window, "_totalDisplayed").GetValue(window) == 1, "JPEG not restored");
                Check((int)Field(window, "_needsFullFrame").GetValue(window) == 0, "refresh still pending");
                Console.WriteLine("PASS corrupt JPEG, network request and WPF decode recovery");
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestCommands(TcpListener listener, int port)
    {
        using (var client = new RemoteClient())
        {
            Check(client.Connect("127.0.0.1", port), "connect");
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 3000;
                // 模拟文件线程占用发送锁。界面仍应能立即入队。
                lock (Field(client, "_sendLock").GetValue(client))
                {
                    for (int i = 0; i < 1000; i++)
                        Call(client, "QueueCommand", new ProtocolFrame(FrameType.MouseMove, BitConverter.GetBytes(i)));
                    Call(client, "QueueCommand", new ProtocolFrame(FrameType.KeyDown, new byte[4]));
                    Call(client, "QueueCommand", new ProtocolFrame(FrameType.KeyUp, new byte[4]));
                    Call(client, "QueueCommand", new ProtocolFrame(FrameType.RequestFullFrame, null));
                }

                var stream = peer.GetStream();
                var move = ProtocolFrame.ReadFrom(stream);
                if (BitConverter.ToInt32(move.Payload, 0) != 999)
                    move = ProtocolFrame.ReadFrom(stream);
                Check(move.Type == FrameType.MouseMove && BitConverter.ToInt32(move.Payload, 0) == 999, "move");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.KeyDown, "key down");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.KeyUp, "key up");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.RequestFullFrame, "refresh");
                Console.WriteLine("PASS 1000 moves, key order and refresh");
            }
        }
    }

    private static long GetSession(RemoteServer server)
    {
        return (long)typeof(RemoteServer).GetProperty("CurrentSessionId", PRIVATE).GetValue(server, null);
    }

    private static void TestSessions(TcpListener listener, int port)
    {
        using (var server = new RemoteServer())
        {
            // 复用真实接收循环，限定测试监听在 127.0.0.1。
            Field(server, "_listener").SetValue(server, listener);
            Field(server, "_running").SetValue(server, true);
            server.SessionStarted += permissions => server.Send(new ProtocolFrame(FrameType.TileEnd, null));
            var thread = new Thread(() => Call(server, "AcceptLoop", listener));
            thread.IsBackground = true;
            thread.Start();
            long previous = 0;
            for (int i = 0; i < 25; i++)
            {
                using (var peer = new TcpClient("127.0.0.1", port))
                {
                    peer.ReceiveTimeout = 3000;
                    var stream = peer.GetStream();
                    Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.SessionInfo, "first frame");
                    Check(SpinWait.SpinUntil(() => server.IsConnected, 2000), "not ready");
                    long current = GetSession(server);
                    var image = new ProtocolFrame(FrameType.TileImage, new byte[1]);
                    Check(!(bool)Call(server, "SendForSession", previous, image, true), "old frame sent");
                    server.Send(new ProtocolFrame(FrameType.Heartbeat, null));
                    Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.Heartbeat, "wrong session");
                    previous = current;
                    if (i == 24)
                        Check(SpinWait.SpinUntil(() => !server.IsConnected, 20000), "idle timeout");
                }
                Check(SpinWait.SpinUntil(() => Field(server, "_connection").GetValue(server) == null, 2000), "cleanup");
            }
            Console.WriteLine("PASS 25 sessions, first packet, stale send rejection and idle timeout");
        }
    }

    [STAThread]
    private static int Main()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            TestCanvas();
            TestRecovery(listener, port);
            TestCommands(listener, port);
            TestSessions(listener, port);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            listener.Stop();
        }
    }
}
