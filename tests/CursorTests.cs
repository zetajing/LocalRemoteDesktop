using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalRemoteDesktop;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Network;

// 远端光标通道离线测试：形状解码、协议往返、客户端叠加层与服务端发送线程。不注入真实键鼠。
internal static partial class SessionTests
{
    private static Type GetCursorDecoder()
    {
        return typeof(ScreenCapture).Assembly.GetType("LocalRemoteDesktop.Capture.CursorShapeDecoder");
    }

    private static byte[] CallCursorDecode(int type, int width, int height, int pitch, byte[] buffer)
    {
        var decoder = GetCursorDecoder();
        var method = decoder.GetMethod("Decode", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Check(method != null, "missing CursorShapeDecoder.Decode");
        return (byte[])method.Invoke(null, new object[] { type, width, height, pitch, buffer, buffer.Length });
    }

    private static void TestCursorShapeDecoder()
    {
        // 彩色光标：2x2 BGRA，含透明像素。
        byte[] color = { 10, 20, 30, 255, 40, 50, 60, 0, 70, 80, 90, 128, 1, 2, 3, 255 };
        byte[] decoded = CallCursorDecode(2, 2, 2, 8, color);
        Check(decoded != null && decoded.Length == 16, "color cursor decode size");
        Check(decoded[0] == 10 && decoded[1] == 20 && decoded[2] == 30 && decoded[3] == 255, "color pixel 0");
        Check(decoded[7] == 0, "color transparent alpha");
        Check(decoded[11] == 128, "color partial alpha");

        // 全 0 alpha 的彩色光标按不透明处理。
        byte[] opaque = { 10, 20, 30, 0, 40, 50, 60, 0, 70, 80, 90, 0, 1, 2, 3, 0 };
        byte[] opaque_decoded = CallCursorDecode(2, 2, 2, 8, opaque);
        Check(opaque_decoded[3] == 255 && opaque_decoded[15] == 255, "opaque color alpha fallback");

        // 掩码彩色：alpha=0 覆盖，alpha=0xFF XOR 按透明处理。
        byte[] masked = { 10, 20, 30, 0, 40, 50, 60, 255, 70, 80, 90, 0, 1, 2, 3, 255 };
        byte[] masked_decoded = CallCursorDecode(4, 2, 2, 8, masked);
        Check(masked_decoded[3] == 255 && masked_decoded[7] == 0, "masked color alpha");

        // 单色光标：2x1，AND/XOR 各一行（pitch=4）。AND=1 透明。
        byte[] mono = { 0xC0, 0, 0, 0, 0x40, 0, 0, 0 };
        byte[] mono_decoded = CallCursorDecode(1, 2, 2, 4, mono);
        Check(mono_decoded != null && mono_decoded.Length == 8, "mono cursor decode size");
        Check(mono_decoded[3] == 0 && mono_decoded[7] == 0, "mono transparent pixels");
        // AND 两行 {0xC0,0x00}，XOR 两行 {0x40,0xFF}；第二行 AND=0、XOR=0xFF -> 两像素白色不透明。
        byte[] mono2 = { 0xC0, 0, 0, 0, 0x00, 0, 0, 0, 0x40, 0, 0, 0, 0xFF, 0, 0, 0 };
        byte[] mono2_decoded = CallCursorDecode(1, 2, 4, 4, mono2);
        Check(mono2_decoded[8] == 255 && mono2_decoded[11] == 255, "mono white pixel");
        Check(mono2_decoded[12] == 255 && mono2_decoded[15] == 255, "mono white pixel 2");

        Check(CallCursorDecode(1, 2, 3, 4, mono2) == null, "odd mask height");
        // 非法输入返回 null。
        Check(CallCursorDecode(2, 0, 2, 8, color) == null, "zero width cursor");
        Check(CallCursorDecode(99, 2, 2, 8, color) == null, "unknown cursor type");
        Check(CallCursorDecode(2, 2, 2, 4, color) == null, "color pitch too small");
        Console.WriteLine("PASS cursor shape decode: color/masked/monochrome and invalid input");
    }

    private static void TestCursorProtocol()
    {
        // 仅位置更新。
        var position = new CursorUpdateInfo { Visible = true, X = 100, Y = 200, HasShape = false };
        var frame = ProtocolFrame.CreateCursorUpdate(position);
        Check(frame.Type == FrameType.CursorUpdate && frame.Payload.Length == 16, "cursor position frame size");
        CursorUpdateInfo parsed;
        Check(ProtocolFrame.TryParseCursorUpdate(frame.Payload, out parsed), "parse position");
        Check(parsed.Visible && parsed.X == 100 && parsed.Y == 200 && !parsed.HasShape, "position round trip");

        // 含形状更新。
        byte[] shape = new byte[4 * 4 * 4];
        for (int i = 0; i < shape.Length; i++) shape[i] = (byte)(i % 256);
        var with_shape = new CursorUpdateInfo
        {
            Visible = true, X = 5, Y = 6, HasShape = true, Width = 4, Height = 4,
            HotspotX = 1, HotspotY = 2, ShapeBgra = shape,
        };
        var shape_frame = ProtocolFrame.CreateCursorUpdate(with_shape);
        Check(shape_frame.Payload.Length == 16 + 64, "cursor shape frame size");
        CursorUpdateInfo shape_parsed;
        Check(ProtocolFrame.TryParseCursorUpdate(shape_frame.Payload, out shape_parsed), "parse shape");
        Check(shape_parsed.HasShape && shape_parsed.Width == 4 && shape_parsed.Height == 4 &&
            shape_parsed.HotspotX == 1 && shape_parsed.HotspotY == 2, "shape round trip fields");
        for (int i = 0; i < shape.Length; i++)
            Check(shape_parsed.ShapeBgra[i] == shape[i], "shape round trip bytes");

        // 隐藏光标。
        var hidden = new CursorUpdateInfo { Visible = false, X = 0, Y = 0 };
        CursorUpdateInfo hidden_parsed;
        Check(ProtocolFrame.TryParseCursorUpdate(ProtocolFrame.CreateCursorUpdate(hidden).Payload,
            out hidden_parsed) && !hidden_parsed.Visible, "hidden cursor");

        // 非法负载。
        CursorUpdateInfo ignored;
        Check(!ProtocolFrame.TryParseCursorUpdate(new byte[10], out ignored), "short cursor payload");
        byte[] bad_version = (byte[])frame.Payload.Clone();
        bad_version[0] = 9;
        Check(!ProtocolFrame.TryParseCursorUpdate(bad_version, out ignored), "bad cursor version");
        Console.WriteLine("PASS cursor protocol round trip and validation");
    }

    private static void TestCursorOverlay()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                new byte[] { 0, 1, 0, 1 })); // 256x256
            PumpClient(window, 30);
            var image = (Image)window.FindName("RemoteImage");
            var cursor_image = (Image)window.FindName("RemoteCursorImage");
            // 隐藏测试窗口没有实际布局尺寸，手动给定画面尺寸以便计算光标缩放（scale=1）。
            image.Width = 256;
            image.Height = 256;
            Check(cursor_image.Visibility == Visibility.Collapsed, "cursor hidden before update");

            byte[] shape = new byte[8 * 8 * 4];
            for (int i = 3; i < shape.Length; i += 4) shape[i] = 255;
            var update = new CursorUpdateInfo
            {
                Visible = true, X = 50, Y = 60, HasShape = true, Width = 8, Height = 8,
                HotspotX = 0, HotspotY = 0, ShapeBgra = shape,
            };
            Call(window, "HandleCursorUpdate", ProtocolFrame.CreateCursorUpdate(update));
            PumpClient(window, 50);
            Check(cursor_image.Visibility == Visibility.Visible, "cursor not shown");
            Check(image.Cursor == Cursors.None, "local cursor not hidden over remote cursor");
            var host = (Grid)window.FindName("ViewportHost");
            Check(image.ForceCursor && !host.ForceCursor, "only the image should hide the local cursor");
            double scale = image.Width / 256.0;
            Check(Math.Abs(Canvas.GetLeft(cursor_image) - 50 * scale) < 1.0, "cursor x position");
            Check(Math.Abs(Canvas.GetTop(cursor_image) - 60 * scale) < 1.0, "cursor y position");

            // 仅位置更新移动光标。
            Call(window, "HandleCursorUpdate", ProtocolFrame.CreateCursorUpdate(
                new CursorUpdateInfo { Visible = true, X = 120, Y = 130 }));
            PumpClient(window, 50);
            Check(Math.Abs(Canvas.GetLeft(cursor_image) - 120 * scale) < 1.0, "cursor moved x");
            Check(Math.Abs(Canvas.GetTop(cursor_image) - 130 * scale) < 1.0, "cursor moved y");

            // 非零热点光标（如 I 形/手型）：形状左上角 = 热点坐标 - 热点偏移，指针尖端才对得上。
            var hotspot_update = new CursorUpdateInfo
            {
                Visible = true, X = 100, Y = 110, HasShape = true, Width = 8, Height = 8,
                HotspotX = 4, HotspotY = 4, ShapeBgra = shape,
            };
            Call(window, "HandleCursorUpdate", ProtocolFrame.CreateCursorUpdate(hotspot_update));
            PumpClient(window, 50);
            Check(Math.Abs(Canvas.GetLeft(cursor_image) - (100 - 4) * scale) < 1.0, "cursor hotspot x offset");
            Check(Math.Abs(Canvas.GetTop(cursor_image) - (110 - 4) * scale) < 1.0, "cursor hotspot y offset");
            // 后续仅位置更新仍沿用该热点偏移。
            Call(window, "HandleCursorUpdate", ProtocolFrame.CreateCursorUpdate(
                new CursorUpdateInfo { Visible = true, X = 150, Y = 160 }));
            PumpClient(window, 50);
            Check(Math.Abs(Canvas.GetLeft(cursor_image) - (150 - 4) * scale) < 1.0, "cursor hotspot persists x");
            Check(Math.Abs(Canvas.GetTop(cursor_image) - (160 - 4) * scale) < 1.0, "cursor hotspot persists y");

            // 隐藏光标恢复本地箭头。
            Call(window, "HandleCursorUpdate", ProtocolFrame.CreateCursorUpdate(
                new CursorUpdateInfo { Visible = false, X = 120, Y = 130 }));
            PumpClient(window, 50);
            Check(cursor_image.Visibility == Visibility.Collapsed, "cursor not hidden");
            Check(image.Cursor == Cursors.Arrow, "local cursor not restored");
            Check(!image.ForceCursor && !host.ForceCursor, "image cursor not restored");

            // 已合成到画面的指针不能再叠加一次，也不能出现本地白箭头。
            var embedded = ProtocolFrame.CreateCursorUpdate(new CursorUpdateInfo { X = 25, Y = 35 });
            embedded.Payload[1] = 4;
            Call(window, "HandleCursorUpdate", embedded);
            PumpClient(window, 30);
            Check(cursor_image.Visibility == Visibility.Collapsed && image.Cursor == Cursors.None,
                "composited cursor was drawn twice");
            var reset = ProtocolFrame.CreateCursorUpdate(new CursorUpdateInfo { Visible = true, X = 50, Y = 71 });
            reset.Payload[1] |= 8;
            Call(window, "HandleCursorUpdate", reset);
            PumpClient(window, 30);
            Check(cursor_image.Visibility == Visibility.Visible && Canvas.GetLeft(cursor_image) == 50 &&
                Canvas.GetTop(cursor_image) == 71 && Field(window, "_cursorShape").GetValue(window) == null,
                "stale hotspot after monitor change");
            Console.WriteLine("PASS client cursor overlay show/move/hide, hotspot alignment and local cursor swap");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestPointerLayout()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            var image = (Image)window.FindName("RemoteImage");
            var layer = (Canvas)window.FindName("CursorLayer");
            var host = (Grid)window.FindName("ViewportHost");
            var layout = typeof(ClientWindow).GetMethod("CalculateDisplayLayout", QUALITY_STATIC);
            var map = typeof(ClientWindow).GetMethod("TryMapPointer", QUALITY_STATIC);
            var random = new Random(734);
            int count = 0;
            foreach (int width in new[] { 1366, 1920, 2560, 3840 })
            {
                int height = width == 1366 ? 768 : width * 9 / 16;
                image.Source = new System.Windows.Media.Imaging.WriteableBitmap(
                    width, height, 96, 96, PixelFormats.Bgr24, null);
                foreach (double dpi in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
                foreach (int zoom in new[] { -2, -1, 0, 75, 100, 125, 150, 200 })
                {
                    // -2 / -1 / 0 分别表示适应、高清适应和物理像素 1:1。
                    object[] args = { width, height, 1280.0, 800.0, dpi, dpi,
                        zoom == -2, zoom == -1, zoom == 0, (double)zoom, 0.0, 0.0, 0.0, 0.0 };
                    layout.Invoke(null, args);
                    image.Width = layer.Width = (double)args[10];
                    image.Height = layer.Height = (double)args[11];
                    host.Width = (double)args[12];
                    host.Height = (double)args[13];
                    host.Measure(new Size(host.Width, host.Height));
                    host.Arrange(new Rect(0, 0, host.Width, host.Height));
                    Check(Math.Abs(image.ActualWidth - layer.ActualWidth) < 0.001 &&
                        Math.Abs(image.ActualHeight - layer.ActualHeight) < 0.001, "render size mismatch");
                    for (int i = 0; i < 105; i++)
                    {
                        int x = random.Next(width);
                        int y = random.Next(height);
                        if (i < 4)
                        {
                            x = (i & 1) == 0 ? 0 : width - 1;
                            y = (i & 2) == 0 ? 0 : height - 1;
                        }
                        if (i == 4)
                        {
                            x = width / 2;
                            y = height / 2;
                        }
                        var point = new Point(x * layer.ActualWidth / width, y * layer.ActualHeight / height);
                        var local = layer.TranslatePoint(point, image);
                        object[] pointer = { local, image.RenderSize, width, height, false, 0f, 0f };
                        Check((bool)map.Invoke(null, pointer), "valid pixel rejected " + local);
                        Check(Math.Round((float)pointer[5] * (width - 1)) == x &&
                            Math.Round((float)pointer[6] * (height - 1)) == y, "pointer drift");
                        count++;
                    }
                }
            }
            // 最后一组画面大于视口，检查滚动后从视口读到的图像坐标。
            var viewport = (ScrollViewer)window.FindName("Viewport");
            viewport.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            viewport.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            viewport.Measure(new Size(900, 600));
            viewport.Arrange(new Rect(0, 0, 900, 600));
            viewport.ScrollToHorizontalOffset(313);
            viewport.ScrollToVerticalOffset(217);
            viewport.UpdateLayout();
            var scrolled = viewport.TranslatePoint(new Point(100, 80), image);
            Check(Math.Abs(scrolled.X - 413) < 0.01 && Math.Abs(scrolled.Y - 297) < 0.01,
                "scroll offset mismatch " + scrolled);
            Console.WriteLine("PASS WPF image and cursor alignment: 160 layouts, {0} positions", count);
        }
        finally
        {
            window.Close();
        }
    }

    // 回环端只读命令帧，不调用系统输入 API。
    private static void TestPointerTargets()
    {
        var target = typeof(LocalRemoteDesktop.Input.InputSimulator).GetMethod("TryGetPointerTarget", QUALITY_STATIC);
        var bounds = new System.Drawing.Rectangle(-1920, -1080, 1920, 1080);
        object[] args = { 0f, 0f, bounds, null };
        Check((bool)target.Invoke(null, args) && (System.Drawing.Point)args[3] == bounds.Location,
            "negative monitor origin");
        args[0] = args[1] = 1f;
        Check((bool)target.Invoke(null, args) && (System.Drawing.Point)args[3] == new System.Drawing.Point(-1, -1),
            "monitor last pixel");
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, -0.1f, 1.1f })
        {
            args[1] = invalid;
            Check(!(bool)target.Invoke(null, args), "invalid pointer accepted");
        }
        var session = new LocalRemoteDesktop.Input.InputSession();
        Call(session, "MovePointer", float.NaN, 0f, bounds);
        Check((bool)session.GetType().GetProperty("PointerBlocked", PRIVATE).GetValue(session, null),
            "invalid move did not block clicks");
        Console.WriteLine("PASS negative monitor origin, last pixel, invalid movement guard");
    }

    private static void TestPointerCommands(TcpListener listener, int port)
    {
        var window = new ClientWindow("127.0.0.1", port);
        try
        {
            var client = new RemoteClient();
            Field(window, "_client").SetValue(window, client);
            Check(client.Connect("127.0.0.1", port), "pointer connect");
            Field(window, "_isConnected").SetValue(window, true);
            using (var peer = listener.AcceptTcpClient())
            {
                peer.ReceiveTimeout = 2000;
                var stream = peer.GetStream();
                Check(!(bool)Call(window, "CanControlInput"), "control allowed before session");
                WriteFrame(stream, ProtocolFrame.CreateSessionInfo(SessionPermissions.ControlInput));
                Check(SpinWait.SpinUntil(() => client.Permissions == SessionPermissions.ControlInput, 1500),
                    "pointer control permission");
                Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo,
                    new byte[] { 0, 1, 0, 1 }));
                var image = (Image)window.FindName("RemoteImage");
                image.Width = image.Height = 256;
                var cursor = (Image)window.FindName("RemoteCursorImage");
                var feedback = ProtocolFrame.CreateCursorUpdate(new CursorUpdateInfo { Visible = true, X = 7, Y = 9 });
                Call(window, "HandleCursorUpdate", feedback);
                PumpClient(window, 30);
                for (int i = 0; i < 2; i++)
                {
                    Call(window, "QueuePointerMove", 0.5f, 0.25f);
                    Call(window, "PressRemoteButton", MouseButton.Left);
                    Call(window, "ReleaseRemoteButtons", true, false);
                    Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseMove &&
                        ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseLeftDown &&
                        ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseLeftUp, "double click order");
                }
                Check(Math.Abs(Canvas.GetLeft(cursor) - 127.5) < 0.01, "local prediction missing");
                Call(window, "HandleCursorUpdate", feedback);
                PumpClient(window, 25);
                Check(Math.Abs(Canvas.GetLeft(cursor) - 127.5) < 0.01, "old feedback moved cursor");
                PumpClient(window, 200);
                Check(Canvas.GetLeft(cursor) == 7 && Canvas.GetTop(cursor) == 9, "remote correction missing");

                Call(window, "PressRemoteButton", MouseButton.Right);
                Call(window, "QueuePointerMove", 1f, 1f);
                image.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
                    { RoutedEvent = Mouse.LostMouseCaptureEvent });
                Call(window, "ReleaseRemoteButtons", true, true);
                Call(client, "QueueCommand", ProtocolFrame.CreateMouseWheel(-120));
                Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseRightDown &&
                    ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseMove &&
                    ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseRightUp, "right drag lost capture");
                var wheel = ProtocolFrame.ReadFrom(stream);
                Check(wheel.Type == FrameType.MouseWheel && BitConverter.ToInt32(wheel.Payload, 0) == -120,
                    "duplicate release or bad wheel");
                // 只测客户端入队到回环对端读完命令，不包含系统注入和画面回传。
                var elapsed = new double[100];
                var watch = new Stopwatch();
                for (int i = 0; i < elapsed.Length; i++)
                {
                    watch.Restart();
                    Call(window, "QueuePointerMove", 0.25f, 0.5f);
                    Call(window, "PressRemoteButton", MouseButton.Left);
                    Call(window, "QueuePointerMove", 0.25f, 0.5f);
                    Call(window, "ReleaseRemoteButtons", true, false);
                    Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseMove &&
                        ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseLeftDown &&
                        ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseMove &&
                        ProtocolFrame.ReadFrom(stream).Type == FrameType.MouseLeftUp, "click frame order");
                    elapsed[i] = watch.Elapsed.TotalMilliseconds;
                }
                Array.Sort(elapsed);
                Console.WriteLine("PASS 100 loopback clicks median={0:F2}ms P95={1:F2}ms", elapsed[49], elapsed[94]);
                Console.WriteLine("PASS pointer prediction, correction, double click frames, lost capture and wheel");
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestCursorSender()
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
                var accept = new Thread(() => Call(server, "AcceptLoop", listener));
                accept.IsBackground = true;
                accept.Start();
                using (var peer = new TcpClient("127.0.0.1", port))
                {
                    peer.ReceiveTimeout = 5000;
                    peer.NoDelay = true;
                    var stream = peer.GetStream();
                    Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.SessionInfo, "cursor session info");
                    Check(SpinWait.SpinUntil(() => server.IsConnected, 2000), "cursor session ready");
                    // 激活分块协议后光标线程才会发送。
                    WriteFrame(stream, new ProtocolFrame(FrameType.QualityRequest, new byte[] { 1, 1, 95, 0 }));
                    Call(runner, "StartCursorSender");
                    ProtocolFrame cursor_frame = null;
                    var watch = Stopwatch.StartNew();
                    while (watch.ElapsedMilliseconds < 4000)
                    {
                        var frame = ProtocolFrame.ReadFrom(stream);
                        if (frame.Type == FrameType.CursorUpdate)
                        {
                            cursor_frame = frame;
                            break;
                        }
                    }
                    Check(cursor_frame != null, "no CursorUpdate received");
                    CursorUpdateInfo info;
                    Check(ProtocolFrame.TryParseCursorUpdate(cursor_frame.Payload, out info),
                        "parse server cursor frame");
                    var bounds = capture.GetCaptureBounds();
                    Check(info.X >= 0 && info.X < bounds.Width && info.Y >= 0 && info.Y < bounds.Height,
                        "cursor position within capture bounds");
                    Console.WriteLine("PASS server cursor sender initial update at ({0},{1}) visible={2}",
                        info.X, info.Y, info.Visible);
                }
            }
        }
        finally
        {
            listener.Stop();
        }
    }
}
