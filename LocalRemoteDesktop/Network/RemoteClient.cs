using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LocalRemoteDesktop.Models;

namespace LocalRemoteDesktop.Network
{
    /// <summary>
    /// 控制端。局域网内明文直连：不认证、不加密。
    /// </summary>
    public class RemoteClient : IDisposable
    {
        private readonly object _stateLock = new object();
        private readonly object _connectLock = new object();
        private readonly object _sendLock = new object();

        private TcpClient _client;
        private NetworkStream _stream;
        // 只排队界面命令。文件线程仍逐块同步写入，避免整份文件进入内存。
        private const int MaxQueuedCommands = 256;
        private readonly LinkedList<ProtocolFrame> _commands = new LinkedList<ProtocolFrame>();
        private bool _isSendingCommands;
        private SessionPermissions _permissions = SessionPermissions.None;
        private bool _running;
        private bool _disposed;
        private const int MaxCommandBytes = 4 * 1024 * 1024;
        private const int HeartbeatIntervalMs = 2000;
        private const int ConnectTimeoutMs = 10000;
        private int _queuedBytes;
        private Timer _heartbeat;
        private long _lastPong;
        private TcpClient _connecting;
        internal bool SupportsFileIds { get; private set; }
        internal bool SupportsTileProtocol { get; private set; }
        internal Action<ProtocolFrame> ReceiveImage { get; set; }

        public event Action<ProtocolFrame> FrameReceived;
        public event Action Disconnected;

        /// <summary>实际连接到的地址，主机名解析后用它判断是否出现反向连接。</summary>
        internal string RemoteAddress { get; private set; }

        /// <summary>TCP 建立并进入业务传输状态后为 true。</summary>
        public bool IsConnected
        {
            get
            {
                lock (_stateLock)
                    return _running && _client != null;
            }
        }

        /// <summary>
        /// 被控端授予本会话的能力。收到 SessionInfo 之前按只读处理，
        /// 避免授权帧到达前把键鼠发出去。
        /// </summary>
        public SessionPermissions Permissions
        {
            get
            {
                lock (_stateLock)
                    return _permissions;
            }
        }

