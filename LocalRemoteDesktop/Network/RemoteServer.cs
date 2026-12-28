using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LocalRemoteDesktop.Models;

namespace LocalRemoteDesktop.Network
{
    /// <summary>
    /// 被控端。局域网内明文直连：不认证、不加密，连接建立后立即开始传输。
    ///
    /// 安全边界由网络本身承担——请只在可信局域网内使用。
    /// 已有会话时不替换，而是以 busy 拒绝新申请。
    /// </summary>
    public class RemoteServer : IDisposable
    {
        private sealed class Connection : IDisposable
        {
            internal long SessionId;
            internal readonly TcpClient Client;
            internal readonly NetworkStream Stream;

            internal Connection(TcpClient client, NetworkStream stream)
            {
                Client = client;
                Stream = stream;
            }

            public void Dispose()
            {
                try
                {
                    Stream?.Close();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Close stream failed: {ex.Message}");
                }

                try
                {
                    Client?.Close();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Close client failed: {ex.Message}");
                }
            }
        }

        private readonly object _stateLock = new object();
        private readonly object _sendLock = new object();

        private TcpListener _listener;
        private TcpClient _pendingClient;
        private Connection _connection;
        private long _nextSessionId;
        internal event Action SessionEnded;

        // 0 表示尚未就绪。画面在采集前记下编号，发送时再核对。
        internal long CurrentSessionId
        {
            get
            {
                lock (_stateLock)
                    return _connection?.SessionId ?? 0;
            }
        }
        private Thread _acceptThread;
        private Thread _receiver;
        private bool _running;
        private bool _disposed;

        public event Action<ProtocolFrame> FrameReceived;

        /// <summary>新会话已建立。参数为本会话获得的能力（当前恒为全部权限）。</summary>
        public event Action<SessionPermissions> SessionStarted;

        /// <summary>仅当建立业务连接后才为 true。</summary>
        public bool IsConnected
        {
            get
            {
                lock (_stateLock)
                    return _running && _connection != null && _connection.SessionId != 0;
            }
        }

        /// <summary>当前控制端的远端地址；没有连接时为 null。</summary>
        public string CurrentClientAddress
        {
            get
            {
                lock (_stateLock)
                {
                    if (!_running || _connection == null)
                        return null;

                    try
                    {
                        return _connection.Client?.Client?.RemoteEndPoint?.ToString();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[RemoteServer] Read remote endpoint failed: {ex.Message}");
                        return null;
                    }
                }
            }
        }

        public void Start(int port)
        {
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                try
                {
                    listener.Start();
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    // 端口被别的程序（或本程序的另一个实例）占用。
                    // 直接抛原始 socket 异常时上层只会看到「套接字地址重复」，看不懂。
                    throw new InvalidOperationException(
                        $"端口 {port} 已被占用，可能已经有一个 LocalRemoteDesktop 在运行。", ex);
                }

                lock (_stateLock)
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(RemoteServer));
                    if (_running)
                        throw new InvalidOperationException("服务端已经启动。");

                    _listener = listener;
                    _running = true;
                }

                // 闭包必须捕获稳定的局部副本；下面会将 listener 置空以转移所有权。
                var listenerForThread = listener;
                var acceptThread = new Thread(() => AcceptLoop(listenerForThread))
                {
                    IsBackground = true,
                    Name = "ServerAccept"
                };
                lock (_stateLock)
                    _acceptThread = acceptThread;

