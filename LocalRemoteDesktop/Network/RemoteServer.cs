using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Security;

namespace LocalRemoteDesktop.Network
{
    /// <summary>一次待本机确认的连接申请。</summary>
    public sealed class ConnectionRequest
    {
        private readonly ManualResetEventSlim _verdictEvent = new ManualResetEventSlim(false);
        private readonly object _verdictLock = new object();
        private readonly DateTime _deadlineUtc;
        private SessionVerdict? _verdict;

        internal ConnectionRequest(string remoteAddress, int timeoutMilliseconds)
        {
            RemoteAddress = remoteAddress;
            _deadlineUtc = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        }

        public string RemoteAddress { get; }

        /// <summary>
        /// 提交裁决。只有第一次生效；已超时或已裁决时返回 false。
        /// </summary>
        public bool TryResolve(SessionVerdict verdict)
        {
            lock (_verdictLock)
            {
                if (_verdict.HasValue || DateTime.UtcNow > _deadlineUtc)
                    return false;

                _verdict = verdict;
            }

            _verdictEvent.Set();
            return true;
        }

        /// <summary>阻塞等待裁决；超时或收到取消信号时返回 Deny。</summary>
        internal SessionVerdict WaitForVerdict(CancellationToken cancellationToken)
        {
            var remaining = _deadlineUtc - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    _verdictEvent.Wait(remaining, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // 服务端正在关闭，按拒绝处理。
                }
            }

            lock (_verdictLock)
                return _verdict ?? SessionVerdict.Deny;
        }