        public bool Connect(string host, int port)
        {
            lock (_connectLock)
            {
                TcpClient client = null;
                NetworkStream stream = null;
                var ownershipTransferred = false;

                try
                {
                    lock (_stateLock)
                    {
                        if (_disposed || _running || _client != null)
                            return false;
                    }

                    if (string.IsNullOrWhiteSpace(host))
                        throw new ArgumentException("远程主机不能为空。", nameof(host));
                    if (port < 1 || port > 65535)
                        throw new ArgumentOutOfRangeException(nameof(port));

                    client = new TcpClient
                    {
                        ReceiveTimeout = ProtocolFrame.ReceiveTimeoutMilliseconds,
                        SendTimeout = 5000,
                        NoDelay = true
                    };
                    lock (_stateLock)
                    {
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(RemoteClient));
                        _connecting = client;
                    }

                    var pending = client.BeginConnect(host, port, null, null);
                    using (var ready = pending.AsyncWaitHandle)
                    {
                        if (!ready.WaitOne(ConnectTimeoutMs))
                            throw new TimeoutException("连接远程电脑超时");
                        client.EndConnect(pending);
                    }
                    RemoteAddress = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                    stream = client.GetStream();

                    var receiveThread = new Thread(() => ReceiveLoop(client, stream))
                    {
                        IsBackground = true,
                        Name = "ClientReceive",
                        Priority = ThreadPriority.AboveNormal
                    };

                    lock (_stateLock)
                    {
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(RemoteClient));

                        _connecting = null;
                        _client = client;
                        _queuedBytes = 0;
                        SupportsFileIds = false;
                        SupportsTileProtocol = false;
                        _stream = stream;
                        _commands.Clear();
                        _isSendingCommands = false;
                        _permissions = SessionPermissions.None;
                        _running = true;
                        _lastPong = System.Diagnostics.Stopwatch.GetTimestamp();
                        _heartbeat = new Timer(CheckHeartbeat, client, HeartbeatIntervalMs, HeartbeatIntervalMs);
                        ownershipTransferred = true;
                    }

                    try
                    {
                        // 每个连接复用一条发送线程，避免鼠标连续移动时反复排队到线程池。
                        var sender = new Thread(() => SendCommands(client))
                        {
                            IsBackground = true,
                            Name = "ClientCommands",
                            Priority = ThreadPriority.AboveNormal
                        };
                        sender.Start();
                        receiveThread.Start();
                    }
                    catch
                    {
                        DisconnectConnection(client, false);
                        throw;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteClient] Connect failed: {ex.Message}");

                    lock (_stateLock)
                        _connecting = null;

                    if (!ownershipTransferred)
                    {
                        stream?.Close();
                        client?.Close();
                    }
                    return false;
                }
            }
        }

        // UI 停顿时仍要保活。即使视频一直到达，也要能识别对端不再处理输入的情况。
        private void CheckHeartbeat(object state)
        {
            var client = (TcpClient)state;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_stateLock)
            {
                if (!_running || client != _client)
                    return;
            }

            if (now - Interlocked.Read(ref _lastPong) > 30L * System.Diagnostics.Stopwatch.Frequency)
            {
                Utils.FrameDiagnostics.RecordEvent("控制端 30 秒无心跳应答，断开连接");
                DisconnectConnection(client, true);
                return;
            }
            Enqueue(new ProtocolFrame(FrameType.Heartbeat, BitConverter.GetBytes(now)), client);
        }

        private void ReceiveLoop(TcpClient client, NetworkStream stream)
        {
            try
            {
                var buffers = new FrameBuffers();
                while (IsCurrentConnection(client))
                {
                    var receiveImage = ReceiveImage;
                    var frame = ProtocolFrame.ReadIncoming(stream, receiveImage == null ? null : buffers);

                    lock (_stateLock)
                    {
                        if (!_running || _client != client)
                        {
                            frame.ReleaseImage();
                            return;
                        }
                        if (frame.Type == FrameType.SessionInfo)
                        {
                            _permissions = ProtocolFrame.ParseSessionInfo(frame.Payload);
                            SupportsFileIds = ProtocolFrame.SupportsFileIds(frame.Payload);
                            SupportsTileProtocol = ProtocolFrame.SupportsTileProtocol(frame.Payload);
                        }
                        if (frame.Type == FrameType.Heartbeat && frame.Payload.Length == 8)
                            _lastPong = System.Diagnostics.Stopwatch.GetTimestamp();
                    }

                    if ((frame.Type == FrameType.TileImage || frame.Type == FrameType.TileBatch) &&
                        receiveImage != null)
                        receiveImage(frame);
                    else
                        FrameReceived?.Invoke(frame);
                }
            }
            catch (Exception ex)
            {
                if (ex.InnerException is SocketException socket && socket.SocketErrorCode == SocketError.TimedOut)
                    Utils.FrameDiagnostics.RecordEvent("控制端等待读取数据超时，断开连接");
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteClient] Receive failed: {ex.Message}");
            }
            finally
            {
                DisconnectConnection(client, true);
            }
        }

        /// <summary>界面只入队。仅合并相邻的鼠标移动，保留按下、释放和滚轮的先后顺序。</summary>
        internal void QueueCommand(ProtocolFrame frame)
        {
            Enqueue(frame, null);
        }

        private void Enqueue(ProtocolFrame frame, TcpClient expected)
        {
            TcpClient client;
            lock (_stateLock)
            {
                if (!_running || (expected != null && expected != _client))
                    return;

                client = _client;
                if (frame.Type == FrameType.MouseMove && _commands.Last?.Value.Type == FrameType.MouseMove)
                {
                    _commands.Last.Value = frame;
                    return;
                }

                int bytes = frame.Payload.Length + 5;
                if (_commands.Count < MaxQueuedCommands && bytes <= MaxCommandBytes - _queuedBytes)
                {
                    _queuedBytes += bytes;
                    _commands.AddLast(frame);
                    if (!_isSendingCommands)
                    {
                        _isSendingCommands = true;
                        Monitor.PulseAll(_stateLock);
                    }
                    return;
                }
            }

            // 堵塞时不能只丢弃 KeyUp 等命令。结束会话，让被控端统一释放键鼠。
            Utils.FrameDiagnostics.RecordEvent("控制端发送队列已满，断开连接");
            DisconnectConnection(client, true);
        }

        private void SendCommands(TcpClient client)
        {
            while (true)
            {
                ProtocolFrame frame;
                lock (_stateLock)
                {
                    while (_running && _client == client && _commands.Count == 0)
                    {
                        _isSendingCommands = false;
                        Monitor.PulseAll(_stateLock);
                        Monitor.Wait(_stateLock);
                    }
                    if (!_running || _client != client)
                        return;
                    frame = _commands.First.Value;
                    _commands.RemoveFirst();
                    _queuedBytes -= frame.Payload.Length + 5;
                }

                SendToClient(client, frame);
            }
        }

        /// <summary>同步发送一帧，供后台文件传输线程使用。</summary>
        public void Send(ProtocolFrame frame)
        {
            TcpClient client;
            lock (_stateLock)
            {
                client = _client;
                // 文件分块之间优先让出发送通道，但持续输入不能饿死文件线程。
                if (_isSendingCommands)
                    Monitor.Wait(_stateLock, 20);
            }
            SendToClient(client, frame);
        }

        private void SendToClient(TcpClient client, ProtocolFrame frame)
        {
            NetworkStream stream;
            lock (_sendLock)
            {
                lock (_stateLock)
                {
                    if (!_running || _client != client)
                        return;

                    stream = _stream;
                }

                try
                {
                    frame.WriteTo(stream);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteClient] Send failed: {ex.Message}");
                    DisconnectConnection(client, true);
                }
            }
        }

        internal void EndUncertainTransfer()
        {
            TcpClient client;
            lock (_stateLock)
                client = _client;
            if (client != null)
                DisconnectConnection(client, true);
        }

        public void Dispose()
        {
            TcpClient client;
            NetworkStream stream;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _connecting?.Close();
                _heartbeat?.Dispose();
                _heartbeat = null;
                _running = false;
                _permissions = SessionPermissions.None;
                client = _client;
                stream = _stream;
                _client = null;
                _stream = null;
                _commands.Clear();
                Monitor.PulseAll(_stateLock);
            }

            stream?.Close();
            client?.Close();
        }

        private bool IsCurrentConnection(TcpClient client)
        {
            lock (_stateLock)
            {
                return _running && ReferenceEquals(_client, client);
            }
        }

        private void DisconnectConnection(TcpClient client, bool notify)
        {
            NetworkStream stream = null;
            var wasCurrent = false;

            lock (_stateLock)
            {
                if (ReferenceEquals(_client, client))
                {
                    wasCurrent = _running;
                    _heartbeat?.Dispose();
                    _heartbeat = null;
                    _running = false;
                    _permissions = SessionPermissions.None;
                    stream = _stream;
                    _client = null;
                    _stream = null;
                    _commands.Clear();
                    Monitor.PulseAll(_stateLock);
                }
            }

            stream?.Close();
            client?.Close();

            if (notify && wasCurrent)
            {
                Disconnected?.Invoke();
            }
        }
    }
}
