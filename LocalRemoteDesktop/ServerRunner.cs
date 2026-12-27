using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Input;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Network;
using LocalRemoteDesktop.Utils;

namespace LocalRemoteDesktop
{
    /// <summary>
    /// 被控端后台运行器 — 监听连接、发送屏幕、接收输入
    ///
    /// 局域网明文直连：连接一建立就开会话、出画面，不做认证和本机确认。
    /// 运行器仍按会话记账按下的键鼠，断开时统一释放。
    /// </summary>
    public class ServerRunner : IDisposable
    {
        /// <summary>没有连接时的空转间隔，避免无谓占用 CPU。</summary>
        private const int IdleDelayMilliseconds = 50;

        private RemoteServer _server;
        private ScreenCapture _capture;
        private Thread _captureThread;
        private ClipboardWorker _clipboard;
        private readonly FrameBuffers _buffers = new FrameBuffers();
        private int _transferId;
        private volatile bool _running;
        private readonly object _disposeLock = new object();
        private bool _disposed;

        private readonly object _sessionLock = new object();
        private SessionPermissions _sessionPermissions = SessionPermissions.None;
        private InputSession _inputSession;

        public void Start(int port, int jpegQuality = 80, int monitorIndex = 0)
        {
            _server = new RemoteServer();
            _capture = new ScreenCapture(jpegQuality, monitorIndex);
            _running = true;

            _server.FrameReceived += OnFrameReceived;
            _server.SessionStarted += OnSessionStarted;
            _server.SessionEnded += OnSessionEnded;
            _server.Start(port);

            // 专用采集线程：编码完立刻采下一帧，没有 Timer 的调度开销。
            // 之前用 Timer.Change(0) 每帧要多花几十毫秒排队，帧率被压掉一半以上。
            _captureThread = new Thread(() =>
            {
                try
                {
                    CaptureLoop();
                }
                finally
                {
                    _capture.Dispose();
                }
            })
            {
                IsBackground = true,
                Name = "ScreenCaptureLoop"
            };
            _captureThread.Start();

            // 发送与采集解耦：网络慢时丢旧帧，不拖住编码线程。
            StartFrameSender();

            // 启动剪贴板同步
            _clipboard = new ClipboardWorker(
                () => _running && HasPermission(SessionPermissions.SyncClipboard) ? _server.CurrentSessionId : 0,
                (session, bytes) => _server.SendForSession(session, new ProtocolFrame(FrameType.ClipboardText, bytes)));
        }

        /// <summary>运行时切换捕获的显示器</summary>
        public void SwitchToMonitor(int monitorIndex)
        {
            _capture?.SetMonitor(monitorIndex);
        }

        /// <summary>运行时修改 JPEG 质量（10-100），下一帧生效。</summary>
        public void SetJpegQuality(int quality)
        {
            _capture?.SetJpegQuality(quality);
        }

        /// <summary>当前 JPEG 质量。</summary>
        public int JpegQuality => _capture?.JpegQuality ?? ScreenCapture.DefaultJpegQuality;

        /// <summary>当前连进来的控制端地址；没有连接时为 null。</summary>
        public string CurrentClientAddress => _server?.CurrentClientAddress;

        /// <summary>
        /// 新会话已建立：建立本会话的输入记账表，并要求下一次捕获立即产出完整首帧。
        /// 在 RemoteServer 启动接收线程之前同步调用。
        /// </summary>
        private void OnSessionStarted(SessionPermissions permissions)
        {
            BeginSession(permissions);
        }

