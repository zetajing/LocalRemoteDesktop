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
                    var tiles = _capture.CaptureChangedTiles(buffer, out int width, out int height,
                        out bool skippedPointerUpdate);
                    captureWatch.Stop();

                    if (tiles.Count == 0)
                    {
                        // 独立光标事件已正常消费，直接让 DXGI 等下一帧。保留异常路径的限速。
                        if (!skippedPointerUpdate && captureWatch.ElapsedMilliseconds < IdleDelayMilliseconds)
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

                switch (frame.Type)
                {
                    case FrameType.MouseMove:
                        if (frame.Payload.Length >= 8 && HasPermission(SessionPermissions.ControlInput))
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
                        CheckFileTimeout();
                        break;

                    // ---- 剪贴板同步 ----
                    case FrameType.ClipboardText:
                        if (HasPermission(SessionPermissions.SyncClipboard))
                            _clipboard?.Receive(frame.Payload);
                        break;

                    // ---- 文件传输 ----
                    case FrameType.FileRequest:
                    case FrameType.FileData:
                    case FrameType.FileEnd:
                        QueueFileFrame(frame, id);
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
            CancelIncomingFile();
        }

        #region 文件接收

        // 16 MiB/s 的发送限速下约能缓冲半秒。另限帧数，避免大量小块耗尽内存。
        private const int MaxPendingFileBytes = 8 * 1024 * 1024;
        private const int MaxPendingFileFrames = 256;
        // 心跳每 2 秒检查一次，预留时间在控制端 15 秒受理、30 秒完成超时之前回报。
        private const int FileOpenTimeoutSeconds = 10;
        private const int FileProgressTimeoutSeconds = 20;
        private readonly object _fileReceiveLock = new object();
        private Thread _fileWriter;
        private bool _fileWriterBusy;
        private bool _stopFileWriter;
        private IncomingFile _incomingFile;

        private sealed class IncomingFile
        {
            public long Session;
            public int Id;
            public ProtocolFrame Request;
            public readonly Queue<ProtocolFrame> Pending = new Queue<ProtocolFrame>();
            public int PendingBytes;
            public bool EndQueued;
            public readonly long RequestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            public long LastReceived;
            public long LastWritten;
            public long DiskStarted;
            public bool Accepted;
            public bool Committing;
            public string AbortReason;
        }

        private void QueueFileFrame(ProtocolFrame frame, int id)
        {
            long session = _server.CurrentSessionId;
            if (session == 0)
                return;

            if (frame.Type == FrameType.FileRequest)
            {
                bool allowed = HasPermission(SessionPermissions.ReceiveFiles);
                lock (_fileReceiveLock)
                {
                    if (!_running)
                        return;
                    if (allowed && _incomingFile == null && !_fileWriterBusy)
                    {
                        _stopFileWriter = false;
                        _incomingFile = new IncomingFile { Session = session, Id = id, Request = frame };
                        if (_fileWriter == null)
                        {
                            var writer = new Thread(FileWriterLoop) { IsBackground = true, Name = "FileReceiver" };
                            writer.Start();
                            _fileWriter = writer;
                        }
                        Monitor.Pulse(_fileReceiveLock);
                        return;
                    }
                }
                RejectFileRequest(session, id, allowed ? "文件接收忙，请稍后重试" : "被控端未授权接收文件");
                return;
            }

            IncomingFile file;
            lock (_fileReceiveLock)
            {
                file = _incomingFile;
                if (file == null || file.Session != session || file.Id != id || file.EndQueued ||
                    file.AbortReason != null || !file.Accepted)
                    return;

                if (file.Pending.Count >= MaxPendingFileFrames ||
                    frame.Payload.Length > MaxPendingFileBytes - file.PendingBytes)
                {
                    AbortFileLocked(file, "磁盘写入积压，已中止当前文件");
                }
                else
                {
                    file.Pending.Enqueue(frame);
                    file.LastReceived = System.Diagnostics.Stopwatch.GetTimestamp();
                    file.PendingBytes += frame.Payload.Length;
                    file.EndQueued = frame.Type == FrameType.FileEnd;
                    Monitor.Pulse(_fileReceiveLock);
                    return;
                }
            }
            SendTransferResult(file, false, file.AbortReason);
        }

        private void CheckFileTimeout()
        {
            IncomingFile file;
            lock (_fileReceiveLock)
            {
                file = _incomingFile;
                // 文件移动已开始时结果可能不确定，不能把已保存的文件回报为失败。
                if (file == null || file.AbortReason != null || file.Committing)
                    return;
                string reason = GetFileTimeoutReason(file, System.Diagnostics.Stopwatch.GetTimestamp());
                if (reason == null)
                    return;
                AbortFileLocked(file, reason);
            }

            if (file.Accepted)
                SendTransferResult(file, false, file.AbortReason);
            else
                RejectFileRequest(file.Session, file.Id, file.AbortReason);
        }

        private static string GetFileTimeoutReason(IncomingFile file, long now)
        {
            long frequency = System.Diagnostics.Stopwatch.Frequency;
            if (!file.Accepted)
                return now - file.RequestedAt >= FileOpenTimeoutSeconds * frequency ? "创建接收文件超时" : null;

            // 数据仍在入队不能掩盖磁盘停顿。写完积压后，重新给发送端留出等待时间。
            long limit = FileProgressTimeoutSeconds * frequency;
            if (file.DiskStarted != 0)
                return now - file.DiskStarted >= limit ? "磁盘写入或刷盘超时" : null;
            long lastActivity = Math.Max(file.LastReceived, file.LastWritten);
            if (now - lastActivity < limit)
                return null;
            return file.Pending.Count != 0 ? "接收队列处理超时" : "等待文件数据超时，请检查发送端或网络";
        }

        // 只撤销任务并清空缓存。磁盘调用返回前保留写入线程的占用状态，回执由接收线程发送一次。
        private void AbortFileLocked(IncomingFile file, string reason)
        {
            file.AbortReason = reason;
            file.Pending.Clear();
            file.PendingBytes = 0;
            Monitor.Pulse(_fileReceiveLock);
        }

        private void CancelIncomingFile()
        {
            lock (_fileReceiveLock)
            {
                // 仅撤销本次任务。正在执行的磁盘调用由原线程返回后清理，不能阻塞断线回调。
                _incomingFile?.Pending.Clear();
                _incomingFile = null;
                _stopFileWriter = true;
                Monitor.Pulse(_fileReceiveLock);
            }
        }

        private void FileWriterLoop()
        {
            while (_running)
            {
                IncomingFile file;
                lock (_fileReceiveLock)
                {
                    while (_running && !_stopFileWriter && _incomingFile == null)
                        Monitor.Wait(_fileReceiveLock);
                    if (!_running)
                        return;
                    if (_stopFileWriter)
                    {
                        // 断线后不保留空闲线程。若新会话已有请求，沿用同一个写入线程。
                        _fileWriter = null;
                        return;
                    }
                    file = _incomingFile;
                    if (file.AbortReason != null)
                    {
                        _incomingFile = null;
                        continue;
                    }
                    _fileWriterBusy = true;
                }

                bool accepted = false;
                bool succeeded = false;
                string message;
                try
                {
                    message = ReceiveFile(file, ref accepted);
                    succeeded = true;
                }
                catch (InvalidDataException ex)
                {
                    message = ex.Message;
                }
                catch (Exception ex)
                {
                    FrameDiagnostics.RecordEvent("接收文件失败：" + ex.Message);
                    message = accepted ? "保存接收文件失败" : "无法创建接收文件";
                }

                lock (_fileReceiveLock)
                {
                    _fileWriterBusy = false;
                    if (_incomingFile != file || !_running)
                        continue;
                    _incomingFile = null;
                    if (file.AbortReason != null)
                        continue;
                }
                if (accepted)
                    SendTransferResult(file, succeeded, message);
                else
                    RejectFileRequest(file.Session, file.Id, message);
            }
        }

        private string ReceiveFile(IncomingFile file, ref bool accepted)
        {
            var payload = file.Request.Payload;
            if (payload.Length < 10)
                throw new InvalidDataException("文件请求格式无效");
            long expectedSize = BitConverter.ToInt64(payload, 0);
            if (expectedSize < 0 || payload[8] > 1)
                throw new InvalidDataException("文件大小或类型无效");

            string rawPath;
            try
            {
                rawPath = new System.Text.UTF8Encoding(false, true).GetString(payload, 9, payload.Length - 9);
            }
            catch (System.Text.DecoderFallbackException ex)
            {
                throw new InvalidDataException("文件路径编码无效", ex);
            }

            if (!TryResolveDesktopPath(rawPath, out _, out string destination, out string error))
                throw new InvalidDataException(error);

            string directory = Path.GetDirectoryName(destination);
            Directory.CreateDirectory(directory);
            string tempPath = Path.Combine(directory, ".lrd-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 256 * 1024, FileOptions.SequentialScan))
                {
                    created = true;
                    var reply = ProtocolFrame.ForFile(FrameType.FileAccept, file.Id, Array.Empty<byte>());
                    lock (_fileReceiveLock)
                    {
                        if (!_running || _incomingFile != file || file.AbortReason != null)
                            throw new InvalidDataException("文件接收已取消");
                        file.Accepted = true;
                        file.LastReceived = System.Diagnostics.Stopwatch.GetTimestamp();
                        file.LastWritten = file.LastReceived;
                    }
                    accepted = _server.SendForSession(file.Session, reply);
                    if (!accepted)
                        throw new InvalidDataException("文件接收确认发送失败");
                    WriteFileBlocks(file, stream, expectedSize);
                    stream.Flush(true);
                }

                // 刷盘期间可能已断线或换了会话。只允许仍然有效的任务提交文件。
                lock (_fileReceiveLock)
                {
                    if (!_running || _incomingFile != file || file.AbortReason != null)
                        throw new InvalidDataException("文件接收已取消");
                    file.Committing = true;
                }
                string finalPath = MoveTempFileAtomically(tempPath, destination);
                created = false;
                return "发送完成，已保存到桌面: " + Path.GetFileName(finalPath);
            }
            finally
            {
                if (created)
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception ex)
                    {
                        FrameDiagnostics.RecordEvent("清理临时文件失败：" + ex.Message);
                    }
                }
            }
        }

        private void WriteFileBlocks(IncomingFile file, Stream stream, long expectedSize)
        {
            int nextSequence = 0;
            long written = 0;
            while (true)
            {
                ProtocolFrame frame;
                lock (_fileReceiveLock)
                {
                    while (_running && _incomingFile == file && file.AbortReason == null && file.Pending.Count == 0)
                        Monitor.Wait(_fileReceiveLock);
                    if (!_running || _incomingFile != file)
                        throw new InvalidDataException("文件接收已取消");
                    if (file.AbortReason != null)
                        throw new InvalidDataException(file.AbortReason);
                    frame = file.Pending.Dequeue();
                    file.PendingBytes -= frame.Payload.Length;
                    // 结束帧也计时，覆盖 Flush(true) 和关闭文件的耗时。
                    file.DiskStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                }

                if (frame.Type == FrameType.FileEnd)
                {
                    if (written != expectedSize)
                        throw new InvalidDataException($"文件大小不一致，应为 {expectedSize} 字节，实际为 {written} 字节");
                    return;
                }

                if (frame.Payload.Length < 4)
                    throw new InvalidDataException("文件数据块格式无效");
                int sequence = BitConverter.ToInt32(frame.Payload, 0);
                if (sequence != nextSequence)
                    throw new InvalidDataException($"文件数据块序号错误，应为 {nextSequence}，实际为 {sequence}");

                int length = frame.Payload.Length - 4;
                if (written > expectedSize - length)
                    throw new InvalidDataException("接收数据超过声明的文件大小");
                stream.Write(frame.Payload, 4, length);
                lock (_fileReceiveLock)
                {
                    file.LastWritten = System.Diagnostics.Stopwatch.GetTimestamp();
                    file.DiskStarted = 0;
                }
                written += length;
                nextSequence++;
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

        private void RejectFileRequest(long session, int id, string message)
        {
            var payload = System.Text.Encoding.UTF8.GetBytes(message);
            _server.SendForSession(session, ProtocolFrame.ForFile(FrameType.FileReject, id, payload));
        }

        private void SendTransferResult(IncomingFile file, bool succeeded, string message)
        {
            var messageBytes = System.Text.Encoding.UTF8.GetBytes(message);
            var payload = new byte[1 + messageBytes.Length];
            payload[0] = succeeded ? (byte)1 : (byte)0;
            Buffer.BlockCopy(messageBytes, 0, payload, 1, messageBytes.Length);
            _server.SendForSession(file.Session, ProtocolFrame.ForFile(FrameType.FileTransferResult, file.Id, payload));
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
                CancelIncomingFile();
                if (_fileWriter != null && !_fileWriter.Join(1500))
                    FrameDiagnostics.RecordEvent("接收文件线程仍在退出，等待磁盘操作结束后清理临时文件");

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