        internal void WakeUp() => _verdictEvent.Set();
    }

    /// <summary>
    /// 被控端。未通过访问码挑战响应的 TCP 连接不会成为当前连接，也不会分发业务帧。
    ///
    /// 通过认证的连接还要等本机用户确认：每个连接都会触发 <see cref="ConnectionRequested"/>，
    /// 由本机裁决后才开始传输画面和接收输入。同一时刻只保留一个待确认申请；
    /// 已有会话时不替换，而是以 busy 拒绝新申请。
    /// </summary>
    public class RemoteServer : IDisposable
    {
        private const int DefaultVerdictTimeoutMilliseconds = 30000;

        private sealed class AuthenticatedConnection : IDisposable
        {
            internal readonly TcpClient Client;
            internal readonly NetworkStream Stream;
            internal readonly SecureSession Session;

            internal AuthenticatedConnection(
                TcpClient client,
                NetworkStream stream,
                SecureSession session)
            {
                Client = client;
                Stream = stream;
                Session = session;
            }

            public void Dispose()
            {
                Stream.Close();
                Client.Close();
                Session?.Dispose();
            }
        }

        private readonly object _stateLock = new object();
        private readonly object _sendLock = new object();
        private readonly CancellationTokenSource _shutdownCancellation =
            new CancellationTokenSource();

        private TcpListener _listener;
        private TcpClient _pendingClient;
        private ConnectionRequest _pendingRequest;
        private AuthenticatedConnection _connection;
        private Thread _acceptThread;
        private byte[] _preSharedKey;
        private bool _accessCodeEnabled;
        private bool _running;
        private bool _disposed;

        public event Action<ProtocolFrame> FrameReceived;

        /// <summary>
        /// 有待确认的连接申请。处理方必须在后台线程裁决（例如弹窗），
        /// 因为本事件在接收线程上同步触发。
        /// </summary>
        public event Action<ConnectionRequest> ConnectionRequested;

        /// <summary>
        /// 新会话已放行并下发 SessionInfo。参数为本会话获得的能力。
        /// 在本事件返回前不会分发任何业务帧，因此处理方可以在这里准备会话状态。
        /// </summary>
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

        public void Start(int port, string accessCode)
        {
            Start(port, accessCode, true);
        }

        public void Start(int port, string accessCode, bool accessCodeEnabled)
        {
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            byte[] preSharedKey = accessCodeEnabled
                ? SecurityPrimitives.DerivePreSharedKey(accessCode)
                : null;
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();

                lock (_stateLock)
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(RemoteServer));
                    if (_running)
                        throw new InvalidOperationException("服务端已经启动。");

                    _preSharedKey = preSharedKey;
                    _accessCodeEnabled = accessCodeEnabled;
                    _listener = listener;
                    _running = true;
                }

                // 闭包必须捕获稳定的局部副本；下面会将 listener 置空以转移所有权。
                var listenerForThread = listener;
                var acceptThread = new Thread(() => AcceptLoop(listenerForThread))
                {
                    IsBackground = true,
                    Name = "ServerSecureAccept"
                };
                lock (_stateLock)
                    _acceptThread = acceptThread;

                acceptThread.Start();
                preSharedKey = null; // 所有权已转交给实例
                listener = null;
            }
            finally
            {
                listener?.Stop();
                SecurityPrimitives.Clear(preSharedKey);
            }
        }

        private void AcceptLoop(TcpListener listener)
        {
            while (IsRunning())
            {
                TcpClient pendingClient = null;
                NetworkStream pendingStream = null;
                SecureSession session = null;
                byte[] handshakeKey = null;
                var promoted = false;

                try
                {
                    pendingClient = listener.AcceptTcpClient();
                    if (!RegisterPendingClient(pendingClient, out handshakeKey))
                        break;

                    pendingClient.ReceiveTimeout = 10000;
                    pendingClient.SendTimeout = 5000;
                    pendingClient.NoDelay = true;
                    pendingStream = pendingClient.GetStream();

                    if (IsAccessCodeEnabled())
                    {
                        session = SecureHandshake.AuthenticateServer(
                            pendingStream,
                            handshakeKey);
                    }

                    // 认证只证明对方知道访问码，是否放行仍由本机决定。
                    SessionPermissions permissions;
                    if (!AwaitLocalApproval(pendingClient, pendingStream, session, out permissions))
                        continue;

                    var connection = new AuthenticatedConnection(
                        pendingClient,
                        pendingStream,
                        session);
                    if (!PromotePendingClient(pendingClient, connection))
                    {
                        connection.Dispose();
                        session = null;
                        pendingStream = null;
                        pendingClient = null;
                        break;
                    }

                    promoted = true;
                    session = null;
                    pendingStream = null;
                    pendingClient = null;

                    // 必须在接收线程启动之前触发：业务帧不能早于会话状态就绪到达。
                    RaiseSessionStarted(permissions);

                    var receiveThread = new Thread(() => ReceiveLoop(connection))
                    {
                        IsBackground = true,
                        Name = "ServerSecureReceive"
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

                    System.Diagnostics.Debug.WriteLine(
                        "[RemoteServer] Client connected");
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
                            $"[RemoteServer] Accept/authentication failed: {ex.Message}");
                    }
                }
                finally
                {
                    SecurityPrimitives.Clear(handshakeKey);
                    if (!promoted)
                    {
                        ClearPendingClient(pendingClient);
                        session?.Dispose();
                        pendingStream?.Close();
                        pendingClient?.Close();
                    }
                }
            }
        }

        /// <summary>
        /// 在本机确认之前挂起连接。获准时通过 <paramref name="permissions"/> 返回授予的能力。
        /// 返回 false 时连接所有权仍属于调用方，调用方负责关闭。
        /// </summary>
        private bool AwaitLocalApproval(
            TcpClient client,
            NetworkStream stream,
            SecureSession session,
            out SessionPermissions permissions)
        {
            permissions = SessionPermissions.None;

            ConnectionRequest request;
            if (!TryBeginRequest(client, out request))
            {
                SendSessionEnd(stream, session, "被控端已有远程会话，请稍后再试");
                return false;
            }

            try
            {
                RaiseConnectionRequested(request);
                var verdict = request.WaitForVerdict(_shutdownCancellation.Token);
                if (verdict == SessionVerdict.Deny)
                {
                    SendSessionEnd(stream, session, "被控端拒绝了本次连接");
                    return false;
                }

                permissions = ToPermissions(verdict);
                return SendSessionInfo(stream, session, permissions);
            }
            finally
            {
                EndRequest(request);
            }
        }

        private static SessionPermissions ToPermissions(SessionVerdict verdict)
        {
            if (verdict != SessionVerdict.Approve)
                return SessionPermissions.None;

            return SessionPermissions.ControlInput |
                   SessionPermissions.SyncClipboard |
                   SessionPermissions.ReceiveFiles;
        }

        /// <summary>登记待确认申请。已有会话或已有待确认申请时返回 false。</summary>
        private bool TryBeginRequest(TcpClient client, out ConnectionRequest request)
        {
            request = null;
            lock (_stateLock)
            {
                if (!_running || _connection != null || _pendingRequest != null)
                    return false;

                request = new ConnectionRequest(
                    DescribeRemote(client),
                    DefaultVerdictTimeoutMilliseconds);
                _pendingRequest = request;
                return true;
            }
        }

        private void EndRequest(ConnectionRequest request)
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_pendingRequest, request))
                    _pendingRequest = null;
            }
        }

        private void RaiseConnectionRequested(ConnectionRequest request)
        {
            var handler = ConnectionRequested;
            if (handler == null)
            {
                // 没有界面接管时不能默默放行：保持未裁决，等待超时后按拒绝处理。
                System.Diagnostics.Debug.WriteLine(
                    "[RemoteServer] No ConnectionRequested handler; connection will time out.");
                return;
            }

            try
            {
                handler(request);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] ConnectionRequested handler failed: {ex.Message}");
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
                // 会话状态准备失败不能放行：否则会出现「已连接但输入无人记账」的会话。
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] SessionStarted handler failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 下发会话能力。必须经 SecureSession 封装：认证后控制端只接受 SecureData 外层，
        /// 明文帧会被当作协议攻击直接断开。
        /// </summary>
        private static bool SendSessionInfo(
            NetworkStream stream,
            SecureSession session,
            SessionPermissions permissions)
        {
            try
            {
                var frame = ProtocolFrame.CreateSessionInfo(permissions);
                var data = session == null
                    ? frame.Serialize()
                    : session.Protect(frame).Serialize();
                stream.Write(data, 0, data.Length);
                stream.Flush();
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] Send SessionInfo failed: {ex.Message}");
                return false;
            }
        }

        private static void SendSessionEnd(
            NetworkStream stream,
            SecureSession session,
            string reason)
        {
            try
            {
                var frame = new ProtocolFrame(
                    FrameType.SessionEnd,
                    System.Text.Encoding.UTF8.GetBytes(reason ?? string.Empty));
                var data = session == null
                    ? frame.Serialize()
                    : session.Protect(frame).Serialize();
                stream.Write(data, 0, data.Length);
                stream.Flush();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] Send SessionEnd failed: {ex.Message}");
            }
        }

        private static string DescribeRemote(TcpClient client)
        {
            try
            {
                return client.Client?.RemoteEndPoint?.ToString() ?? "未知地址";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteServer] DescribeRemote failed: {ex.Message}");
                return "未知地址";
            }
        }

        private void ReceiveLoop(AuthenticatedConnection connection)
        {
            try
            {
                while (IsCurrentConnection(connection))
                {
                    var incomingFrame = ProtocolFrame.ReadFrom(connection.Stream);
                    ProtocolFrame businessFrame;
                    if (connection.Session != null)
                    {
                        if (incomingFrame.Type != FrameType.SecureData)
                            throw new InvalidOperationException("认证后收到非加密协议帧。");

                        businessFrame = connection.Session.Unprotect(incomingFrame);
                    }
                    else
                    {
                        businessFrame = incomingFrame;
                    }

                    FrameReceived?.Invoke(businessFrame);
                }
            }
            catch (Exception ex)
            {
                if (IsRunning())
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Secure receive failed: {ex.Message}");
                }
            }
            finally
            {
                RemoveConnection(connection);
            }
        }

        /// <summary>发送一帧数据（线程安全，始终经 SecureData 外层传输）。</summary>
        public void Send(ProtocolFrame frame)
        {
            lock (_sendLock)
            {
                AuthenticatedConnection connection;
                lock (_stateLock)
                {
                    if (!_running || _connection == null)
                        return;
                    connection = _connection;
                }

                try
                {
                    var data = connection.Session == null
                        ? frame.Serialize()
                        : connection.Session.Protect(frame).Serialize();
                    connection.Stream.Write(data, 0, data.Length);
                    connection.Stream.Flush();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteServer] Secure send failed: {ex.Message}");
                    RemoveConnection(connection);
                }
            }
        }

        public void Dispose()
        {
            TcpListener listener;
            TcpClient pendingClient;
            ConnectionRequest pendingRequest;
            AuthenticatedConnection connection;
            byte[] preSharedKey;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _running = false;
                listener = _listener;
                pendingClient = _pendingClient;
                pendingRequest = _pendingRequest;
                connection = _connection;
                preSharedKey = _preSharedKey;
                _listener = null;
                _pendingClient = null;
                _pendingRequest = null;
                _connection = null;
                _acceptThread = null;
                _preSharedKey = null;
                _accessCodeEnabled = false;
            }

            // 先唤醒正在等确认的接收线程，再关监听，避免它一直卡在弹窗等待上。
            try
            {
                _shutdownCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已取消过，忽略。
            }
            pendingRequest?.WakeUp();

            listener?.Stop();
            pendingClient?.Close();
            connection?.Dispose();
            SecurityPrimitives.Clear(preSharedKey);
        }

        private bool IsRunning()
        {
            lock (_stateLock)
                return _running;
        }

        private bool IsAccessCodeEnabled()
        {
            lock (_stateLock)
                return _accessCodeEnabled;
        }

        private bool RegisterPendingClient(
            TcpClient client,
            out byte[] handshakeKey)
        {
            lock (_stateLock)
            {
                if (!_running || (_accessCodeEnabled && _preSharedKey == null))
                {
                    handshakeKey = null;
                    client.Close();
                    return false;
                }

                _pendingClient = client;
                handshakeKey = _accessCodeEnabled
                    ? (byte[])_preSharedKey.Clone()
                    : null;
                return true;
            }
        }

        private bool PromotePendingClient(
            TcpClient pendingClient,
            AuthenticatedConnection connection)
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

        private bool IsCurrentConnection(AuthenticatedConnection connection)
        {
            lock (_stateLock)
            {
                return _running && ReferenceEquals(_connection, connection);
            }
        }

        private void RemoveConnection(AuthenticatedConnection connection)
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