        /// <summary>
        /// 采集循环。编码完立刻进入下一轮，静止桌面由 Acquire 阻塞等待，
        /// 满屏动画由 vsync 限速。没有连接时降频空转。
        /// </summary>
        private void CaptureLoop()
        {
            long lastCapture = 0;
            while (_running)
            {
                MemoryStream buffer = null;
                try
                {
                    long sessionId = _server.CurrentSessionId;
                    if (sessionId == 0)
                    {
                        if (lastCapture != 0 && ReleaseIfIdle(lastCapture))
                            lastCapture = 0;
                        Thread.Sleep(IdleDelayMilliseconds);
                        continue;
                    }

                    lastCapture = System.Diagnostics.Stopwatch.GetTimestamp();
                    var captureWatch = System.Diagnostics.Stopwatch.StartNew();
                    buffer = _buffers.Rent();
                    var tiles = _capture.CaptureChangedTiles(buffer, out int width, out int height);
                    captureWatch.Stop();

                    if (tiles.Count == 0)
                    {
                        // DXGI 超时通常已等待 100ms；截图立即失败时限速，避免空转。
                        if (captureWatch.ElapsedMilliseconds < IdleDelayMilliseconds)
                            Thread.Sleep(IdleDelayMilliseconds);
                        continue;
                    }

                    if (_server.CurrentSessionId != sessionId)
                    {
                        // 旧采集任务可能消耗了新连接的首次整屏请求。
                        _capture.RequestFullFrame();
                        continue;
                    }

                    var sendWatch = System.Diagnostics.Stopwatch.StartNew();
                    var first = tiles[0];
                    bool isFullFrame = first.X == 0 && first.Y == 0 && first.Width == width && first.Height == height;
                    if (EnqueueFrame(new PendingFrame(sessionId, width, height, tiles, buffer), isFullFrame))
                        buffer = null; // 交给发送线程，写完或被完整帧替换后归还。
                    sendWatch.Stop();

                    FrameDiagnostics.Record(
                        captureWatch.ElapsedMilliseconds, sendWatch.ElapsedMilliseconds, tiles);
                }
                catch (Exception ex)
                {
                    _capture.RequestFullFrame();
                    System.Diagnostics.Debug.WriteLine(
                        $"[Server] Capture loop error: {ex.Message}");
                    Thread.Sleep(IdleDelayMilliseconds);
                }
                finally
                {
                    _buffers.Return(buffer);
                }
            }
        }

        // 只在采集线程上调用，短暂重连复用纹理。释放前再次核对会话。
        private bool ReleaseIfIdle(long lastCapture)
        {
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - lastCapture;
            if (elapsed < 30L * System.Diagnostics.Stopwatch.Frequency || _server.CurrentSessionId != 0)
                return false;
            _capture.ReleaseIdleResources();
            _buffers.Clear();
            FrameDiagnostics.RecordEvent("空闲 30 秒，已释放采集设备、纹理和待用 JPEG 缓冲区");
            return true;
        }

        #region 画面发送队列

        /// <summary>等待发送的一帧画面。</summary>
        private sealed class PendingFrame
        {
            internal long SessionId { get; }
            internal int Width { get; }
            internal int Height { get; }

            internal MemoryStream Buffer { get; }

            internal PendingFrame(long sessionId, int width, int height,
                IList<ScreenCapture.TileInfo> tiles, MemoryStream buffer)
            {
                Buffer = buffer;
                SessionId = sessionId;
                Width = width;
                Height = height;
                Tiles = tiles;
            }

            internal IList<ScreenCapture.TileInfo> Tiles { get; }
        }

        private readonly object _frameQueueLock = new object();
        private PendingFrame _pendingFrame;
        private Thread _frameSenderThread;
        private volatile bool _frameSenderRunning;

        /// <summary>
        /// 全帧可以覆盖旧帧。局部更新依赖前一帧，等待发送线程取走后再入队。
        /// </summary>
        private bool EnqueueFrame(PendingFrame frame, bool isFullFrame)
        {
            lock (_frameQueueLock)
            {
                while (!isFullFrame && _pendingFrame != null && _running)
                    Monitor.Wait(_frameQueueLock, 100);
                if (!_running || _server.CurrentSessionId != frame.SessionId)
                    return false;
                if (_pendingFrame != null)
                {
                    _buffers.Return(_pendingFrame.Buffer);
                    FrameDiagnostics.RecordReplacement();
                }
                _pendingFrame = frame;
                Monitor.PulseAll(_frameQueueLock);
                return true;
            }
        }

