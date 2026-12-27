using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using LocalRemoteDesktop;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Network;

internal static partial class SessionTests
{
    private static void TestBacklog()
    {
        var window = new ClientWindow("127.0.0.1", 8932);
        try
        {
            Call(window, "HandleScreenInfo", new ProtocolFrame(FrameType.ScreenInfo, new byte[] { 8, 0, 8, 0 }));
            Field(window, "_isDecodingFrame").SetValue(window, true);
            var jpeg = new byte[] { 255, 216, 255, 0 };
            var tile = ProtocolFrame.CreateTile(1, 1, 2, 2, jpeg);
            Call(window, "HandleTileImage", tile);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 10000; i++)
            {
                Call(window, "HandleTileImage", tile);
                Check(watch.ElapsedMilliseconds < 2000, "repeated receive stall");
            }
            Check((int)Field(window, "_recoveryGeneration").GetValue(window) == 1, "repeated recovery");
            Call(window, "HandleTileImage", ProtocolFrame.CreateTile(0, 0, 8, 8, jpeg));
            Check(!(bool)Field(window, "_skipPatches").GetValue(window), "patches still blocked");
            Console.WriteLine("PASS 10000 stalled patches in {0}ms, one recovery", watch.ElapsedMilliseconds);
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestWorkerShutdown(TcpListener listener, int port)
    {
        for (int i = 0; i < 100; i++)
        {
            var window = new ClientWindow("127.0.0.1", port);
            try
            {
                Check(Field(window, "_clipboard").GetValue(window) == null, "worker before connection");
                var client = new RemoteClient();
                Field(window, "_client").SetValue(window, client);
                client.Disconnected += () => Call(window, "OnDisconnected");
                Check(client.Connect("127.0.0.1", port), "worker connection");
                Thread file;
                Thread clipboard;
                using (var peer = listener.AcceptTcpClient())
                {
                    Check((bool)Call(window, "StartSessionWorkers"), "worker startup");
                    file = (Thread)Field(window, "_fileTransferThread").GetValue(window);
                    object sync = Field(window, "_clipboard").GetValue(window);
                    clipboard = (Thread)Field(sync, "_worker").GetValue(sync);
                }
                Check(file.Join(2000) && clipboard.Join(2000), "worker survived disconnect");
                Check(!(bool)Call(window, "StartSessionWorkers"), "worker restarted after disconnect");
            }
            finally
            {
                window.Close();
            }
        }
        Console.WriteLine("PASS 100 disconnects, both workers exited before window close");
    }

    // 用阻塞的流模拟磁盘停顿，通过真实回环接收线程继续发文件块和心跳。
    private sealed class SlowStream : MemoryStream
    {
        public readonly ManualResetEventSlim Busy = new ManualResetEventSlim();
        public readonly ManualResetEventSlim Resume = new ManualResetEventSlim();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Busy.Set();
            Check(Resume.Wait(5000), "disk simulation timeout");
        }
    }

