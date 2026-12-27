using System;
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
        private Thread _receiveThread;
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
                        ReceiveTimeout = 0, // 长连接，不设读超时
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
                        _receiveThread = receiveThread;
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

                    // 能力帧由本类消费：它决定了上层能不能注入输入。
                    if (frame.Type == FrameType.SessionInfo)
                    {
                        lock (_stateLock)
                            _permissions = ProtocolFrame.ParseSessionInfo(frame.Payload);
                    }

                    FrameReceived?.Invoke(frame);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[RemoteClient] Receive failed: {ex.Message}");
            }
            finally
            {
                DisconnectConnection(client, true);
            }
        }

        /// <summary>发送一帧数据（线程安全）。</summary>
        public void Send(ProtocolFrame frame)
        {
            TcpClient client;
            NetworkStream stream;

            lock (_sendLock)
            {
                lock (_stateLock)
                {
                    if (!_running || _client == null)
                        return;

                    client = _client;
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
                _receiveThread = null;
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
                    _receiveThread = null;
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