        private void StartFrameSender()
        {
            _frameSenderRunning = true;
            _frameSenderThread = new Thread(FrameSenderLoop)
            {
                IsBackground = true,
                Name = "FrameSender"
            };
            _frameSenderThread.Start();
        }

        private void FrameSenderLoop()
        {
            long sentSessionId = 0;
            int sentWidth = 0, sentHeight = 0;
            while (_frameSenderRunning)
            {
                PendingFrame frame;
                lock (_frameQueueLock)
                {
                    while (_pendingFrame == null && _frameSenderRunning)
                        Monitor.Wait(_frameQueueLock);
                    if (!_frameSenderRunning)
                        return;
                    frame = _pendingFrame;
                    _pendingFrame = null;
                    Monitor.PulseAll(_frameQueueLock);
                }

                try
                {
                    // 分辨率和对应底图由同一线程依次发送，旧图不能越过新分辨率。
                    long sessionId = frame.SessionId;
                    if (sentSessionId != sessionId || sentWidth != frame.Width || sentHeight != frame.Height)
                    {
                        var info = new byte[4];
                        Buffer.BlockCopy(BitConverter.GetBytes(frame.Width), 0, info, 0, 2);
                        Buffer.BlockCopy(BitConverter.GetBytes(frame.Height), 0, info, 2, 2);
                        if (!_server.SendForSession(sessionId, new ProtocolFrame(FrameType.ScreenInfo, info)))
                            continue;

                        sentSessionId = sessionId;
                        sentWidth = frame.Width;
                        sentHeight = frame.Height;
                    }

                    foreach (var tile in frame.Tiles)
                    {
                        var image = ProtocolFrame.FromTileBuffer(tile);
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        if (!_server.SendForSession(sessionId, image))
                            break;
                        FrameDiagnostics.RecordNetwork(watch.ElapsedMilliseconds, tile.JpegLength);
                    }

                    _server.SendForSession(sessionId, new ProtocolFrame(FrameType.TileEnd, Array.Empty<byte>()));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Server] Frame send failed: {ex.Message}");
                    _capture.RequestFullFrame();
                }
                finally
                {
                    _buffers.Return(frame.Buffer);
                }
            }
        }

        private void StopFrameSender()
        {
            lock (_frameQueueLock)
            {
                _frameSenderRunning = false;
                _buffers.Return(_pendingFrame?.Buffer);
                _pendingFrame = null;
                Monitor.PulseAll(_frameQueueLock);
            }

            var thread = _frameSenderThread;
            _frameSenderThread = null;
            if (thread != null && thread.IsAlive && !thread.Join(1500))
                FrameDiagnostics.RecordEvent("发送线程仍在退出，当前缓冲区由该线程释放");
        }

        #endregion