    private static void TestSlowDisk(ServerRunner runner, NetworkStream stream, long session, int blockSize)
    {
        object file = Activator.CreateInstance(typeof(ServerRunner).GetNestedType("IncomingFile",
            System.Reflection.BindingFlags.NonPublic));
        file.GetType().GetField("Session").SetValue(file, session);
        Field(runner, "_incomingFile").SetValue(runner, file);
        var disk = new SlowStream();
        Exception error = null;
        var writer = new Thread(() =>
        {
            try { Call(runner, "WriteFileBlocks", file, disk, long.MaxValue); }
            catch (Exception ex) { error = ex.GetBaseException(); }
        });
        writer.IsBackground = true;
        writer.Start();
        try
        {
            var block = new ProtocolFrame(FrameType.FileData, new byte[blockSize]);
            WriteFrame(stream, block);
            Check(disk.Busy.Wait(2000), "writer never started");
            int count = Math.Min(256, 8 * 1024 * 1024 / blockSize);
            for (int i = 0; i <= count; i++)
                WriteFrame(stream, block);
            WriteFrame(stream, new ProtocolFrame(FrameType.Heartbeat, new byte[8]));
            Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.Heartbeat, "heartbeat stalled");
            Check((bool)file.GetType().GetField("Overflow").GetValue(file), "unbounded queue");
            Check((int)file.GetType().GetField("PendingBytes").GetValue(file) == 0, "retained blocks");
        }
        finally
        {
            disk.Resume.Set();
            Check(writer.Join(2000), "writer stuck");
            Call(runner, "CancelIncomingFile");
            disk.Busy.Dispose();
            disk.Resume.Dispose();
            disk.Dispose();
        }
        Check(error is InvalidDataException && error.Message.Contains("积压"), "overflow not reported");
    }

    private static void TestFileReceiver()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string name = "lrd-test-" + Guid.NewGuid().ToString("N") + ".bin";
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), name);
        try
        {
            using (var runner = new ServerRunner())
            {
                var server = new RemoteServer();
                Field(runner, "_server").SetValue(runner, server);
                Field(runner, "_running").SetValue(runner, true);
                Field(runner, "_sessionPermissions").SetValue(runner, SessionPermissions.ReceiveFiles);
                Field(server, "_listener").SetValue(server, listener);
                Field(server, "_running").SetValue(server, true);
                server.FrameReceived += frame => Call(runner, "OnFrameReceived", frame);
                var ended = typeof(RemoteServer).GetEvent("SessionEnded", PRIVATE);
                var cleanup = new Action(() => Call(runner, "OnSessionEnded"));
                ended.GetAddMethod(true).Invoke(server, new object[] { cleanup });
                var accept = new Thread(() => Call(server, "AcceptLoop", listener));
                accept.IsBackground = true;
                accept.Start();
                Thread fileWriter;
                using (var peer = new TcpClient("127.0.0.1", port))
                {
                    peer.ReceiveTimeout = 3000;
                    peer.SendTimeout = 3000;
                    peer.NoDelay = true;
                    var stream = peer.GetStream();
                    Check(ProtocolFrame.ReadFrom(stream).Type == FrameType.SessionInfo, "session");
                    Check(SpinWait.SpinUntil(() => server.IsConnected, 2000), "file session not ready");
                    TestSlowDisk(runner, stream, GetSession(server), 8);
                    TestSlowDisk(runner, stream, GetSession(server), 65540);

                    // 先故意发错序号，再用同一连接写入唯一命名的测试文件，逐字节核对后清理。
                    var request = new byte[9 + name.Length];
                    BitConverter.GetBytes(2L).CopyTo(request, 0);
                    Encoding.UTF8.GetBytes(name).CopyTo(request, 9);
                    for (int id = 1; id <= 2; id++)
                    {
                        WriteFrame(stream, FileMessage(FrameType.FileRequest, id, request));
                        var reply = ProtocolFrame.ReadFrom(stream);
                        Check(reply.Payload[0] == (byte)FrameType.FileAccept, "accept");
                        WriteFrame(stream, FileMessage(FrameType.FileData, id, new byte[] { 0, 0, 0, 0, 42 }));
                        WriteFrame(stream, FileMessage(FrameType.FileData, id, new byte[] { (byte)(3 - id), 0, 0, 0, 43 }));
                        WriteFrame(stream, FileMessage(FrameType.FileEnd, id, new byte[0]));
                        reply = ProtocolFrame.ReadFrom(stream);
                        Check(reply.Payload[0] == (byte)FrameType.FileTransferResult &&
                            BitConverter.ToInt32(reply.Payload, 1) == id && reply.Payload[5] == id - 1, "result");
                        Check(File.Exists(path) == (id == 2), "unexpected commit");
                    }
                    Check(BitConverter.ToString(File.ReadAllBytes(path)) == "2A-2B", "saved bytes");
                    File.Delete(path);
                    WriteFrame(stream, FileMessage(FrameType.FileRequest, 3, request));
                    Check(ProtocolFrame.ReadFrom(stream).Payload[0] == (byte)FrameType.FileAccept, "partial accept");
                    WriteFrame(stream, FileMessage(FrameType.FileData, 3, new byte[] { 0, 0, 0, 0, 44 }));
                    fileWriter = (Thread)Field(runner, "_fileWriter").GetValue(runner);
                }
                Check(fileWriter.Join(3000) && !File.Exists(path), "partial transfer survived disconnect");
            }
            Console.WriteLine("PASS slow disk heartbeat, byte and count limits, sequence failure, atomic save, cancel");
        }
        finally
        {
            listener.Stop();
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
