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
        private Thread _acceptThread;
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
                    return _running && _connection != null;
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

        private void AcceptLoop(TcpListener listener)
        {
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

                    pendingClient.ReceiveTimeout = 0; // 长连接，不设读超时
                    pendingClient.SendTimeout = 5000;
                    pendingClient.NoDelay = true;
                    pendingStream = pendingClient.GetStream();

                    var connection = new Connection(pendingClient, pendingStream);
                    if (!PromotePendingClient(pendingClient, connection))
                    {
                        connection.Dispose();
                        pendingStream = null;
                        pendingClient = null;
                        break;
                    }

                    promoted = true;
                    pendingStream = null;
                    pendingClient = null;

                    // 必须在接收线程启动之前触发：业务帧不能早于会话状态就绪到达。
                    RaiseSessionStarted(SessionPermissions.All);

                    // 能力帧必须在接收线程之前写入：控制端收到它才允许注入键鼠。
                    if (!SendSessionInfo(connection))
                    {
                        RemoveConnection(connection);
                        break;
                    }

                    var receiveThread = new Thread(() => ReceiveLoop(connection))
                    {
                        IsBackground = true,
                        Name = "ServerReceive"
                    };
                    try
                    {
                        receiveThread.Start();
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

        private void RaiseSessionStarted(SessionPermissions permissions)
        {
            var handler = SessionStarted;
            if (handler == null)
                return;

            try
            {
                handler(permissions);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] SessionStarted handler failed: {ex.Message}");
            }
        }

        private static bool SendSessionInfo(Connection connection)
        {
            try
            {
                var data = ProtocolFrame.CreateSessionInfo(SessionPermissions.All).Serialize();
                connection.Stream.Write(data, 0, data.Length);
                connection.Stream.Flush();
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] Send SessionInfo failed: {ex.Message}");
                return false;
            }
        }

        private void ReceiveLoop(Connection connection)
        {
            try
            {
                while (IsCurrentConnection(connection))
                {
                    var frame = ProtocolFrame.ReadFrom(connection.Stream);
                    FrameReceived?.Invoke(frame);
                }
            }
            catch (Exception ex)
            {
                if (IsRunning())
                {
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
            lock (_sendLock)
            {
                Connection connection;
                lock (_stateLock)
                {
                    if (!_running || _connection == null)
                        return;
                    connection = _connection;
                }

                try
                {
                    var data = frame.Serialize();
                    connection.Stream.Write(data, 0, data.Length);
                    connection.Stream.Flush();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Send failed: {ex.Message}");
                    RemoveConnection(connection);
                }
            }
        }

        /// <summary>
        /// 尝试发送一帧，网络写入可能阻塞时返回 false 而不阻塞调用方。
        /// 画面帧走这里：编码完成后不能被慢网络拖住，否则帧率会被带宽卡死。
        /// </summary>
        public bool TrySend(ProtocolFrame frame)
        {
            if (!Monitor.TryEnter(_sendLock))
                return false;

            try
            {
                Connection connection;
                lock (_stateLock)
                {
                    if (!_running || _connection == null)
                        return false;
                    connection = _connection;
                }

                try
                {
                    var data = frame.Serialize();
                    connection.Stream.Write(data, 0, data.Length);
                    connection.Stream.Flush();
                    return true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Send failed: {ex.Message}");
                    RemoveConnection(connection);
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
            TcpListener listener;
            TcpClient pendingClient;
            Connection connection;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _running = false;
                listener = _listener;
                pendingClient = _pendingClient;
                connection = _connection;
                _listener = null;
                _pendingClient = null;
                _connection = null;
                _acceptThread = null;
            }

            listener?.Stop();
            pendingClient?.Close();
            connection?.Dispose();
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
                if (ReferenceEquals(_connection, connection))
                    _connection = null;
            }

            connection.Dispose();
        }
    }
}