        private void OnFrameReceived(ProtocolFrame frame)
        {
            if (!_running)
                return;
            try
            {
                frame = frame.OpenFileMessage(out int id);
                if (frame.Type == FrameType.FileRequest)
                {
                    if (_receivingFileStream != null && id != _transferId)
                    {
                        var busy = System.Text.Encoding.UTF8.GetBytes("已有文件传输中");
                        _server.Send(ProtocolFrame.ForFile(FrameType.FileReject, id, busy));
                        return;
                    }
                    _transferId = id;
                }
                else if ((frame.Type == FrameType.FileData || frame.Type == FrameType.FileEnd) && id != _transferId)
                {
                    return;
                }

                switch (frame.Type)
                {
                    case FrameType.MouseMove:
                        if (frame.Payload.Length >= 8)
                        {
                            var x = BitConverter.ToSingle(frame.Payload, 0);
                            var y = BitConverter.ToSingle(frame.Payload, 4);
                            // 必须用采集所用的显示器边界，否则非主屏会话光标会偏到主屏。
                            InputSimulator.MoveMouse(x, y, _capture.GetCaptureBounds());
                        }
                        break;

                    case FrameType.MouseLeftDown:
                        WithInputSession(session => session.MouseDown(InputSession.MouseButtonKind.Left));
                        break;

                    case FrameType.MouseLeftUp:
                        WithInputSession(session => session.MouseUp(InputSession.MouseButtonKind.Left));
                        break;

                    case FrameType.MouseRightDown:
                        WithInputSession(session => session.MouseDown(InputSession.MouseButtonKind.Right));
                        break;

                    case FrameType.MouseRightUp:
                        WithInputSession(session => session.MouseUp(InputSession.MouseButtonKind.Right));
                        break;

                    case FrameType.MouseWheel:
                        if (frame.Payload.Length >= 4 && HasPermission(SessionPermissions.ControlInput))
                        {
                            var delta = BitConverter.ToInt32(frame.Payload, 0);
                            InputSimulator.MouseWheel(delta);
                        }
                        break;

                    case FrameType.KeyDown:
                        if (frame.Payload.Length >= 4)
                        {
                            var vk = BitConverter.ToInt32(frame.Payload, 0);
                            WithInputSession(session => session.KeyDown(vk));
                        }
                        break;

                    case FrameType.KeyUp:
                        if (frame.Payload.Length >= 4)
                        {
                            var vk = BitConverter.ToInt32(frame.Payload, 0);
                            WithInputSession(session => session.KeyUp(vk));
                        }
                        break;

                    // 补图与心跳回显
                    case FrameType.RequestFullFrame:
                        _capture.RequestFullFrame();
                        break;

                    case FrameType.Heartbeat:
                        _server?.Send(new ProtocolFrame(FrameType.Heartbeat, frame.Payload));
                        break;

                    // ---- 剪贴板同步 ----
                    case FrameType.ClipboardText:
                        if (HasPermission(SessionPermissions.SyncClipboard))
                            _clipboard?.Receive(frame.Payload);
                        break;

                    // ---- 文件传输 ----
                    case FrameType.FileRequest:
                        if (!HasPermission(SessionPermissions.ReceiveFiles))
                        {
                            RejectFileRequest("被控端未授权接收文件");
                            break;
                        }
                        HandleFileRequest(frame);
                        break;

                    case FrameType.FileData:
                        HandleFileData(frame);
                        break;

                    case FrameType.FileEnd:
                        HandleFileEnd();
                        break;
                }
            }
            catch (Exception ex)
            {
                FrameDiagnostics.RecordEvent($"处理 {frame.Type} 失败：{ex.GetType().Name}");
                throw;
            }
        }

        #region 会话授权与输入释放

        private bool HasPermission(SessionPermissions permission)
        {
            lock (_sessionLock)
                return (_sessionPermissions & permission) == permission;
        }

