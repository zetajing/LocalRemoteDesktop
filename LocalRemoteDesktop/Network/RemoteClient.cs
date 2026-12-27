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
        private int _disconnectSignaled;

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
                    client.Connect(host, port);
                    RemoteAddress = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                    stream = client.GetStream();

                    var receiveThread = new Thread(() => ReceiveLoop(client, stream))
                    {
                        IsBackground = true,
                        Name = "ClientReceive"
                    };

                    lock (_stateLock)
                    {
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(RemoteClient));

                        _client = client;
                        _stream = stream;
                        _commands.Clear();
                        _isSendingCommands = false;
                        _permissions = SessionPermissions.None;
                        _running = true;
                        Interlocked.Exchange(ref _disconnectSignaled, 0);
                        ownershipTransferred = true;
                    }

                    try
                    {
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

                    if (!ownershipTransferred)
                    {
                        stream?.Close();
                        client?.Close();
                    }
                    return false;
                }
            }
        }

        private void ReceiveLoop(TcpClient client, NetworkStream stream)
        {
            try
            {
                while (IsCurrentConnection(client))
                {
                    var frame = ProtocolFrame.ReadFrom(stream);

                    lock (_stateLock)
                    {
                        if (!_running || _client != client)
                            return;
                        if (frame.Type == FrameType.SessionInfo)
                            _permissions = ProtocolFrame.ParseSessionInfo(frame.Payload);
                    }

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
            TcpClient client;
            lock (_stateLock)
            {
                if (!_running)
                    return;

                client = _client;
                if (frame.Type == FrameType.MouseMove && _commands.Last?.Value.Type == FrameType.MouseMove)
                {
                    _commands.Last.Value = frame;
                    return;
                }

                if (_commands.Count < MaxQueuedCommands)
                {
                    _commands.AddLast(frame);
                    if (!_isSendingCommands)
                    {
                        _isSendingCommands = true;
                        ThreadPool.QueueUserWorkItem(_ => SendCommands(client));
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
                    if (!_running || _client != client)
                        return;
                    if (_commands.Count == 0)
                    {
                        _isSendingCommands = false;
                        return;
                    }
                    frame = _commands.First.Value;
                    _commands.RemoveFirst();
                }

                SendToClient(client, frame);
            }
        }

        /// <summary>同步发送一帧，供后台文件传输线程使用。</summary>
        public void Send(ProtocolFrame frame)
        {
            TcpClient client;
            lock (_stateLock)
                client = _client;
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
                    var data = frame.Serialize();
                    stream.Write(data, 0, data.Length);
                    stream.Flush();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[RemoteClient] Send failed: {ex.Message}");
                    DisconnectConnection(client, true);
                }
            }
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
                _running = false;
                _permissions = SessionPermissions.None;
                client = _client;
                stream = _stream;
                _client = null;
                _stream = null;
                _commands.Clear();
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
                    _running = false;
                    _permissions = SessionPermissions.None;
                    stream = _stream;
                    _client = null;
                    _stream = null;
                    _commands.Clear();
                }
            }

            stream?.Close();
            client?.Close();

            if (notify && wasCurrent &&
                Interlocked.Exchange(ref _disconnectSignaled, 1) == 0)
            {
                Disconnected?.Invoke();
            }
        }
    }
}
