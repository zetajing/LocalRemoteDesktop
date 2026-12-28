using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Interop;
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
internal static partial class SessionTests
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
            Check((int)Field(window, "_needsFullFrame").GetValue(window) == 1, "stale full cleared recovery");
            Field(newTile, "RecoveryGeneration").SetValue(newTile, Field(window, "_recoveryGeneration").GetValue(window));
            Call(window, "DisplayPixels", newTile, 1280, 720);
            var canvas = (WriteableBitmap)Field(window, "_canvas").GetValue(window);
            Check(canvas.PixelWidth == 1280 && canvas.PixelHeight == 720, "wrong resolution");
            Check((int)Field(window, "_needsFullFrame").GetValue(window) == 0, "recovery flag");
            var patch = Activator.CreateInstance(tileType, 2, 1279, 719, 1, 1, new byte[0]);
            Call(window, "DisplayPixels", patch, 1, 1);
            Check(Field(window, "_canvas").GetValue(window) == canvas, "unexpected canvas reset");
            Check(canvas.Format == PixelFormats.Bgr24, "wrong pixel format");
            var oddPatch = Activator.CreateInstance(tileType, 2, 1277, 718, 3, 2, new byte[0]);
            var colors = new byte[] { 0, 0, 255, 0, 255, 0, 255, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
            Field(window, "_decodedPixels").SetValue(window, colors);
            Call(window, "DisplayPixels", oddPatch, 3, 2);
            var actual = new byte[18];
            canvas.CopyPixels(new System.Windows.Int32Rect(1277, 718, 3, 2), actual, 9, 0);
            Check(BitConverter.ToString(actual) == BitConverter.ToString(colors), "odd stride or color corruption");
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
                Field(window, "_decodedPixels").SetValue(window, new byte[4096]);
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
                Check(((byte[])Field(window, "_decodedPixels").GetValue(window)).Length == 8 * 8 * 3,
                    "oversized buffer after resize");
                Check((int)Field(window, "_needsFullFrame").GetValue(window) == 0, "refresh still pending");
                Console.WriteLine("PASS corrupt JPEG, network request and WPF decode recovery");
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestPointerMapping()
    {
        var map = typeof(ClientWindow).GetMethod("TryMapPointer", BindingFlags.NonPublic | BindingFlags.Static);
        // 1920×1080 画面在 960×640 窗口中，上下黑边各 50。
        object[] args = { new System.Windows.Point(480, 20), new System.Windows.Size(960, 640),
            1920, 1080, false, 0f, 0f };
        Check(!(bool)map.Invoke(null, args), "letterbox click");
        args[4] = true;
        Check((bool)map.Invoke(null, args) && (float)args[6] == 0, "drag outside");
        args[4] = false;
        for (int i = 0; i < 1920; i++)
        {
            int row = i % 1080;
            args[0] = new System.Windows.Point(i / 2.0, 50 + row / 2.0);
            Check((bool)map.Invoke(null, args) && Math.Round((float)args[5] * 1919) == i &&
                Math.Round((float)args[6] * 1079) == row, "pixel mismatch");
        }
        Console.WriteLine("PASS 1920 mouse positions, black bars and drag clipping");
    }

    private static void TestKeyboard(TcpListener listener, int port)
    {
        // 仅在隐藏的 WPF 画面上路由按键，回环对端只读协议，不向实际桌面注入输入。
        var window = new ClientWindow("127.0.0.1", port);
        try
        {
            var image = (System.Windows.Controls.Image)window.FindName("RemoteImage");
            Check(image.Focusable && !InputMethod.GetIsInputMethodEnabled(image), "keyboard focus or IME");
            var client = new RemoteClient();
            Field(window, "_client").SetValue(window, client);
            Check(client.Connect("127.0.0.1", port), "keyboard connect");
            Field(window, "_isConnected").SetValue(window, true);
            var options = new HwndSourceParameters("KeyboardTest") { WindowStyle = 0 };
            using (var source = new HwndSource(options))
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 2000;
                var stream = peer.GetStream();
                WriteFrame(stream, ProtocolFrame.CreateSessionInfo(SessionPermissions.ControlInput));
                Check(SpinWait.SpinUntil(() => client.Permissions == SessionPermissions.ControlInput, 1500), "keyboard permission");
                foreach (var key in new[] { Key.A, Key.D1, Key.Space, Key.Tab, Key.Return, Key.Back, Key.Left })
                {
                    foreach (bool down in new[] { true, false })
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key);
                        args.RoutedEvent = down ? Keyboard.PreviewKeyDownEvent : Keyboard.PreviewKeyUpEvent;
                        image.RaiseEvent(args);
                        Check(args.Handled, "unhandled " + key);
                        var frame = ProtocolFrame.ReadFrom(stream);
                        Check(frame.Type == (down ? FrameType.KeyDown : FrameType.KeyUp) &&
                            BitConverter.ToInt32(frame.Payload, 0) == KeyInterop.VirtualKeyFromKey(key), "key mismatch");
                    }
                }
                image.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.LeftCtrl)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Call(window, "ReleaseRemoteKeys");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.KeyDown &&
                    ProtocolFrame.ReadFrom(stream).Type == FrameType.KeyUp, "stuck Ctrl");
                Call(window, "ReleaseRemoteKeys");
                Check(!stream.DataAvailable, "duplicate key up");
                Console.WriteLine("PASS WPF keyboard focus settings, typing, editing and modifier release");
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
                Call(client, "QueueCommand", ProtocolFrame.CreateMouseMove(0.25f, 0.5f));
                Call(client, "QueueCommand", new ProtocolFrame(FrameType.MouseLeftDown, null));
                Call(client, "QueueCommand", ProtocolFrame.CreateMouseMove(1, 1));
                Call(client, "QueueCommand", new ProtocolFrame(FrameType.MouseLeftUp, null));
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseMove, "click position");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseLeftDown, "click down");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseMove, "drag position");
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseLeftUp, "click release");
                Console.WriteLine("PASS 1000 moves, key order and refresh");
            }
        }
    }

    private static long GetSession(RemoteServer server)
    {
        return (long)typeof(RemoteServer).GetProperty("CurrentSessionId", PRIVATE).GetValue(server, null);
    }

    private static void TestSessions(TcpListener listener, int port, int sessions)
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
            for (int i = 0; i < sessions; i++)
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
                    if (i == 49 || i == sessions / 2 || i == sessions - 2)
                        Snapshot("Session " + (i + 1));
                    if (i == sessions - 1)
                        Check(SpinWait.SpinUntil(() => !server.IsConnected, 20000), "idle timeout");
                }
                Check(SpinWait.SpinUntil(() => Field(server, "_connection").GetValue(server) == null, 2000), "cleanup");
            }
            Console.WriteLine("PASS " + sessions + " sessions, first packet, stale send rejection and idle timeout");
        }
    }

    private static void WriteFrame(NetworkStream stream, ProtocolFrame frame)
    {
        byte[] bytes = frame.Serialize();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void TestHeartbeat(TcpListener listener, int port)
    {
        using (var client = new RemoteClient())
        {
            Check(client.Connect("127.0.0.1", port), "heartbeat connect");
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 5000;
                var stream = peer.GetStream();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                // STA 线程只处理网络对端，不调度 WPF 消息，覆盖原先 15 秒误断开的场景。
                for (int i = 0; i < 9; i++)
                {
                    var beat = ProtocolFrame.ReadFrom(stream);
                    Check(beat.Type == FrameType.Heartbeat, "missing heartbeat");
                    WriteFrame(stream, beat);
                }
                Check(client.IsConnected && watch.Elapsed.TotalSeconds > 15, "UI stall disconnect");
                Console.WriteLine("PASS 9 heartbeats during UI stall");
            }
        }
    }

    private static ProtocolFrame FileMessage(FrameType type, int id, byte[] data)
    {
        var method = typeof(ProtocolFrame).GetMethod("ForFile", BindingFlags.Static | BindingFlags.NonPublic);
        return (ProtocolFrame)method.Invoke(null, new object[] { type, id, data });
    }

    private static void TestFileProtocol(TcpListener listener, int port, bool numbered)
    {
        var source = new byte[1024 * 1024 + 37];
        new Random(7).NextBytes(source);
        string path = Path.GetTempFileName();
        var window = new ClientWindow("127.0.0.1", port);
        try
        {
            File.WriteAllBytes(path, source);
            var client = new RemoteClient();
            Field(window, "_client").SetValue(window, client);
            client.FrameReceived += frame => Call(window, "OnFrameReceived", frame);
            Check(client.Connect("127.0.0.1", port), "file connect");
            Check((bool)Call(window, "StartSessionWorkers"), "file worker startup");
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 4000;
                var stream = peer.GetStream();
                var caps = numbered ? new byte[] { 4, 1 } : new byte[] { 4 };
                WriteFrame(stream, new ProtocolFrame(FrameType.SessionInfo, caps));
                Check(SpinWait.SpinUntil(() => client.Permissions == SessionPermissions.ReceiveFiles, 2000), "caps");
                Call(window, "QueueFileBatch", (object)new[] { path });
                var request = ProtocolFrame.ReadFrom(stream);
                int id = 0;
                if (numbered)
                {
                    Check(request.Type == FrameType.FileEnvelope, "file extension");
                    id = BitConverter.ToInt32(request.Payload, 1);
                    Check(id > 0 && request.Payload[0] == (byte)FrameType.FileRequest, "request ID");
                    WriteFrame(stream, FileMessage(FrameType.FileReject, id + 1, new byte[0]));
                }
                else
                    Check(request.Type == FrameType.FileRequest, "legacy request");

                WriteFrame(stream, FileMessage(FrameType.FileAccept, id, new byte[0]));
                int position = 0, sequence = 0;
                while (true)
                {
                    var packet = ProtocolFrame.ReadFrom(stream);
                    if (packet.Type == FrameType.Heartbeat)
                    {
                        WriteFrame(stream, packet);
                        continue;
                    }
                    int offset = numbered ? 5 : 0;
                    if (numbered)
                        Check(BitConverter.ToInt32(packet.Payload, 1) == id, "wrong transfer ID");
                    var type = numbered ? (FrameType)packet.Payload[0] : packet.Type;
                    if (type == FrameType.FileEnd)
                        break;
                    Check(type == FrameType.FileData, "file block type");
                    Check(BitConverter.ToInt32(packet.Payload, offset) == sequence++, "block order");
                    for (int i = offset + 4; i < packet.Payload.Length; i++)
                        Check(source[position++] == packet.Payload[i], "file content");
                }
                Check(position == source.Length, "incomplete file");
                WriteFrame(stream, FileMessage(FrameType.FileTransferResult, id, new byte[] { 1 }));
                Check(SpinWait.SpinUntil(() => (int)Field(window, "_activeTransferId").GetValue(window) == -1, 2000),
                    "transfer not closed");
                Check(Field(window, "_fileReplyKind").GetValue(window).ToString() == "Completed", "not accepted");
                // 同批第二个文件遇忙后，第三个不能继续发送。普通路径错误只跳过当前文件。
                Call(window, "QueueFileBatch", (object)new[] { path, path, path });
                foreach (string reason in new[] { "文件路径无效", "文件接收忙，请稍后重试" })
                {
                    var next = ProtocolFrame.ReadFrom(stream);
                    int nextId = numbered ? BitConverter.ToInt32(next.Payload, 1) : 0;
                    WriteFrame(stream, FileMessage(FrameType.FileReject, nextId, System.Text.Encoding.UTF8.GetBytes(reason)));
                }
                Check(SpinWait.SpinUntil(() =>
                {
                    var status = (string)Field(window, "_pendingStatus").GetValue(window);
                    return status != null && status.Contains("失败 2") && status.Contains("未发送 1");
                }, 1500), "batch failed to stop");
                Check(!stream.DataAvailable, "unexpected retry");
                Console.WriteLine("PASS file bytes={0}, numbered={1}", position, numbered);
            }
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    private static void TestClippedCopy()
    {
        byte[] source = new byte[60], dest = new byte[48];
        for (int i = 0; i < source.Length; i++)
            source[i] = (byte)(i + 1);
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(source, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var method = typeof(LocalRemoteDesktop.Capture.DXGICapture).GetMethod("CopyBgraRegion",
                BindingFlags.Static | BindingFlags.NonPublic);
            var rect = Activator.CreateInstance(method.GetParameters()[4].ParameterType, 1, 1, 3, 3);
            method.Invoke(null, new object[] { pin.AddrOfPinnedObject(), 20, dest, 16, rect });
            for (int i = 0; i < dest.Length; i++)
            {
                int row = i / 16, col = i % 16;
                int expected = row >= 1 && col >= 4 && col < 12 ? source[row * 20 + col] : 0;
                Check(dest[i] == expected, "row pitch or clipping");
            }
            Console.WriteLine("PASS partial SDR copy, padded row pitch");
        }
        finally
        {
            pin.Free();
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            TestHdr();
            if (args.Length > 2 && bool.Parse(args[2]))
                return 0;
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            System.Threading.Tasks.Task.Run(() => TestMovingRegion()).GetAwaiter().GetResult();
            TestClickRedraw();
            TestImageEncoder();
            TestTileEncoderModes();
            TestDisplayLayout();
            TestClientTileBatch();
            TestScrollBacklog();
            TestFullFrameRecovery();
            TestCursorShapeDecoder();
            TestCursorProtocol();
            TestCursorOverlay();
            TestPointerLayout();
            TestPointerTargets();
            TestPointerCommands(listener, port);
            TestCursorSender();
            TestBacklog();
            TestWorkerShutdown(listener, port);
            TestFileReceiver();
            TestCanvas();
            TestRecovery(listener, port);
            TestPointerMapping();
            TestQualityNegotiation(listener, port);
            TestServerTileSender();
            TestStaticRepairScheduling();
            TestQualityFallbackAndSettings();
            TestKeyboard(listener, port);
            TestCommands(listener, port);
            int seconds = int.Parse(args[0]);
            TestFileProtocol(listener, port, false);
            TestFileProtocol(listener, port, true);
            TestClippedCopy();
            TestHeartbeat(listener, port);
            TestSessions(listener, port, int.Parse(args[1]));
            if (seconds > 0)
            {
                TestVideo(seconds);
                TestTileStream(seconds);
            }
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
