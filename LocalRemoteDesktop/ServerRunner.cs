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
        private Thread _cursorThread;
        private volatile bool _cursorThreadRunning;
        private ClipboardWorker _clipboard;
        private readonly FrameBuffers _buffers = new FrameBuffers();
        private int _highJpegQuality = ScreenCapture.DefaultHighJpegQuality;
        private int _staticRefreshMilliseconds = ScreenCapture.DefaultStaticRefreshMilliseconds;
        private const int MaxRepairTilesPerFrame = 4;
        private const int MaxRepairBytesPerFrame = 256 * 1024;
        private static readonly long RepairAttemptIntervalTicks =
            50L * System.Diagnostics.Stopwatch.Frequency / 1000;
        private long _nextRepairAttemptTicks;
        private long _repairPauseUntilTicks;
        private long _motionUntilTicks;
        private const int MotionWindowMilliseconds = 150;
        private volatile bool _running;
        private readonly object _disposeLock = new object();
        private bool _disposed;

        private readonly object _sessionLock = new object();
        private SessionPermissions _sessionPermissions = SessionPermissions.None;
        private InputSession _inputSession;
        private long _clickTicks;
        private float _clickX;
        private float _clickY;
        private const int CLICK_PRIORITY_MS = 250;

        public void Start(int port, int jpegQuality = 80, int monitorIndex = 0,
            int highJpegQuality = ScreenCapture.DefaultHighJpegQuality,
            int staticRefreshMilliseconds = ScreenCapture.DefaultStaticRefreshMilliseconds)
        {
            _highJpegQuality = Math.Max(10, Math.Min(100, highJpegQuality));
            _staticRefreshMilliseconds = Math.Max(0, Math.Min(5000, staticRefreshMilliseconds));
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
                Name = "ScreenCaptureLoop",
                Priority = ThreadPriority.BelowNormal
            };
            _captureThread.Start();

            // 发送与采集解耦：网络慢时丢旧帧，不拖住编码线程。
            StartFrameSender();
            StartCursorSender();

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
                    var captured = _capture.CaptureChangedFrame(buffer);
                    captureWatch.Stop();

                    // 与画面共用发送队列，确保旧分块不会越过暂停通知。恢复后的整屏可以直接替换通知。
                    if (captured.CaptureUnavailable && captured.UsesTileProtocol)
                    {
                        var notice = new PendingFrame(sessionId, 0, 0, captured.Tiles, buffer,
                            captured.QualityGeneration, true, true, false);
                        if (EnqueueFrame(notice, false))
                            buffer = null;
                        continue;
                    }
                    if (captured.Tiles.Count == 0)
                    {
                        bool scheduled_repair = TryScheduleRepairs(sessionId);
                        CheckQualityStateChange(sessionId);
                        // 光标或内容重复的桌面帧已正常消费，直接让 DXGI 等下一帧，避免点击反馈多等 50ms。
                        if (!scheduled_repair && !captured.SkippedPointerUpdate && !captured.HasDesktopUpdate &&
                            captureWatch.ElapsedMilliseconds < IdleDelayMilliseconds)
                            Thread.Sleep(IdleDelayMilliseconds);
                        continue;
                    }

                    if (_server.CurrentSessionId != sessionId ||
                        _capture.QualityGeneration != captured.QualityGeneration)
                    {
                        // 旧采集任务或旧画质模式的结果不能发出，重新取整屏。
                        _capture.RequestFullFrame();
                        continue;
                    }

                    bool live = captured.UsesTileProtocol && !captured.IsFullFrame && !captured.IsRepair;
                    bool moving = System.Diagnostics.Stopwatch.GetTimestamp() < Interlocked.Read(ref _motionUntilTicks);
                    if (live && !moving)
                        TryAppendRepairsToLiveFrame(captured, buffer, sessionId);

                    var sendWatch = System.Diagnostics.Stopwatch.StartNew();
                    var pending = new PendingFrame(sessionId, captured.Width, captured.Height,
                        captured.Tiles, buffer, captured.QualityGeneration,
                        captured.UsesTileProtocol, captured.IsFullFrame, false);
                    if (EnqueueFrame(pending, false))
                        buffer = null; // 交给发送线程，写完或被完整帧替换后归还。
                    sendWatch.Stop();

                    FrameDiagnostics.Record(
                        captureWatch.ElapsedMilliseconds, sendWatch.ElapsedMilliseconds, captured.Tiles);
                    // 拖动或滚轮期间先交付实时画面，再处理到期补图，避免网络发送等待 PNG 压缩。
                    if (live && moving && buffer == null)
                        TryScheduleRepairs(sessionId);
                    CheckQualityStateChange(sessionId);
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

        /// <summary>
        /// 按 50ms 节拍尝试安排少量静止修复；已有补图排队、网络写入慢或刚切换画质时跳过，
        /// 避免后台补图抢占输入/实时画面的发送通道。
        /// </summary>
        private bool TryScheduleRepairs(long session_id)
        {
            lock (_frameQueueLock)
            {
                // 实时帧可能刚入队。允许并行准备补图，完成后队列仍忙则按版本重新排队。
                if (_pendingFrame?.IsRepair == true || _pendingQualityState != null)
                    return false;
            }
            if (!CanAttemptRepair(System.Diagnostics.Stopwatch.GetTimestamp()))
                return false;

            MemoryStream buffer = null;
            try
            {
                buffer = _buffers.Rent();
                var repairs = _capture.CaptureDueRepairs(buffer, MaxRepairTilesPerFrame,
                    MaxRepairBytesPerFrame);
                if (repairs.Tiles.Count == 0)
                    return false;
                if (_server.CurrentSessionId != session_id ||
                    _capture.QualityGeneration != repairs.QualityGeneration)
                {
                    _capture.RequeueRepairs(repairs.Tiles);
                    return false;
                }

                var pending = new PendingFrame(session_id, repairs.Width, repairs.Height,
                    repairs.Tiles, buffer, repairs.QualityGeneration, true, false, true);
                if (EnqueueFrame(pending, true))
                {
                    buffer = null;
                    FrameDiagnostics.RecordRepair(repairs.Tiles, true);
                    return true;
                }
                _capture.RequeueRepairs(repairs.Tiles);
                return false;
            }
            finally
            {
                _buffers.Return(buffer);
            }
        }

        // 只在采集线程调用。真正开始一次修复尝试才消耗 50ms 节拍；队列忙时不消耗，避免饿死。
        private bool CanAttemptRepair(long now)
        {
            if (now < Interlocked.Read(ref _repairPauseUntilTicks) || now < _nextRepairAttemptTicks)
                return false;
            _nextRepairAttemptTicks = now + RepairAttemptIntervalTicks;
            return true;
        }

        // 连续动画时让到期修复分块随当前实时帧一起发送，避免后台修复长期得不到发送机会。
        private void TryAppendRepairsToLiveFrame(ScreenCapture.CaptureFrame captured, MemoryStream buffer,
            long session_id)
        {
            if (!CanAttemptRepair(System.Diagnostics.Stopwatch.GetTimestamp()))
                return;
            var repairs = _capture.AppendDueRepairs(buffer, MaxRepairTilesPerFrame,
                MaxRepairBytesPerFrame);
            if (repairs.Tiles.Count == 0)
                return;
            if (_server.CurrentSessionId != session_id ||
                _capture.QualityGeneration != repairs.QualityGeneration)
            {
                _capture.RequeueRepairs(repairs.Tiles);
                return;
            }
            foreach (var tile in repairs.Tiles)
                captured.Tiles.Add(tile);
            FrameDiagnostics.RecordRepair(repairs.Tiles, false);
        }

        private void CheckQualityStateChange(long session_id)
        {
            if (!_capture.ConsumeQualityChanged())
                return;
            QueueCurrentQualityState(session_id);
        }

        // 运行期 WIC 4:4:4 失败回退 4:2:0：补发提示性 QualityState，不要求重发完整底图。
        private void QueueCurrentQualityState(long session_id)
        {
            if (_server.CurrentSessionId != session_id)
                return;
            var state = _capture.GetEffectiveQuality();
            int generation = _capture.QualityGeneration;
            lock (_frameQueueLock)
            {
                if (!_running || _server.CurrentSessionId != session_id)
                    return;
                // 若已有尚未发送的模式切换状态，保留其“需要完整底图”语义，避免被提示性更新覆盖。
                byte update_flags = QualityStateInfo.UpdateNoFullRefresh;
                if (_pendingQualityState != null && _pendingQualityState.Frame.Payload.Length > 11)
                    update_flags = _pendingQualityState.Frame.Payload[11];
                state.UpdateFlags = update_flags;
                _pendingQualityState = new PendingQualityState
                {
                    SessionId = session_id,
                    Generation = generation,
                    Frame = ProtocolFrame.CreateQualityState(state),
                };
                Monitor.PulseAll(_frameQueueLock);
            }
            FrameDiagnostics.RecordEvent("运行期编码器回退，更新画质状态：" + state.Description);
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
            internal int QualityGeneration { get; }
            internal bool UseTileProtocol { get; }
            internal bool IsFullFrame { get; }
            internal bool IsRepair { get; }
            internal bool HasClickTile { get; set; }

            internal MemoryStream Buffer { get; }

            internal PendingFrame(long sessionId, int width, int height,
                IList<ScreenCapture.TileInfo> tiles, MemoryStream buffer, int qualityGeneration,
                bool useTileProtocol, bool isFullFrame, bool isRepair)
            {
                Buffer = buffer;
                SessionId = sessionId;
                Width = width;
                Height = height;
                QualityGeneration = qualityGeneration;
                UseTileProtocol = useTileProtocol;
                IsFullFrame = isFullFrame;
                IsRepair = isRepair;
                Tiles = tiles;
            }

            internal IList<ScreenCapture.TileInfo> Tiles { get; }
        }

        private sealed class PendingQualityState
        {
            internal long SessionId;
            internal int Generation;
            internal ProtocolFrame Frame;
        }

        private readonly object _frameQueueLock = new object();
        private PendingFrame _pendingFrame;
        private PendingQualityState _pendingQualityState;
        private byte[] _batchBuffer = new byte[64 * 1024];
        private uint _batchFrameSequence;
        private Thread _frameSenderThread;
        private volatile bool _frameSenderRunning;

        /// <summary>
        /// 完整底图可以覆盖旧帧；局部更新依赖前一帧，等待发送线程取走后再入队。
        /// 修复帧优先级最低：实时局部帧会丢弃待发修复帧，完整帧会覆盖任意待发帧。
        /// </summary>
        private bool EnqueueFrame(PendingFrame frame, bool isRepair)
        {
            if (frame.UseTileProtocol && !frame.IsFullFrame && !isRepair && frame.Tiles.Count > 1)
                PrioritizeClickTile(frame);

            PendingFrame dropped_repair = null;
            bool accepted = false;
            lock (_frameQueueLock)
            {
                accepted = EnqueueFrameLocked(frame, isRepair, ref dropped_repair);
                if (accepted)
                    Monitor.PulseAll(_frameQueueLock);
            }

            if (dropped_repair != null)
                _capture.RequeueRepairs(dropped_repair.Tiles);
            return accepted;
        }

        // 只调整同一帧内的发送顺序。底图、修复块和跨帧顺序保持不变。
        private void PrioritizeClickTile(PendingFrame frame)
        {
            int x, y;
            lock (_sessionLock)
            {
                long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - _clickTicks;
                if (_clickTicks == 0 || elapsed > CLICK_PRIORITY_MS * System.Diagnostics.Stopwatch.Frequency / 1000)
                    return;
                x = (int)Math.Round(_clickX * (frame.Width - 1));
                y = (int)Math.Round(_clickY * (frame.Height - 1));
            }

            for (int i = 0; i < frame.Tiles.Count; i++)
            {
                var tile = frame.Tiles[i];
                if (tile.IsRepair || x < tile.X || x >= tile.X + tile.Width ||
                    y < tile.Y || y >= tile.Y + tile.Height)
                    continue;

                frame.Tiles[i] = frame.Tiles[0];
                frame.Tiles[0] = tile;
                frame.HasClickTile = true;
                return;
            }
        }

        private bool EnqueueFrameLocked(PendingFrame frame, bool isRepair, ref PendingFrame dropped_repair)
        {
            if (!_running || !_frameSenderRunning || _server.CurrentSessionId != frame.SessionId ||
                _capture.QualityGeneration != frame.QualityGeneration)
                return false;

            if (isRepair)
            {
                if (_pendingFrame != null)
                    return false;
                _pendingFrame = frame;
                return true;
            }

            if (frame.IsFullFrame)
            {
                if (_pendingFrame != null)
                {
                    _buffers.Return(_pendingFrame.Buffer);
                    FrameDiagnostics.RecordReplacement();
                    _pendingFrame = null;
                }
                _pendingFrame = frame;
                return true;
            }

            // 局部实时帧：待发修复帧直接让路；待发实时帧必须等发送线程取走，保持增量顺序。
            if (_pendingFrame != null && _pendingFrame.IsRepair)
            {
                dropped_repair = _pendingFrame;
                _buffers.Return(dropped_repair.Buffer);
                _pendingFrame = null;
            }
            while (_pendingFrame != null && _running && _frameSenderRunning)
            {
                if (_server.CurrentSessionId != frame.SessionId ||
                    _capture.QualityGeneration != frame.QualityGeneration)
                    return false;
                Monitor.Wait(_frameQueueLock, 100);
                if (_pendingFrame != null && _pendingFrame.IsRepair)
                {
                    dropped_repair = _pendingFrame;
                    _buffers.Return(dropped_repair.Buffer);
                    _pendingFrame = null;
                }
            }
            if (!_running || !_frameSenderRunning || _server.CurrentSessionId != frame.SessionId ||
                _capture.QualityGeneration != frame.QualityGeneration)
                return false;
            if (_pendingFrame != null)
            {
                _buffers.Return(_pendingFrame.Buffer);
                FrameDiagnostics.RecordReplacement();
            }
            _pendingFrame = frame;
            return true;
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

        private void StartCursorSender()
        {
            _cursorThreadRunning = true;
            _cursorThread = new Thread(CursorSenderLoop)
            {
                IsBackground = true,
                Name = "CursorSender"
            };
            _cursorThread.Start();
        }

        private void StopCursorSender()
        {
            _cursorThreadRunning = false;
            var thread = _cursorThread;
            _cursorThread = null;
            if (thread != null && thread.IsAlive && !thread.Join(1000))
                FrameDiagnostics.RecordEvent("光标发送线程仍在退出");
        }

        /// <summary>
        /// 独立轮询系统光标并发送 CursorUpdate，不等待桌面采集/编码和图像队列；
        /// 光标形状变化时才附带位图，位置变化只发 16 字节头部。
        /// </summary>
        private void CursorSenderLoop()
        {
            int last_x = int.MinValue, last_y = int.MinValue;
            bool last_visible = false;
            long last_session = 0;
            Capture.CursorShapeSnapshot last_shape = null;
            bool last_in_frame = false;
            while (_cursorThreadRunning)
            {
                try
                {
                    long session_id = _server.CurrentSessionId;
                    if (session_id == 0 || _capture == null || !_capture.IsTileProtocolActive)
                    {
                        last_session = 0;
                        last_x = int.MinValue;
                        last_y = int.MinValue;
                        Thread.Sleep(20);
                        continue;
                    }

                    if (!Capture.DesktopCursor.TryGet(out int cursor_x, out int cursor_y,
                            out bool cursor_showing))
                    {
                        Thread.Sleep(20);
                        continue;
                    }

                    var bounds = _capture.GetCaptureBounds();
                    bool inside = cursor_x >= bounds.Left && cursor_x < bounds.Right &&
                        cursor_y >= bounds.Top && cursor_y < bounds.Bottom;
                    bool in_frame = cursor_showing && inside && _capture.PointerInDesktop;
                    bool visible = cursor_showing && inside && !in_frame;
                    int relative_x = Math.Max(0, Math.Min(Math.Max(0, bounds.Width - 1),
                        cursor_x - bounds.Left));
                    int relative_y = Math.Max(0, Math.Min(Math.Max(0, bounds.Height - 1),
                        cursor_y - bounds.Top));
                    var shape = _capture.CurrentCursorShape;
                    bool new_session = last_session != session_id;
                    // 切换显示器后新设备的形状编号可能重复，直接比较不可变快照。
                    bool shape_changed = !ReferenceEquals(last_shape, shape) || new_session;
                    bool send_shape = shape_changed && shape != null;
                    bool position_changed = new_session || relative_x != last_x ||
                        relative_y != last_y || visible != last_visible || in_frame != last_in_frame;

                    if (position_changed || shape_changed)
                    {
                        var info = new CursorUpdateInfo
                        {
                            InFrame = in_frame,
                            Visible = visible,
                            X = relative_x,
                            Y = relative_y,
                            ResetShape = shape_changed && shape == null,
                            HasShape = send_shape,
                            Width = send_shape ? shape.Width : 0,
                            Height = send_shape ? shape.Height : 0,
                            HotspotX = send_shape ? shape.HotspotX : 0,
                            HotspotY = send_shape ? shape.HotspotY : 0,
                            ShapeBgra = send_shape ? shape.Bgra : null,
                        };
                        var frame = ProtocolFrame.CreateCursorUpdate(info);
                        // 发送锁被图像批次占用时立即放弃，下次轮询发送最新位置，不阻塞光标线程。
                        if (_server.SendForSession(session_id, frame, false))
                        {
                            last_session = session_id;
                            last_x = relative_x;
                            last_y = relative_y;
                            last_visible = visible;
                            last_in_frame = in_frame;
                            last_shape = shape;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Server] Cursor sender error: {ex.Message}");
                    Thread.Sleep(50);
                }
                Thread.Sleep(8);
            }
        }

        private void FrameSenderLoop()
        {
            long sentSessionId = 0;
            int sentWidth = 0, sentHeight = 0;
            while (_frameSenderRunning)
            {
                PendingQualityState quality_state = null;
                PendingFrame frame = null;
                lock (_frameQueueLock)
                {
                    while (_pendingQualityState == null && _pendingFrame == null && _frameSenderRunning)
                        Monitor.Wait(_frameQueueLock);
                    if (!_frameSenderRunning)
                        return;
                    if (_pendingQualityState != null)
                    {
                        quality_state = _pendingQualityState;
                        _pendingQualityState = null;
                    }
                    else
                    {
                        frame = _pendingFrame;
                        _pendingFrame = null;
                        Monitor.PulseAll(_frameQueueLock);
                    }
                }

                if (quality_state != null)
                {
                    SendQualityState(quality_state);
                    continue;
                }

                try
                {
                    SendFrame(frame, ref sentSessionId, ref sentWidth, ref sentHeight);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Server] Frame send failed: {ex.Message}");
                    if (frame.IsRepair)
                        _capture.RequeueRepairs(frame.Tiles);
                    else
                        _capture.RequestFullFrame();
                }
                finally
                {
                    _buffers.Return(frame.Buffer);
                }
            }
        }

        private void SendQualityState(PendingQualityState state)
        {
            if (_server.CurrentSessionId != state.SessionId ||
                _capture.QualityGeneration != state.Generation)
                return;
            _server.SendForSession(state.SessionId, state.Frame);
        }

        private void SendFrame(PendingFrame frame, ref long sentSessionId, ref int sentWidth,
            ref int sentHeight)
        {
            long sessionId = frame.SessionId;
            if (_server.CurrentSessionId != sessionId)
            {
                if (frame.IsRepair)
                    _capture.RequeueRepairs(frame.Tiles);
                return;
            }
            if (_capture.QualityGeneration != frame.QualityGeneration)
            {
                // 画质切换已经由接收线程重置采集状态并要求完整底图，这里只丢弃旧帧。
                return;
            }

            // 分辨率和对应底图由同一线程依次发送，旧图不能越过新分辨率。
            if (sentSessionId != sessionId || sentWidth != frame.Width || sentHeight != frame.Height)
            {
                var info = new byte[4];
                Buffer.BlockCopy(BitConverter.GetBytes(frame.Width), 0, info, 0, 2);
                Buffer.BlockCopy(BitConverter.GetBytes(frame.Height), 0, info, 2, 2);
                if (!_server.SendForSession(sessionId, new ProtocolFrame(FrameType.ScreenInfo, info)))
                {
                    if (frame.IsRepair)
                        _capture.RequeueRepairs(frame.Tiles);
                    return;
                }
                sentSessionId = sessionId;
                sentWidth = frame.Width;
                sentHeight = frame.Height;
            }

            // 0×0 仅通知一次采集暂停。下次恢复即使尺寸不变也会重新发送分辨率。
            if (frame.Width == 0 && frame.Height == 0)
                return;

            bool all_sent = frame.UseTileProtocol
                ? SendTileBatches(frame)
                : SendLegacyTiles(frame);
            if (!all_sent)
            {
                if (frame.IsRepair)
                    _capture.RequeueRepairs(frame.Tiles);
                else
                    _capture.RequestFullFrame();
                return;
            }

            if (!_server.SendForSession(sessionId, new ProtocolFrame(FrameType.TileEnd, Array.Empty<byte>())))
            {
                if (frame.IsRepair)
                    _capture.RequeueRepairs(frame.Tiles);
                else
                    _capture.RequestFullFrame();
            }
        }

        private bool SendLegacyTiles(PendingFrame frame)
        {
            foreach (var tile in frame.Tiles)
            {
                var image = ProtocolFrame.FromTileBuffer(tile);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                if (!_server.SendForSession(frame.SessionId, image))
                    return false;
                FrameDiagnostics.RecordNetwork(watch.ElapsedMilliseconds, tile.JpegLength);
                NoteSendLatency(watch.ElapsedMilliseconds);
            }
            return true;
        }

        private bool SendTileBatches(PendingFrame frame)
        {
            uint sequence = ++_batchFrameSequence;
            int index = 0;
            int tile_count = frame.Tiles.Count;
            while (index < tile_count)
            {
                int batch_start = index;
                int payload_length = TileBatchProtocol.HeaderSize;
                int batch_count = 0;
                bool batch_repair = frame.Tiles[index].IsRepair;
                // 点击处单独发出，控制端可立即解码显示，无需等其余分块到齐。
                int batch_limit = frame.HasClickTile && index == 0 ? 1 : TileBatchProtocol.MaxTilesPerBatch;
                while (index < tile_count && batch_count < batch_limit)
                {
                    var candidate = frame.Tiles[index];
                    if (candidate.IsRepair != batch_repair)
                        break;
                    int record_size = TileBatchProtocol.RecordHeaderSize + candidate.JpegLength;
                    if (batch_count > 0 &&
                        payload_length + record_size > TileBatchProtocol.MaxBatchPayloadBytes)
                        break;
                    payload_length += record_size;
                    batch_count++;
                    index++;
                }

                const int header_offset = ProtocolFrame.WireHeaderSize;
                if (_batchBuffer.Length < header_offset + payload_length)
                    _batchBuffer = new byte[header_offset + TileBatchProtocol.MaxBatchPayloadBytes];

                byte flags = 0;
                if (frame.IsFullFrame)
                {
                    flags |= TileBatchProtocol.FlagFullFramePart;
                    if (batch_start == 0)
                        flags |= TileBatchProtocol.FlagFullFrameStart;
                }
                if (batch_repair)
                    flags |= TileBatchProtocol.FlagRepair;
                if (index >= tile_count)
                    flags |= TileBatchProtocol.FlagLastBatch;

                TileBatchProtocol.WriteHeader(_batchBuffer, header_offset, flags, ScreenCapture.TileSize,
                    sequence, batch_count);
                int cursor = header_offset + TileBatchProtocol.HeaderSize;
                for (int i = batch_start; i < batch_start + batch_count; i++)
                {
                    var tile = frame.Tiles[i];
                    var record = new TileRecordInfo
                    {
                        X = tile.X,
                        Y = tile.Y,
                        Width = tile.Width,
                        Height = tile.Height,
                        Encoding = tile.Encoding,
                        Version = tile.TileVersion,
                        DataLength = tile.JpegLength,
                    };
                    TileBatchProtocol.WriteRecordHeader(_batchBuffer, cursor, record);
                    cursor += TileBatchProtocol.RecordHeaderSize;
                    Buffer.BlockCopy(tile.JpegData, tile.DataOffset, _batchBuffer, cursor, tile.JpegLength);
                    cursor += tile.JpegLength;
                }

                var batch_frame = new ProtocolFrame(FrameType.TileBatch, _batchBuffer, header_offset, payload_length);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                if (!_server.SendForSession(frame.SessionId, batch_frame))
                    return false;
                FrameDiagnostics.RecordNetwork(watch.ElapsedMilliseconds, cursor);
                NoteSendLatency(watch.ElapsedMilliseconds);
            }
            return true;
        }

        private void NoteSendLatency(long milliseconds)
        {
            if (milliseconds < 30)
                return;
            // 发送明显变慢时暂停后台修复 1 秒，优先让实时画面和心跳通过。
            Interlocked.Exchange(ref _repairPauseUntilTicks,
                System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency);
        }

        private void StopFrameSender()
        {
            lock (_frameQueueLock)
            {
                _frameSenderRunning = false;
                _buffers.Return(_pendingFrame?.Buffer);
                _pendingFrame = null;
                _pendingQualityState = null;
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
                        // 不完整的坐标同样作定位失败处理，防止下一次点击沿用旧位置。
                        float x = float.NaN;
                        float y = float.NaN;
                        if (frame.Payload.Length == 8)
                        {
                            x = BitConverter.ToSingle(frame.Payload, 0);
                            y = BitConverter.ToSingle(frame.Payload, 4);
                        }
                        WithInputSession(session =>
                        {
                            session.MovePointer(x, y, _capture.GetCaptureBounds());
                            if (!session.PointerBlocked && session.IsDragging)
                                NoteViewportMotion();
                        });
                        break;

                    case FrameType.MouseLeftDown:
                        WithInputSession(session => HandleMouseDown(session, InputSession.MouseButtonKind.Left));
                        break;

                    case FrameType.MouseLeftUp:
                        WithInputSession(session => session.MouseUp(InputSession.MouseButtonKind.Left));
                        break;

                    case FrameType.MouseRightDown:
                        WithInputSession(session => HandleMouseDown(session, InputSession.MouseButtonKind.Right));
                        break;

                    case FrameType.MouseRightUp:
                        WithInputSession(session => session.MouseUp(InputSession.MouseButtonKind.Right));
                        break;

                    case FrameType.MouseWheel:
                        if (frame.Payload.Length >= 4)
                        {
                            var delta = BitConverter.ToInt32(frame.Payload, 0);
                            WithInputSession(session =>
                            {
                                if (!session.PointerBlocked)
                                {
                                    NoteViewportMotion();
                                    InputSimulator.MouseWheel(delta);
                                }
                            });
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

                    case FrameType.QualityRequest:
                        ApplyQualityRequest(frame.Payload);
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

        /// <summary>
        /// 控制端请求切换本会话画质。只允许新协议控制端使用；配置成功后发送实际生效状态，
        /// 再由采集线程重新发送完整底图，旧控制端始终停留在旧版 JPEG 路径。
        /// </summary>
        private void ApplyQualityRequest(byte[] payload)
        {
            if (!ProtocolFrame.TryParseQualityRequest(payload, out ImageQualityMode mode, out int quality))
                return;
            long session_id = _server.CurrentSessionId;
            if (session_id == 0)
                return;

            var state = _capture.ConfigureTileSession(mode, quality, _highJpegQuality,
                _staticRefreshMilliseconds);
            int generation = _capture.QualityGeneration;
            var state_frame = ProtocolFrame.CreateQualityState(state);
            lock (_frameQueueLock)
            {
                if (_pendingFrame != null)
                {
                    _buffers.Return(_pendingFrame.Buffer);
                    _pendingFrame = null;
                }
                _pendingQualityState = new PendingQualityState
                {
                    SessionId = session_id,
                    Generation = generation,
                    Frame = state_frame,
                };
                Monitor.PulseAll(_frameQueueLock);
            }
            _nextRepairAttemptTicks = 0;
            Interlocked.Exchange(ref _repairPauseUntilTicks, 0);
            FrameDiagnostics.RecordEvent($"会话画质请求 {mode} Q{quality}，实际生效：{state.Description}");
        }

        private void NoteViewportMotion()
        {
            long until = System.Diagnostics.Stopwatch.GetTimestamp() +
                MotionWindowMilliseconds * System.Diagnostics.Stopwatch.Frequency / 1000;
            Interlocked.Exchange(ref _motionUntilTicks, until);
        }

        private void HandleMouseDown(InputSession session, InputSession.MouseButtonKind button)
        {
            session.MouseDown(button);
            if (session.PointerBlocked || float.IsNaN(session.PointerX) || float.IsNaN(session.PointerY))
                return;

            lock (_sessionLock)
            {
                if (_inputSession != session)
                    return;
                _clickX = session.PointerX;
                _clickY = session.PointerY;
                _clickTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }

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
                _clickTicks = 0;
                Interlocked.Exchange(ref _motionUntilTicks, 0);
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

            // 新会话先按旧版协议出图，收到 QualityRequest 后才切换到分块/无损协议。
            _capture.ConfigureLegacySession();
            lock (_frameQueueLock)
            {
                if (_pendingFrame != null)
                {
                    _buffers.Return(_pendingFrame.Buffer);
                    _pendingFrame = null;
                }
                _pendingQualityState = null;
                Monitor.PulseAll(_frameQueueLock);
            }
            _nextRepairAttemptTicks = 0;
            Interlocked.Exchange(ref _repairPauseUntilTicks, 0);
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
                _pendingQualityState = null;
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
                StopCursorSender();
                StopFrameSender();
                _buffers.Clear();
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