        /// <summary>
        /// 会话结束：释放本会话按下的所有键和按钮，并清空会话状态。
        /// 幂等——没有会话时调用不做任何事。
        /// </summary>
        private void EndSessionState(string reason)
        {
            InputSession inputSession;
            lock (_sessionLock)
            {
                inputSession = _inputSession;
                _inputSession = null;
                _sessionPermissions = SessionPermissions.None;
            }

            if (inputSession == null)
                return;

            if (inputSession.ReleaseAll())
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Server] Released held input. Reason: {reason ?? "会话结束"}");
            }
        }

        /// <summary>
        /// 会话已就绪时执行输入操作。会话未就绪、没有控制权限或会话正在结束时直接丢弃，
        /// 避免把键鼠注入到已经被本机用户接管的桌面。
        /// </summary>
        private void WithInputSession(Action<InputSession> action)
        {
            InputSession session;
            lock (_sessionLock)
            {
                if (_inputSession == null ||
                    (_sessionPermissions & SessionPermissions.ControlInput) == 0)
                {
                    return;
                }

                session = _inputSession;
            }

            action(session);
        }

        /// <summary>
        /// 服务端放行了一个新会话后调用：开一张新的输入记账表，并要求下一次捕获出完整首帧。
        /// </summary>
        private void BeginSession(SessionPermissions permissions)
        {
            EndSessionState("新会话替换旧会话");

            lock (_sessionLock)
            {
                _sessionPermissions = permissions;
                _inputSession = new InputSession();
            }

            _capture.RequestFullFrame();
            System.Diagnostics.Debug.WriteLine(
                $"[Server] Session started with permissions {permissions}");
        }

        #endregion

        private void OnSessionEnded()
        {
            lock (_frameQueueLock)
            {
                _buffers.Return(_pendingFrame?.Buffer);
                _pendingFrame = null;
                Monitor.PulseAll(_frameQueueLock);
            }
            EndSessionState("连接已断开");
            AbortActiveFileTransfer(false, null);
        }

        #region 文件接收

        private readonly object _fileReceiveLock = new object();
        private string _receivingRelativePath;
        private string _receivingDestinationPath;
        private string _receivingTempPath;
        private FileStream _receivingFileStream;
        private long _receivingFileExpectedSize;
        private long _receivingFileBytesWritten;
        private int _receivingNextSequence;
        private bool _fileTerminalResultSent;

        private void HandleFileRequest(ProtocolFrame frame)
        {
            lock (_fileReceiveLock)
            {
                if (_receivingFileStream != null)
                {
                    RejectFileRequest("服务端正在接收另一个文件");
                    return;
                }

                _fileTerminalResultSent = false;
                if (frame.Payload.Length < 10)
                {
                    RejectFileRequest("文件请求格式无效");
                    return;
                }

                var expectedSize = BitConverter.ToInt64(frame.Payload, 0);
                if (expectedSize < 0 || frame.Payload[8] > 1)
                {
                    RejectFileRequest("文件大小或类型无效");
                    return;
                }

                string rawPath;
                try
                {
                    rawPath = new System.Text.UTF8Encoding(false, true).GetString(
                        frame.Payload, 9, frame.Payload.Length - 9);
                }
                catch (System.Text.DecoderFallbackException)
                {
                    RejectFileRequest("文件路径编码无效");
                    return;
                }

                string relativePath;
                string destinationPath;
                string error;
                if (!TryResolveDesktopPath(rawPath, out relativePath, out destinationPath, out error))
                {
                    RejectFileRequest(error);
                    return;
                }

                try
                {
                    var destinationDirectory = Path.GetDirectoryName(destinationPath);
                    Directory.CreateDirectory(destinationDirectory);

                    var tempPath = Path.Combine(destinationDirectory,
                        ".lrd-" + Guid.NewGuid().ToString("N") + ".tmp");
                    var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 256 * 1024, FileOptions.SequentialScan);

                    _receivingRelativePath = relativePath;
                    _receivingDestinationPath = destinationPath;
                    _receivingTempPath = tempPath;
                    _receivingFileStream = stream;
                    _receivingFileExpectedSize = expectedSize;
                    _receivingFileBytesWritten = 0;
                    _receivingNextSequence = 0;

                    _server?.Send(ProtocolFrame.ForFile(FrameType.FileAccept, _transferId, Array.Empty<byte>()));
                    System.Diagnostics.Debug.WriteLine(
                        $"[Server] Receiving file: {_receivingRelativePath}");
                }
                catch (Exception ex)
                {
                    CleanupReceivingFileUnsafe();
                    System.Diagnostics.Debug.WriteLine($"[Server] File reject: {ex.Message}");
                    RejectFileRequest("无法创建接收文件");
                }
            }
        }

        private void HandleFileData(ProtocolFrame frame)
        {
            lock (_fileReceiveLock)
            {
                if (_receivingFileStream == null)
                    return;
                if (frame.Payload.Length < 4)
                {
                    FailActiveFileTransfer("文件数据块格式无效");
                    return;
                }

                var sequence = BitConverter.ToInt32(frame.Payload, 0);
                if (sequence != _receivingNextSequence)
                {
                    FailActiveFileTransfer(
                        $"文件数据块序号错误，应为 {_receivingNextSequence}，实际为 {sequence}");
                    return;
                }

                var dataLength = frame.Payload.Length - 4;
                if (_receivingFileBytesWritten > _receivingFileExpectedSize - dataLength)
                {
                    FailActiveFileTransfer("接收数据超过声明的文件大小");
                    return;
                }

                try
                {
                    _receivingFileStream.Write(frame.Payload, 4, dataLength);
                    _receivingFileBytesWritten += dataLength;
                    _receivingNextSequence++;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Server] File write error: {ex.Message}");
                    FailActiveFileTransfer("写入接收文件失败");
                }
            }
        }

        private void HandleFileEnd()
        {
            lock (_fileReceiveLock)
            {
                if (_receivingFileStream == null)
                {
                    if (!_fileTerminalResultSent)
                    {
                        _fileTerminalResultSent = true;
                        SendTransferResult(false, "没有正在接收的文件");
                    }
                    return;
                }

                if (_receivingFileBytesWritten != _receivingFileExpectedSize)
                {
                    var message =
                        $"文件大小不一致，应为 {_receivingFileExpectedSize} 字节，实际为 {_receivingFileBytesWritten} 字节";
                    System.Diagnostics.Debug.WriteLine($"[Server] {message}");
                    FailActiveFileTransfer(message);
                    return;
                }

                try
                {
                    _receivingFileStream.Flush(true);
                    _receivingFileStream.Dispose();
                    _receivingFileStream = null;

                    var finalPath = MoveTempFileAtomically(
                        _receivingTempPath, _receivingDestinationPath);
                    var savedName = Path.GetFileName(finalPath);
                    var savedBytes = _receivingFileBytesWritten;

                    ClearReceivingStateUnsafe();
                    _fileTerminalResultSent = true;
                    SendTransferResult(true, $"发送完成，已保存到桌面: {savedName}");
                    System.Diagnostics.Debug.WriteLine(
                        $"[Server] File saved: {savedName} ({savedBytes} bytes)");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Server] File save error: {ex.Message}");
                    FailActiveFileTransfer("保存接收文件失败");
                }
            }
        }

        private static bool TryResolveDesktopPath(string rawPath, out string relativePath,
            out string destinationPath, out string error)
        {
            relativePath = null;
            destinationPath = null;
            error = null;

            try
            {
                if (string.IsNullOrWhiteSpace(rawPath) || Path.IsPathRooted(rawPath))
                {
                    error = "文件路径必须是安全的相对路径";
                    return false;
                }

                var parts = rawPath.Replace('/', '\\').Split(
                    new[] { '\\' }, StringSplitOptions.None);
                if (parts.Length == 0)
                {
                    error = "文件路径为空";
                    return false;
                }

                var invalidChars = Path.GetInvalidFileNameChars();
                foreach (var part in parts)
                {
                    if (string.IsNullOrWhiteSpace(part) || part == "." || part == ".." ||
                        part.IndexOfAny(invalidChars) >= 0 ||
                        part.EndsWith(" ", StringComparison.Ordinal) ||
                        part.EndsWith(".", StringComparison.Ordinal) ||
                        IsReservedWindowsName(part))
                    {
                        error = "文件路径包含不安全的目录或文件名";
                        return false;
                    }
                }

                var desktop = Path.GetFullPath(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
                var desktopPrefix = desktop.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                relativePath = string.Join(Path.DirectorySeparatorChar.ToString(), parts);
                destinationPath = Path.GetFullPath(Path.Combine(desktop, relativePath));

                if (!destinationPath.StartsWith(desktopPrefix,
                    StringComparison.OrdinalIgnoreCase))
                {
                    relativePath = null;
                    destinationPath = null;
                    error = "文件路径超出桌面目录";
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is ArgumentException ||
                                       ex is NotSupportedException ||
                                       ex is PathTooLongException)
            {
                relativePath = null;
                destinationPath = null;
                error = "文件路径无效或过长";
                return false;
            }
        }

        private static bool IsReservedWindowsName(string pathPart)
        {
            var name = Path.GetFileNameWithoutExtension(pathPart);
            if (string.IsNullOrEmpty(name))
                return false;

            switch (name.ToUpperInvariant())
            {
                case "CON":
                case "PRN":
                case "AUX":
                case "NUL":
                case "COM1":
                case "COM2":
                case "COM3":
                case "COM4":
                case "COM5":
                case "COM6":
                case "COM7":
                case "COM8":
                case "COM9":
                case "LPT1":
                case "LPT2":
                case "LPT3":
                case "LPT4":
                case "LPT5":
                case "LPT6":
                case "LPT7":
                case "LPT8":
                case "LPT9":
                    return true;
                default:
                    return false;
            }
        }

        private static string MoveTempFileAtomically(string tempPath, string desiredPath)
        {
            var directory = Path.GetDirectoryName(desiredPath);
            var name = Path.GetFileNameWithoutExtension(desiredPath);
            var extension = Path.GetExtension(desiredPath);

            for (var suffix = 0; suffix < 10000; suffix++)
            {
                var candidate = suffix == 0
                    ? desiredPath
                    : Path.Combine(directory, $"{name} ({suffix}){extension}");
                try
                {
                    File.Move(tempPath, candidate);
                    return candidate;
                }
                catch (IOException)
                {
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                        continue;
                    throw;
                }
            }

            throw new IOException("无法为接收文件分配不重复的名称");
        }

        private void RejectFileRequest(string message)
        {
            var payload = System.Text.Encoding.UTF8.GetBytes(message ?? "文件传输被拒绝");
            _server?.Send(ProtocolFrame.ForFile(FrameType.FileReject, _transferId, payload));
        }

        private void FailActiveFileTransfer(string message)
        {
            CleanupReceivingFileUnsafe();
            _fileTerminalResultSent = true;
            SendTransferResult(false, message);
        }

        private void AbortActiveFileTransfer(bool sendResult, string message)
        {
            lock (_fileReceiveLock)
            {
                if (_receivingFileStream == null && string.IsNullOrEmpty(_receivingTempPath))
                    return;

                CleanupReceivingFileUnsafe();
                if (sendResult)
                {
                    _fileTerminalResultSent = true;
                    SendTransferResult(false, message ?? "文件传输已中止");
                }
            }
        }

        private void CleanupReceivingFileUnsafe()
        {
            try
            {
                _receivingFileStream?.Dispose();
            }
            catch (Exception ex)
            {
                FrameDiagnostics.RecordEvent("关闭临时文件失败：" + ex.Message);
            }
            _receivingFileStream = null;

            if (!string.IsNullOrEmpty(_receivingTempPath))
            {
                try
                {
                    if (File.Exists(_receivingTempPath))
                        File.Delete(_receivingTempPath);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Server] Temporary file cleanup failed: {ex.Message}");
                }
            }

            ClearReceivingStateUnsafe();
        }

        private void ClearReceivingStateUnsafe()
        {
            _receivingRelativePath = null;
            _receivingDestinationPath = null;
            _receivingTempPath = null;
            _receivingFileStream = null;
            _receivingFileExpectedSize = 0;
            _receivingFileBytesWritten = 0;
            _receivingNextSequence = 0;
        }

        private void SendTransferResult(bool succeeded, string message)
        {
            var messageBytes = System.Text.Encoding.UTF8.GetBytes(message ?? string.Empty);
            var payload = new byte[1 + messageBytes.Length];
            payload[0] = succeeded ? (byte)1 : (byte)0;
            Buffer.BlockCopy(messageBytes, 0, payload, 1, messageBytes.Length);
            _server?.Send(ProtocolFrame.ForFile(FrameType.FileTransferResult, _transferId, payload));
        }

        #endregion

        public void Dispose()
        {
            lock (_disposeLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _running = false;

                // 先关闭套接字解除读写阻塞，待业务回调结束后释放键鼠和文件。
                _server?.Dispose();
                _clipboard?.Dispose();
                StopFrameSender();
                EndSessionState("被控端已停止");
                AbortActiveFileTransfer(false, null);

                var captureThread = _captureThread;
                _captureThread = null;
                if (captureThread != null && captureThread.IsAlive && !captureThread.Join(1500))
                    FrameDiagnostics.RecordEvent("采集线程仍在退出，等待其自行释放采集资源");
                else
                    _capture?.Dispose();
            }
        }
    }
}