                acceptThread.Start();
                listener = null;
            }
            finally
            {
                listener?.Stop();
            }
        }

        // 服务端只允许一个会话，整个监听周期复用一个接收线程。
        private void ReceiveSessions()
        {
            while (true)
            {
                Connection current;
                lock (_stateLock)
                {
                    while (_running && (_connection == null || _connection.SessionId == 0))
                        Monitor.Wait(_stateLock);
                    if (!_running)
                        return;
                    current = _connection;
                }

                ReceiveLoop(current);
            }
        }

        private void AcceptLoop(TcpListener listener)
        {
            lock (_stateLock)
            {
                if (!_running)
                    return;
                _receiver = new Thread(ReceiveSessions)
                {
                    IsBackground = true,
                    Name = "ServerReceive",
                    Priority = ThreadPriority.AboveNormal
                };
                _receiver.Start();
            }

            while (IsRunning())
            {
                TcpClient pendingClient = null;
                NetworkStream pendingStream = null;
                var promoted = false;

                try
                {
                    pendingClient = listener.AcceptTcpClient();
                    if (!RegisterPendingClient(pendingClient))
                        break;

                    pendingClient.ReceiveTimeout = ProtocolFrame.ReceiveTimeoutMilliseconds;
                    pendingClient.SendTimeout = 5000;
                    pendingClient.NoDelay = true;
                    pendingStream = pendingClient.GetStream();

                    var connection = new Connection(pendingClient, pendingStream);
                    if (!PromotePendingClient(pendingClient, connection))
                    {
                        // 忙时由 finally 关闭本次连接，继续接收后续的重连请求。
                        continue;
                    }

                    promoted = true;
                    pendingStream = null;
                    pendingClient = null;

                    try
                    {
                        // 先保留连接位置，初始化完成前其他线程拿不到有效的会话编号。
                        SessionStarted?.Invoke(SessionPermissions.All);
                        lock (_sendLock)
                        {
                            // 权限 + 文件编号版本 1 + 分块/画质协议版本 2；旧控制端只读取第 1 字节。
                            var info = ProtocolFrame.CreateServerSessionInfo(SessionPermissions.All);
                            var bytes = info.Serialize();
                            connection.Stream.Write(bytes, 0, bytes.Length);
                            lock (_stateLock)
                            {
                                if (!_running)
                                    return;
                                connection.SessionId = ++_nextSessionId;
                                Monitor.PulseAll(_stateLock);
                            }
                        }
                    }
                    catch
                    {
                        RemoveConnection(connection);
                        throw;
                    }

                    System.Diagnostics.Debug.WriteLine("[RemoteServer] Client connected");
                }
                catch (ObjectDisposedException)
                {
                    if (!IsRunning())
                        break;
                }
                catch (Exception ex)
                {
                    if (IsRunning())
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[RemoteServer] Accept failed: {ex.Message}");
                    }
                }
                finally
                {
                    if (!promoted)
                    {
                        ClearPendingClient(pendingClient);
                        pendingStream?.Close();
                        pendingClient?.Close();
                    }
                }
            }
        }

        private void ReceiveLoop(Connection connection)
        {
            try
            {
                while (IsCurrentConnection(connection))
                {
                    var frame = ProtocolFrame.ReadFrom(connection.Stream);
                    if (IsCurrentConnection(connection))
                        FrameReceived?.Invoke(frame);
                }
            }
            catch (Exception ex)
            {
                if (IsRunning())
                {
                    if (ex.InnerException is SocketException socket && socket.SocketErrorCode == SocketError.TimedOut)
                        Utils.FrameDiagnostics.RecordEvent("被控端等待读取数据超时，断开连接");
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Receive failed: {ex.Message}");
                }
            }
            finally
            {
                RemoveConnection(connection);
            }
        }

        /// <summary>发送一帧数据（线程安全）。</summary>
        public void Send(ProtocolFrame frame)
        {
            SendForSession(CurrentSessionId, frame);
        }

        /// <summary>发送通道忙时立即返回 false，取得通道后仍受网络写超时限制。</summary>
        public bool TrySend(ProtocolFrame frame)
        {
            return SendForSession(CurrentSessionId, frame, false);
        }

        internal bool SendForSession(long sessionId, ProtocolFrame frame, bool waitForLock = true)
        {
            if (sessionId == 0 || !Monitor.TryEnter(_sendLock, waitForLock ? Timeout.Infinite : 0))
                return false;

            try
            {
                Connection connection;
                lock (_stateLock)
                {
                    connection = _connection;
                    if (!_running || connection == null || connection.SessionId != sessionId)
                        return false;
                }

                try
                {
                    frame.WriteTo(connection.Stream);
                    return true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[RemoteServer] Send failed: {ex.Message}");
                    // 关闭流唤醒接收线程，由它在本次业务处理结束后统一清理。
                    connection.Dispose();
                    return false;
                }
            }
            finally
            {
                Monitor.Exit(_sendLock);
            }
        }

        public void Dispose()
        {
            Thread acceptThread;
            TcpListener listener;
            TcpClient pendingClient;
            Connection connection;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _running = false;
                Monitor.PulseAll(_stateLock);
                listener = _listener;
                pendingClient = _pendingClient;
                connection = _connection;
                _listener = null;
                _pendingClient = null;
                _connection = null;
                acceptThread = _acceptThread;
                _acceptThread = null;
            }

            listener?.Stop();
            pendingClient?.Close();
            connection?.Dispose();
            if (acceptThread != null && acceptThread != Thread.CurrentThread && acceptThread.IsAlive)
                acceptThread.Join(1000);
            var receiver = _receiver;
            if (receiver != null && receiver != Thread.CurrentThread && receiver.IsAlive && !receiver.Join(1500))
                Utils.FrameDiagnostics.RecordEvent("接收线程仍在结束业务处理");
        }

        private bool IsRunning()
        {
            lock (_stateLock)
                return _running;
        }

        private bool RegisterPendingClient(TcpClient client)
        {
            lock (_stateLock)
            {
                if (!_running)
                {
                    client.Close();
                    return false;
                }

                _pendingClient = client;
                return true;
            }
        }

        private bool PromotePendingClient(TcpClient pendingClient, Connection connection)
        {
            lock (_stateLock)
            {
                if (!_running || !ReferenceEquals(_pendingClient, pendingClient) ||
                    _connection != null)
                {
                    return false;
                }

                _pendingClient = null;
                _connection = connection;
                return true;
            }
        }

        private void ClearPendingClient(TcpClient pendingClient)
        {
            if (pendingClient == null)
                return;

            lock (_stateLock)
            {
                if (ReferenceEquals(_pendingClient, pendingClient))
                    _pendingClient = null;
            }
        }

        private bool IsCurrentConnection(Connection connection)
        {
            lock (_stateLock)
            {
                return _running && ReferenceEquals(_connection, connection);
            }
        }

        private void RemoveConnection(Connection connection)
        {
            lock (_stateLock)
            {
                if (!ReferenceEquals(_connection, connection))
                    return;
                connection.SessionId = 0;
            }

            connection.Dispose();
            try
            {
                // 释放按键并撤销旧文件任务后才允许新连接，临时文件由写入线程清理。
                SessionEnded?.Invoke();
            }
            catch (Exception ex)
            {
                Utils.FrameDiagnostics.RecordEvent("会话清理失败：" + ex.Message);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_connection, connection))
                        _connection = null;
                }
            }
        }
    }
}
