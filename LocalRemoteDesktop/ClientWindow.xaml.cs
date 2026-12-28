using System;
using System.Collections.Concurrent;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using LocalRemoteDesktop.Models;
using LocalRemoteDesktop.Network;
using LocalRemoteDesktop.Utils;

namespace LocalRemoteDesktop
{
    public partial class ClientWindow : Window
    {
        private RemoteClient _client;
        private volatile bool _isConnected;
        private bool _isFullscreen = true;
        private System.Windows.Forms.Screen _screen;
        private int _remoteWidth, _remoteHeight; // 远程桌面分辨率
        private bool _statsBarPinned; // F12 固定显示
        private readonly string _targetHost;
        private readonly int _targetPort;
        private volatile bool _isClosing;
        private bool _hasWarnedReadOnly;
        // 仅记录本窗口实际转发且尚未松开的虚拟键，失焦时补发释放。
        private readonly bool[] _pressedRemoteKeys = new bool[256];

        // 帧率统计
        private long _displayedFrameCount;   // 只计真正显示出来的画面
        private long _receivedImageCount;
        private long _totalDisplayed;
        private long _bytesReceived;
        private long _statsWindowStartTicks; // Stopwatch ticks，避免 DateTime 时钟跳变
        private System.Windows.Threading.DispatcherTimer _statsTimer;
        private System.Windows.Threading.DispatcherTimer _hideStatsTimer;
        private System.Diagnostics.Stopwatch _latencyWatch = new System.Diagnostics.Stopwatch();
        private long _roundTripMilliseconds;

        // 解码：整屏可替换待处理画面，增量必须按顺序合成
        private readonly object _pendingFrameLock = new object();
        private TileFrame _pendingFrame;
        private System.Windows.Media.Imaging.WriteableBitmap _canvas;
        private bool _isDecodingFrame;
        private byte[] _decodedPixels;
        // JPEG 通常直接输出 Bgr24，画布使用相同格式，每个像素少一次补齐和一个字节的缓冲。
        private const int BytesPerPixel = 3;
        private volatile bool _hasReceivedFrame;
        private int _hasReportedFrameError;
        private int _screenVersion;
        private int _incomingWidth, _incomingHeight;
        private int _needsFullFrame;
        private bool _skipPatches;
        private int _recoveryGeneration;

        public ClientWindow(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("远程主机不能为空。", nameof(host));
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            _targetHost = host;
            _targetPort = port;

            InitializeComponent();
            _screen = System.Windows.Forms.Screen.PrimaryScreen;
            Title = $"远程桌面控制 - {_targetHost}:{_targetPort}";
            GoFullscreen();

            // 帧率统计定时器（每 500ms 刷新）
            _statsTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _statsTimer.Tick += UpdateStats;

            _hideStatsTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _hideStatsTimer.Tick += HideStatsBar;
            RemoteImage.LostMouseCapture += (sender, args) => ReleaseRemoteButtons();
            Activated += (sender, args) => RemoteImage.Focus();
            Deactivated += (sender, args) =>
            {
                ReleaseRemoteKeys();
                ReleaseRemoteButtons();
            };

            _latencyWatch.Start();
            _statsWindowStartTicks = _latencyWatch.ElapsedTicks;
        }

        #region 全屏 / 窗口化切换

        private void GoFullscreen()
        {
            _isFullscreen = true;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            Left = _screen.Bounds.X;
            Top = _screen.Bounds.Y;
            Width = _screen.Bounds.Width;
            Height = _screen.Bounds.Height;
            Topmost = true;
            ModeText.Text = "窗口化";
            ModeIcon.Text = "\uE73F";
        }

        private void GoWindowed()
        {
            _isFullscreen = false;
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = WindowState.Normal;
            Topmost = false;
            Width = _screen.Bounds.Width * 0.75;
            Height = _screen.Bounds.Height * 0.75;
            Left = (_screen.Bounds.Width - Width) / 2;
            Top = (_screen.Bounds.Height - Height) / 2;
            ModeText.Text = "全屏";
            ModeIcon.Text = "\uE740";
        }

        private void ToggleFullscreen()
        {
            if (_isFullscreen)
                GoWindowed();
            else
                GoFullscreen();
        }

        #endregion

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            RemoteImage.Focus();
            ThreadPool.QueueUserWorkItem(_ => ConnectToServer());
        }

        private void ConnectToServer()
        {
            try
            {
                FrameDiagnostics.RecordEvent($"控制端 {App.DisplayVersion} 开始连接");
                _client = new RemoteClient();
                _client.ReceiveImage = OnFrameReceived;
                _client.FrameReceived += OnFrameReceived;
                _client.Disconnected += OnDisconnected;

                if (_client.Connect(_targetHost, _targetPort))
                {
                    if (_isClosing)
                    {
                        _client.Dispose();
                        return;
                    }

                    if (!StartSessionWorkers())
                        return;
                    Dispatcher.Invoke(() =>
                    {
                        if (_isClosing || !_isConnected)
                            return;
                        _statsTimer.Start();
                        // 接收线程可能已经显示了首帧或报告了解码错误。
                        if (_hasReceivedFrame || Volatile.Read(ref _hasReportedFrameError) != 0)
                            return;

                        StatusText.Text = "已连接 — 正在接收画面";
                        StatusText.Visibility = Visibility.Visible;
                    });
                }
                else
                {
                    if (!_isClosing)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            StatusText.Text = $"无法连接到 {_targetHost}:{_targetPort}，请检查地址和对方是否已启动";
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                StopSessionWorkers();
                _client?.Dispose();
                System.Diagnostics.Debug.WriteLine($"[Client] Connect error: {ex.Message}");
                if (!_isClosing)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        StatusText.Text = $"连接 {_targetHost}:{_targetPort} 失败";
                        StatusText.Visibility = Visibility.Visible;
                    }));
                }
            }
        }

        private void OnFrameReceived(ProtocolFrame frame)
        {
            // 带宽统计包含所有入站帧，画面帧率只计成功写入画布的帧。
            Interlocked.Add(ref _bytesReceived, frame.PayloadLength);
            frame = frame.OpenFileMessage(out int transferId);
            if (frame.Type == FrameType.FileAccept || frame.Type == FrameType.FileReject ||
                frame.Type == FrameType.FileTransferResult)
            {
                if (transferId != Volatile.Read(ref _activeTransferId) || _isClosing)
                    return;
            }

            switch (frame.Type)
            {
                case FrameType.ScreenInfo:
                    HandleScreenInfo(frame);
                    break;

                case FrameType.TileImage:
                    if (Interlocked.Increment(ref _receivedImageCount) == 1)
                        FrameDiagnostics.RecordEvent($"控制端收到首个图像包，{frame.PayloadLength} 字节");
                    HandleTileImage(frame);
                    break;

                case FrameType.TileEnd:
                    HandleTileEnd();
                    break;

                case FrameType.SessionInfo:
                    HandleSessionInfo(frame);
                    break;

                case FrameType.FileAccept:
                    SetFileReply(FileReplyKind.Accepted, null);
                    break;

                case FrameType.FileReject:
                    SetFileReply(FileReplyKind.Rejected, DecodeMessage(frame.Payload, "文件传输被拒绝"));
                    break;

                case FrameType.FileTransferResult:
                    var succeeded = frame.Payload.Length > 0 && frame.Payload[0] != 0;
                    var resultMessage = frame.Payload.Length > 1
                        ? System.Text.Encoding.UTF8.GetString(frame.Payload, 1, frame.Payload.Length - 1)
                        : null;
                    SetFileReply(succeeded ? FileReplyKind.Completed : FileReplyKind.Failed,
                        resultMessage);
                    break;

                case FrameType.Heartbeat:
                    if (frame.Payload.Length >= 8)
                    {
                        long sentTicks = BitConverter.ToInt64(frame.Payload, 0);
                        long rttTicks = System.Diagnostics.Stopwatch.GetTimestamp() - sentTicks;
                        if (Volatile.Read(ref _needsFullFrame) != 0)
                            _client?.QueueCommand(new ProtocolFrame(FrameType.RequestFullFrame, Array.Empty<byte>()));
                        if (rttTicks < 0)
                            break;
                        _roundTripMilliseconds = rttTicks * 1000 / System.Diagnostics.Stopwatch.Frequency;
                    }
                    break;

                case FrameType.ClipboardText:
                    _clipboard?.Receive(frame.Payload);
                    break;
            }
        }

        private void HandleSessionInfo(ProtocolFrame frame)
        {
            var permissions = ProtocolFrame.ParseSessionInfo(frame.Payload);
            UpdateSessionStatus(permissions);
        }

        private void UpdateSessionStatus(SessionPermissions permissions)
        {
            var canControl = (permissions & SessionPermissions.ControlInput) != 0;
            PostStatus(canControl ? "已连接 — 可远程控制" : "已连接 — 只读查看（未授权键鼠）");
        }

        /// <summary>
        /// 旧被控端直接发送整屏 JPEG，新版在 JPEG 前加了 8 字节的区域坐标和尺寸。
        /// 两者共用 TileImage 类型，不能无条件剥掉前 8 字节。
        /// </summary>
        private void HandleTileImage(ProtocolFrame frame)
        {
            bool queued = false;
            try
            {
                int length = frame.PayloadLength;
                var bytes = frame.Payload;
                int offset = 0;
                int x = 0, y = 0, width = _incomingWidth, height = _incomingHeight;
                if (!HasJpegHeader(bytes, length, 0))
                {
                    offset = ProtocolFrame.TileHeaderSize;
                    if (!HasJpegHeader(bytes, length, offset))
                    {
                        ReportFirstFrameError("无法识别画面格式，请检查两端版本");
                        return;
                    }
                    x = BitConverter.ToUInt16(bytes, 0);
                    y = BitConverter.ToUInt16(bytes, 2);
                    width = BitConverter.ToUInt16(bytes, 4);
                    height = BitConverter.ToUInt16(bytes, 6);
                    if (width == 0 || height == 0)
                    {
                        ReportFirstFrameError("画面区域尺寸无效");
                        return;
                    }
                }

                bool full = x == 0 && y == 0 && width == _incomingWidth && height == _incomingHeight;
                var pending = new TileFrame(_screenVersion, x, y, width, height, bytes)
                {
                    Owner = frame,
                    Offset = offset,
                    Count = length - offset
                };

                lock (_pendingFrameLock)
                {
                    // 仅首次积压给解码线程留出短暂缓冲。缺帧后直接跳过增量，避免每帧都阻塞心跳。
                    if (!full && _skipPatches)
                        return;
                    if (!full && _pendingFrame != null)
                        Monitor.Wait(_pendingFrameLock, 100);
                    if (_isClosing || pending.Version != _screenVersion || (!full && _skipPatches))
                        return;
                    if (!full && _pendingFrame != null)
                    {
                        ReportFirstFrameError("解码积压，重新请求底图");
                        return;
                    }
                    // 完整底图已排在后续增量前面，可恢复接收。显示成功后才停止心跳补图。
                    if (full)
                        _skipPatches = false;
                    pending.IsFullFrame = full;
                    pending.RecoveryGeneration = _recoveryGeneration;
                    _pendingFrame?.Owner?.ReleaseImage();
                    _pendingFrame = pending;
                    queued = true;
                    if (_isDecodingFrame)
                        return;
                    _isDecodingFrame = true;
                }
                ThreadPool.QueueUserWorkItem(_ => DecodePendingFrames());
            }
            finally
            {
                if (!queued)
                    frame.ReleaseImage();
            }
        }

        private static bool HasJpegHeader(byte[] payload, int length, int offset)
        {
            return length >= offset + 3 && payload[offset] == 0xFF &&
                payload[offset + 1] == 0xD8 && payload[offset + 2] == 0xFF;
        }

        private void ReportFirstFrameError(string message)
        {
            bool request;
            lock (_pendingFrameLock)
            {
                _skipPatches = true;
                _recoveryGeneration++;
                request = Interlocked.Exchange(ref _needsFullFrame, 1) == 0;
            }
            if (request)
                _client?.QueueCommand(new ProtocolFrame(FrameType.RequestFullFrame, Array.Empty<byte>()));

            // 连续坏帧只提示一次，仍继续接收，首张有效画面会自动隐藏提示。
            if (Interlocked.Exchange(ref _hasReportedFrameError, 1) != 0)
                return;
            FrameDiagnostics.RecordEvent($"控制端 {message}");
            if (!_hasReceivedFrame)
                PostStatus(message);
        }

        private void ReportDecodeError(TileFrame failed, string message)
        {
            lock (_pendingFrameLock)
            {
                // 单线程顺序解码，待处理的底图一定比失败帧新。让它先尝试恢复。
                if (_isClosing || failed.Version != _screenVersion ||
                    failed.RecoveryGeneration != _recoveryGeneration || _pendingFrame?.IsFullFrame == true)
                    return;

                // 依赖失败帧的增量不能再合成到画布。
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
                ReportFirstFrameError(message);
            }
        }

        private void DecodePendingFrames()
        {
            while (!_isClosing)
            {
                TileFrame pending;
                lock (_pendingFrameLock)
                {
                    pending = _pendingFrame;
                    _pendingFrame = null;
                    Monitor.PulseAll(_pendingFrameLock);
                    if (pending == null)
                    {
                        _isDecodingFrame = false;
                        return;
                    }
                }

                try
                {
                    DecodeAndDisplay(pending);
                }
                catch (Exception ex)
                {
                    ReportDecodeError(pending, $"画面处理失败：{ex.Message}");
                }
                finally
                {
                    pending.Owner?.ReleaseImage();
                }
            }
        }

        private sealed class TileFrame
        {
            public TileFrame(int version, int x, int y, int width, int height, byte[] jpeg)
            {
                Version = version;
                Width = width;
                Height = height;
                X = x;
                Y = y;
                Jpeg = jpeg;
                Count = jpeg.Length;
            }

            public int Version { get; }
            public int Width { get; }
            public int Height { get; }
            public int X { get; }
            public int Y { get; }
            public byte[] Jpeg { get; }
            internal ProtocolFrame Owner;
            internal int RecoveryGeneration;
            internal bool IsFullFrame;
            internal int Offset;
            internal int Count;
        }

        private void DecodeAndDisplay(TileFrame tile)
        {
            int width, height;
            using (var stream = new MemoryStream(tile.Jpeg, tile.Offset, tile.Count, false))
            {
                var decoder = new System.Windows.Media.Imaging.JpegBitmapDecoder(
                    stream, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                    // 在流存活期间完成 CopyPixels，避免 WPF 为每帧保留一份整屏原生缓存。
                    System.Windows.Media.Imaging.BitmapCacheOption.None);
                System.Windows.Media.Imaging.BitmapSource bitmap = decoder.Frames[0];
                if (bitmap.Format != System.Windows.Media.PixelFormats.Bgr24)
                {
                    bitmap = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                        bitmap, System.Windows.Media.PixelFormats.Bgr24, null, 0);
                }

                width = bitmap.PixelWidth;
                height = bitmap.PixelHeight;
                if (tile.Width > 0 && (tile.Width != width || tile.Height != height))
                    throw new InvalidDataException("JPEG 尺寸与画面头不一致");
                // 在解码线程上完成像素转换。跨线程只交付普通字节，避免 WPF 延迟解码占用 UI。
                int stride = checked(width * BytesPerPixel);
                int length = checked(stride * height);
                // 降低分辨率时归还旧大数组，局部更新保持复用，避免因区域大小波动反复分配。
                if (_decodedPixels == null || _decodedPixels.Length < length ||
                    (tile.IsFullFrame && _decodedPixels.Length > length))
                    _decodedPixels = new byte[length];
                bitmap.CopyPixels(_decodedPixels, stride, 0);
            }

            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            if (!_hasReceivedFrame)
            {
                FrameDiagnostics.RecordEvent($"控制端首帧解码 {width}x{height}，JPEG {tile.Count} 字节，" +
                    FrameDiagnostics.DescribePixels(_decodedPixels, width, height, BytesPerPixel));
            }

            // 与输入同优先级，避免写图反复插到已排队的鼠标事件之前。
            Dispatcher.Invoke(() => DisplayPixels(tile, width, height),
                System.Windows.Threading.DispatcherPriority.Input);
            if (Interlocked.Read(ref _totalDisplayed) == 1)
                FrameDiagnostics.RecordEvent("控制端首帧已写入画布");
        }

        private void DisplayPixels(TileFrame tile, int width, int height)
        {
            if (_isClosing)
                return;

            // 旧图可能在切换分辨率前就已开始解码，不能让它重建新画布。
            if (tile.Version != _screenVersion)
                return;

            // 兼容未发送 ScreenInfo 的旧整屏 JPEG。
            if (_remoteWidth == 0 && tile.X == 0 && tile.Y == 0)
            {
                _remoteWidth = width;
                _remoteHeight = height;
            }

            bool isFullFrame = tile.X == 0 && tile.Y == 0 && width == _remoteWidth && height == _remoteHeight;
            if (tile.X < 0 || tile.Y < 0 || tile.X + width > _remoteWidth || tile.Y + height > _remoteHeight)
                throw new InvalidDataException("更新区域超出远程分辨率");

            if (_canvas == null && !isFullFrame)
                throw new InvalidDataException("缺少完整底图");

            if (_canvas == null)
            {
                _canvas = new System.Windows.Media.Imaging.WriteableBitmap(
                    _remoteWidth, _remoteHeight, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null);
                RemoteImage.Source = _canvas;
            }

            _canvas.WritePixels(new Int32Rect(0, 0, width, height), _decodedPixels, width * BytesPerPixel, tile.X, tile.Y);
            if (isFullFrame)
            {
                lock (_pendingFrameLock)
                {
                    // 积压前已在解码的旧底图不能清除本轮补图请求。
                    if (tile.RecoveryGeneration == _recoveryGeneration)
                    {
                        Interlocked.Exchange(ref _needsFullFrame, 0);
                        Interlocked.Exchange(ref _hasReportedFrameError, 0);
                    }
                }
            }
            Interlocked.Increment(ref _displayedFrameCount);
            Interlocked.Increment(ref _totalDisplayed);
            if (!_hasReceivedFrame)
            {
                _hasReceivedFrame = true;
                StatusText.Visibility = Visibility.Collapsed;
                BottomHint.Visibility = Visibility.Collapsed;
                ShowStatsBar();
            }
        }

        private long _disconnectedAt;

        private void OnDisconnected()
        {
            StopSessionWorkers();
            Interlocked.Exchange(ref _disconnectedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            Interlocked.Increment(ref _screenVersion);
            lock (_pendingFrameLock)
            {
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
            }
            FrameDiagnostics.RecordEvent($"控制端断开，收图 {Interlocked.Read(ref _receivedImageCount)}，" +
                $"已显示 {Interlocked.Read(ref _totalDisplayed)}");
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosing)
                    return;
                // 首帧之前即断开时也需要执行延迟释放。
                ReleaseRemoteKeys();
                ReleaseRemoteButtons();
                _statsTimer.Start();
                StatusText.Text = "连接已断开";
                StatusText.Visibility = Visibility.Visible;
            }));
        }

        /// <summary>把状态文字投递到界面线程。窗口关闭后调用是安全的。</summary>
        private void PostStatus(string text)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosing)
                        return;

                    StatusText.Text = text;
                    // 画面已就绪时，状态只在顶部条上短暂显示，不遮挡画面。
                    StatusText.Visibility = _hasReceivedFrame
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                    ShowStatsBar();
                }));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Client] PostStatus failed: {ex.Message}");
            }
        }

        #region 屏幕信息和帧结束标记

        private void HandleScreenInfo(ProtocolFrame frame)
        {
            if (frame.Payload.Length < 4) return;
            int w = BitConverter.ToUInt16(frame.Payload, 0);
            int h = BitConverter.ToUInt16(frame.Payload, 2);
            if (w <= 0 || h <= 0) return;

            if (_isClosing || (w == _incomingWidth && h == _incomingHeight))
                return;

            lock (_pendingFrameLock)
            {
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
            }

            // 接收线程直接切换编号，不因 UI 忙而阻塞后续心跳。重建优先于 Render 写图。
            int version = Interlocked.Increment(ref _screenVersion);
            _incomingWidth = w;
            _incomingHeight = h;
            Action resize = () =>
            {
                if (_isClosing || version != _screenVersion)
                    return;
                _remoteWidth = w;
                _remoteHeight = h;
                _canvas = null;
                RemoteImage.Source = null;
            };
            if (Dispatcher.CheckAccess())
                resize();
            else
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, resize);
            FrameDiagnostics.RecordEvent($"控制端收到分辨率 {w}x{h}");
        }

        private void HandleTileEnd()
        {
            // 每个区域解码后直接合成，无需等待结束标记。
        }

        #endregion

        #region 统计栏

        private void ShowStatsBar()
        {
            if (_isClosing)
                return;
            StatsBar.Visibility = Visibility.Visible;
            StatsHandle.Visibility = Visibility.Collapsed;
            _hideStatsTimer.Stop();
            if (!_statsBarPinned)
                _hideStatsTimer.Start();
        }

        private void HideStatsBar(object sender, EventArgs e)
        {
            if (_statsBarPinned || StatsBar.IsMouseOver)
                return;
            _hideStatsTimer.Stop();
            StatsBar.Visibility = Visibility.Collapsed;
            StatsHandle.Visibility = Visibility.Visible;
        }

        private void OnPinClick(object sender, RoutedEventArgs e)
        {
            ToggleStatsPin();
        }

        private void ToggleStatsPin()
        {
            _statsBarPinned = !_statsBarPinned;
            BtnPin.Content = _statsBarPinned ? "\uE77A" : "\uE718";
            BtnPin.ToolTip = _statsBarPinned ? "取消固定  F12" : "固定工具栏  F12";
            FrameCounts.Visibility = _statsBarPinned ? Visibility.Visible : Visibility.Collapsed;
            ShowStatsBar();
        }

        private void UpdateStats(object sender, EventArgs e)
        {
            // 两端同时发起连接或通过主机名连接时，弹窗里的地址检查可能早于入站会话。
            var app = Application.Current as App;
            if (_isConnected && !_isClosing && app != null && _targetPort == App.DefaultPort)
            {
                var warning = App.GetReverseConnectionWarning(_client.RemoteAddress, app.CurrentClientAddress);
                if (warning != null)
                {
                    FrameDiagnostics.RecordEvent("检测到桌面循环，已关闭反向查看窗口");
                    Close();
                    MessageBox.Show(app.MainWindow, warning, "防止画面循环", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            // 断开后窗口可能长期保留；等解码线程完成最后一帧，再释放画布及像素数组。
            long disconnectedAt = Interlocked.Read(ref _disconnectedAt);
            if (disconnectedAt != 0 && !_isConnected &&
                System.Diagnostics.Stopwatch.GetTimestamp() - disconnectedAt >= 30L * System.Diagnostics.Stopwatch.Frequency)
            {
                lock (_pendingFrameLock)
                {
                    if (_isDecodingFrame)
                        return;
                    _decodedPixels = null;
                }
                RemoteImage.Source = null;
                _canvas = null;
                Interlocked.Exchange(ref _disconnectedAt, 0);
                _statsTimer.Stop();
            }

            var elapsedTicks = _latencyWatch.ElapsedTicks - _statsWindowStartTicks;
            var elapsedSeconds = (double)elapsedTicks / System.Diagnostics.Stopwatch.Frequency;
            if (elapsedSeconds <= 0) return;

            var displayedFrames = Interlocked.Exchange(ref _displayedFrameCount, 0);
            var receivedBytes = Interlocked.Exchange(ref _bytesReceived, 0);

            int fps = (int)Math.Round(displayedFrames / elapsedSeconds);
            double kbps = receivedBytes / elapsedSeconds / 1024.0;

            StatsFps.Text = $"{fps} FPS";
            StatsBandwidth.Text = kbps >= 1024 ? $"{kbps / 1024:F1} MB/s" : $"{kbps:F0} KB/s";
            StatsLatency.Text = $"{_roundTripMilliseconds} ms";
            StatsResolution.Text = $"{_remoteWidth} × {_remoteHeight}";
            FrameCounts.Text = $"收图 {Interlocked.Read(ref _receivedImageCount)}    显示 {Interlocked.Read(ref _totalDisplayed)}";

            _statsWindowStartTicks = _latencyWatch.ElapsedTicks;
        }

        #endregion

        #region 剪贴板同步

        private volatile ClipboardWorker _clipboard;

        private long GetClipboardSession()
        {
            if (_isClosing || !_isConnected || _client == null)
                return 0;
            return (_client.Permissions & SessionPermissions.SyncClipboard) != 0 ? 1 : 0;
        }

        #endregion

        #region 文件传输

        private sealed class FileTransferItem
        {
            public string FilePath { get; set; }
            public string RelativePath { get; set; }
            public bool IsFolderFile { get; set; }
        }

        private enum FileReplyKind
        {
            None,
            Accepted,
            Rejected,
            Completed,
            Failed,
            TimedOut
        }

        private const int MaxQueuedPaths = 256;
        private readonly BlockingCollection<string[]> _fileQueue = new BlockingCollection<string[]>(MaxQueuedPaths);
        private int _queuedPaths;
        private readonly CancellationTokenSource _fileTransferCancellation =
            new CancellationTokenSource();
        private int _activeTransferId = -1;
        private int _nextTransferId;
        private string _pendingStatus;
        private int _statusPosted;
        private const int FileChunkBytes = 64 * 1024;
        private const int FileBytesPerSecond = 16 * 1024 * 1024;
        private readonly byte[] _fileBuffer = new byte[FileChunkBytes];
        private readonly object _fileReplyLock = new object();
        private Thread _fileTransferThread;
        private readonly object _fileLifetime = new object();
        private bool _fileWorkerExited;
        private bool _fileStopRequested;
        private FileReplyKind _fileReplyKind;
        private string _fileReplyMessage;

        private bool CanReceiveFiles()
        {
            return _isConnected && _client != null &&
                   (_client.Permissions & SessionPermissions.ReceiveFiles) != 0;
        }

        private void OnSendFile(object sender, RoutedEventArgs e)
        {
            if (!_isConnected)
            {
                MessageBox.Show("未连接", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!CanReceiveFiles())
            {
                MessageBox.Show("被控端未授权接收文件。", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 支持选择文件和文件夹
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要发送的文件",
                Multiselect = true
            };

            if (dialog.ShowDialog() == true)
                QueueFileBatch(dialog.FileNames);
        }

        private sealed class FileBatch
        {
            public int Completed;
            public int Failed;
            public int Uncertain;
            public int Unsent;
            public bool HasUnscannedFolders;
            public string StopReason;

            public void RecordReply(FileReplyKind reply, string message)
            {
                if (reply == FileReplyKind.Completed)
                {
                    Completed++;
                    return;
                }

                if (reply == FileReplyKind.TimedOut)
                    Uncertain++;
                else
                    Failed++;

                // 兼容旧端的文本拒绝回执。单个路径无效不影响其他文件。
                if (reply != FileReplyKind.Rejected || message.Contains("忙") ||
                    message.Contains("超时") || message.Contains("已有文件传输"))
                    StopReason = message;
            }
        }

        private void QueueFileBatch(string[] paths)
        {
            if (_isClosing || !_isConnected || paths.Length == 0)
                return;
            lock (_fileLifetime)
            {
                if (_fileStopRequested || _fileWorkerExited)
                    return;
                // 以一次选择或拖放为一批。仍按路径数限流，避免一批超出原有容量。
                if (paths.Length > MaxQueuedPaths - _queuedPaths || !_fileQueue.TryAdd(paths))
                {
                    SetFileStatus($"文件队列容量不足，本批 {paths.Length} 项未加入");
                    return;
                }
                _queuedPaths += paths.Length;
                SetFileStatus($"本批已排队 {paths.Length} 项");
            }
        }

        private void SendBatch(string[] paths)
        {
            var batch = new FileBatch();
            bool isBatch = paths.Length > 1;
            foreach (string path in paths)
            {
                if (batch.StopReason != null || !_isConnected || _isClosing)
                {
                    batch.Unsent++;
                    continue;
                }

                if (Directory.Exists(path))
                {
                    isBatch = true;
                    SendFolder(path, batch);
                }
                else
                {
                    TransferFile(new FileTransferItem { FilePath = path, RelativePath = Path.GetFileName(path) }, batch);
                }
            }

            if (!isBatch)
                return;
            string summary = $"成功 {batch.Completed}，失败 {batch.Failed}，结果不确定 {batch.Uncertain}，未发送 {batch.Unsent} 项";
            if (batch.HasUnscannedFolders)
                summary += "（另有目录未遍历完）";
            if (batch.StopReason != null)
                summary += "，已停止本批：" + batch.StopReason;
            SetFileStatus(summary);
        }

        private void FileTransferLoop()
        {
            try
            {
                foreach (var paths in _fileQueue.GetConsumingEnumerable(
                    _fileTransferCancellation.Token))
                {
                    if (_fileTransferCancellation.IsCancellationRequested)
                        break;

                    if (!_isConnected)
                        break;
                    lock (_fileLifetime)
                        _queuedPaths -= paths.Length;
                    SendBatch(paths);
                }
            }
            catch (OperationCanceledException) when (_fileTransferCancellation.IsCancellationRequested)
            {
                // 正常断线或关窗取消。
            }
            catch (Exception ex)
            {
                FrameDiagnostics.RecordEvent("文件队列异常：" + ex.Message);
                SetFileStatus("文件队列已停止，请重新连接");
            }
            finally
            {
                lock (_fileLifetime)
                {
                    _fileWorkerExited = true;
                    if (_fileStopRequested)
                    {
                        _fileQueue.Dispose();
                        _fileTransferCancellation.Dispose();
                    }
                }
            }
        }

        private void TransferFile(FileTransferItem item, FileBatch batch)
        {
            var requestAccepted = false;
            var endSent = false;

            try
            {
                if (!_isConnected)
                {
                    batch.Unsent++;
                    batch.StopReason = "连接已断开";
                    SetFileStatus($"发送失败: {item.RelativePath}（连接已断开）");
                    return;
                }

                var fileInfo = new FileInfo(item.FilePath);
                var pathBytes = System.Text.Encoding.UTF8.GetBytes(item.RelativePath);
                var requestPayload = new byte[9 + pathBytes.Length];
                Buffer.BlockCopy(BitConverter.GetBytes(fileInfo.Length), 0, requestPayload, 0, 8);
                requestPayload[8] = item.IsFolderFile ? (byte)1 : (byte)0;
                Buffer.BlockCopy(pathBytes, 0, requestPayload, 9, pathBytes.Length);

                int id = _client.SupportsFileIds ? ++_nextTransferId : 0;
                Volatile.Write(ref _activeTransferId, id);
                ResetFileReply();
                SetFileStatus($"请求发送: {item.RelativePath} ({FormatSize(fileInfo.Length)})");
                _client?.Send(ProtocolFrame.ForFile(FrameType.FileRequest, id, requestPayload));

                string replyMessage;
                var reply = WaitForFileReply(false, 15000, out replyMessage);
                if (reply != FileReplyKind.Accepted)
                {
                    batch.RecordReply(reply, ReplyText(reply, replyMessage));
                    SetFileStatus($"发送失败: {item.RelativePath}（{ReplyText(reply, replyMessage)}）");
                    return;
                }

                requestAccepted = true;
                SetFileStatus($"发送: {item.RelativePath} 0%");

                var pace = System.Diagnostics.Stopwatch.StartNew();
                long lastProgress = 0;
                long totalSent = 0;
                var buffer = _fileBuffer;
                var sequence = 0;

                using (var stream = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, FileChunkBytes, FileOptions.SequentialScan))
                {
                    while (true)
                    {
                        _fileTransferCancellation.Token.ThrowIfCancellationRequested();
                        if (!_isConnected)
                            throw new IOException("连接已断开");

                        var read = stream.Read(buffer, 0, buffer.Length);
                        if (read <= 0)
                            break;

                        var payload = new byte[4 + read];
                        Buffer.BlockCopy(BitConverter.GetBytes(sequence++), 0, payload, 0, 4);
                        Buffer.BlockCopy(buffer, 0, payload, 4, read);
                        _client?.Send(ProtocolFrame.ForFile(FrameType.FileData, id, payload));
                        totalSent += read;

                        // 每个小块之间给交互命令留出发送机会。限速等待可随关窗立即取消。
                        long delay = totalSent * 1000 / FileBytesPerSecond - pace.ElapsedMilliseconds;
                        if (delay > 0 && _fileTransferCancellation.Token.WaitHandle.WaitOne((int)delay))
                            _fileTransferCancellation.Token.ThrowIfCancellationRequested();
                        if (pace.ElapsedMilliseconds - lastProgress >= 150)
                        {
                            lastProgress = pace.ElapsedMilliseconds;
                            long progress = totalSent * 100 / Math.Max(1, fileInfo.Length);
                            SetFileStatus($"发送: {item.RelativePath} {progress}%");
                        }

                        FileReplyKind currentReply;
                        lock (_fileReplyLock)
                            currentReply = _fileReplyKind;
                        if (currentReply == FileReplyKind.Failed ||
                            currentReply == FileReplyKind.Rejected)
                            break;
                    }
                }

                _client?.Send(ProtocolFrame.ForFile(FrameType.FileEnd, id, Array.Empty<byte>()));
                endSent = true;

                reply = WaitForFileReply(true, 30000, out replyMessage);
                batch.RecordReply(reply, ReplyText(reply, replyMessage));
                if (reply == FileReplyKind.Completed)
                {
                    SetFileStatus(string.IsNullOrWhiteSpace(replyMessage)
                        ? $"发送完成: {item.RelativePath}"
                        : replyMessage);
                }
                else
                {
                    SetFileStatus($"发送失败: {item.RelativePath}（{ReplyText(reply, replyMessage)}）");
                }
            }
            catch (OperationCanceledException) when (_fileTransferCancellation.IsCancellationRequested)
            {
                batch.Uncertain++;
                batch.StopReason = "发送已取消";
            }
            catch (Exception ex)
            {
                if (requestAccepted)
                {
                    batch.Uncertain++;
                    batch.StopReason = ex.Message;
                }
                else
                    batch.Failed++;
                SetFileStatus($"发送失败: {item.RelativePath}（{ex.Message}）");
            }
            finally
            {
                // 本地读取失败时不能把半截内容标成结束，也不能把清理回执留给下一笔。
                if (requestAccepted && !endSent && _isConnected && !_isClosing)
                    _client.EndUncertainTransfer();
                Volatile.Write(ref _activeTransferId, -1);
            }
        }

        private void ResetFileReply()
        {
            lock (_fileReplyLock)
            {
                _fileReplyKind = FileReplyKind.None;
                _fileReplyMessage = null;
            }
        }

        private void SetFileReply(FileReplyKind kind, string message)
        {
            lock (_fileReplyLock)
            {
                _fileReplyKind = kind;
                _fileReplyMessage = message;
                Monitor.PulseAll(_fileReplyLock);
            }
        }

        private FileReplyKind WaitForFileReply(bool waitForCompletion, int timeoutMilliseconds,
            out string message)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            while (!_fileTransferCancellation.IsCancellationRequested)
            {
                FileReplyKind kind;
                lock (_fileReplyLock)
                {
                    kind = _fileReplyKind;
                    message = _fileReplyMessage;
                }

                if (waitForCompletion)
                {
                    if (kind == FileReplyKind.Completed || kind == FileReplyKind.Failed ||
                        kind == FileReplyKind.Rejected)
                        return kind;
                }
                else if (kind == FileReplyKind.Accepted || kind == FileReplyKind.Rejected ||
                    kind == FileReplyKind.Failed)
                {
                    return kind;
                }

                var remaining = timeoutMilliseconds - (int)stopwatch.ElapsedMilliseconds;
                if (remaining <= 0)
                    break;
                lock (_fileReplyLock)
                {
                    if (_fileReplyKind == kind)
                        Monitor.Wait(_fileReplyLock, Math.Min(remaining, 250));
                }
            }

            // 超时不能证明对方没有接收或落盘，尤其旧协议没有编号。停止后续任务，禁止自动重发。
            Volatile.Write(ref _activeTransferId, -1);
            if (!_isClosing && _isConnected)
                _client.EndUncertainTransfer();
            message = _fileTransferCancellation.IsCancellationRequested
                ? "传输已取消"
                : "等待服务端响应超时，结果不确定，请核对对端文件";
            return FileReplyKind.TimedOut;
        }

        private static string ReplyText(FileReplyKind kind, string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                return message;
            if (kind == FileReplyKind.Rejected)
                return "服务端拒绝接收";
            if (kind == FileReplyKind.TimedOut)
                return "等待服务端响应超时";
            return "服务端未确认保存成功";
        }

        private static string DecodeMessage(byte[] payload, string fallback)
        {
            if (payload == null || payload.Length == 0)
                return fallback;
            try
            {
                var message = System.Text.Encoding.UTF8.GetString(payload);
                return string.IsNullOrWhiteSpace(message) ? fallback : message;
            }
            catch (Exception ex)
            {
                FrameDiagnostics.RecordEvent("读取文件回复失败：" + ex.Message);
                return fallback;
            }
        }

        private void SetFileStatus(string text)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;
            Interlocked.Exchange(ref _pendingStatus, text);
            if (Interlocked.Exchange(ref _statusPosted, 1) != 0)
                return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref _statusPosted, 0);
                FileStatusText.Text = _pendingStatus;
                FileStatusText.Visibility = Visibility.Visible;
                ShowStatsBar();
            }));
        }

        private void SendFolder(string folderPath, FileBatch batch)
        {
            var folderName = Path.GetFileName(folderPath);
            if (string.IsNullOrEmpty(folderName)) folderName = "files";

            // 每次只枚举一个目录，文件直接由当前后台线程发送，不往自身队列塞任务。
            var directories = new Stack<string>();
            directories.Push(folderPath);
            while (directories.Count > 0 && _isConnected && !_isClosing)
            {
                string current = directories.Pop();
                try
                {
                    foreach (string path in Directory.EnumerateFileSystemEntries(current))
                    {
                        if (!_isConnected || _isClosing)
                        {
                            batch.HasUnscannedFolders = true;
                            return;
                        }
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            directories.Push(path);
                            continue;
                        }
                        TransferFile(new FileTransferItem
                        {
                            FilePath = path,
                            RelativePath = Path.Combine(folderName, path.Substring(folderPath.Length).TrimStart('\\')),
                            IsFolderFile = true
                        }, batch);
                        if (batch.StopReason != null)
                        {
                            // 不为计数重新扫描可能已离线的目录。
                            batch.HasUnscannedFolders = true;
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    FrameDiagnostics.RecordEvent("目录枚举失败：" + ex.Message);
                    batch.Failed++;
                    batch.HasUnscannedFolders = true;
                    SetFileStatus("无法完整读取目录：" + current);
                }
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024} KB";
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

        #endregion

        #region 全屏切换按钮

        private void OnToggleFullscreen(object sender, RoutedEventArgs e)
        {
            ToggleFullscreen();
        }

        #endregion

        #region 鼠标事件捕获

        /// <summary>
        /// 被控端是否授予了键鼠控制权。未收到 SessionInfo（含仅查看）时一律不发送输入。
        /// </summary>
        private bool CanControlInput()
        {
            if (!_isConnected || _client == null)
                return false;

            var permissions = _client.Permissions;
            return (permissions & SessionPermissions.ControlInput) != 0;
        }

        /// <summary>被控端拒绝注入输入时给用户一次明确提示，而不是静默失败。</summary>
        private void NotifyReadOnlySession()
        {
            if (_hasWarnedReadOnly)
                return;

            _hasWarnedReadOnly = true;
            PostStatus("被控端当前只允许查看，键鼠输入未生效");
        }

        private bool _remoteLeftDown;
        private bool _remoteRightDown;

        private bool TrySendPointer(MouseEventArgs e)
        {
            bool dragging = _remoteLeftDown || _remoteRightDown;
            if (!CanControlInput() || _canvas == null || (!dragging && StatsBar.IsMouseOver))
                return false;

            var position = e.GetPosition(RemoteImage);
            if (!TryMapPointer(position, RemoteImage.RenderSize, _remoteWidth, _remoteHeight,
                dragging, out float x, out float y))
                return false;
            _client.QueueCommand(ProtocolFrame.CreateMouseMove(x, y));
            return true;
        }

        // Uniform 缩放下先去除黑边，再按实际像素映射。只有拖动越界时才吸附到画面边缘。
        private static bool TryMapPointer(Point position, Size view, int width, int height,
            bool dragging, out float x, out float y)
        {
            x = y = 0;
            if (width <= 0 || height <= 0 || view.Width <= 0 || view.Height <= 0)
                return false;

            double scale = Math.Min(view.Width / width, view.Height / height);
            double pixelX = (position.X - (view.Width - width * scale) / 2) / scale;
            double pixelY = (position.Y - (view.Height - height * scale) / 2) / scale;
            if (!dragging && (pixelX < 0 || pixelY < 0 || pixelX >= width || pixelY >= height))
                return false;

            x = (float)Math.Min(1, Math.Max(0, pixelX / Math.Max(1, width - 1)));
            y = (float)Math.Min(1, Math.Max(0, pixelY / Math.Max(1, height - 1)));
            return true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_remoteLeftDown && !_remoteRightDown && StatsBar.Visibility != Visibility.Visible)
            {
                var position = e.GetPosition(this);
                if (position.X >= 20 && position.X <= 102 && position.Y <= 9)
                    ShowStatsBar();
            }
            TrySendPointer(e);
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_isConnected || StatsBar.IsMouseOver ||
                (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Right))
                return;
            if (!CanControlInput())
            {
                NotifyReadOnlySession();
                return;
            }

            // 快速移动后点击时，先补发当前位置，再发送按钮，不能沿用上一条移动消息的坐标。
            if (!TrySendPointer(e) || (!RemoteImage.IsMouseCaptured && !RemoteImage.CaptureMouse()))
                return;

            if (!RemoteImage.IsKeyboardFocused)
                RemoteImage.Focus();

            bool left = e.ChangedButton == MouseButton.Left;
            if (left)
                _remoteLeftDown = true;
            else
                _remoteRightDown = true;
            var type = left ? FrameType.MouseLeftDown : FrameType.MouseRightDown;
            _client.QueueCommand(new ProtocolFrame(type, Array.Empty<byte>()));
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            bool left = e.ChangedButton == MouseButton.Left && _remoteLeftDown;
            bool right = e.ChangedButton == MouseButton.Right && _remoteRightDown;
            if (!left && !right)
                return;

            TrySendPointer(e);
            ReleaseRemoteButtons(left, right);
        }

        private void ReleaseRemoteButtons(bool left = true, bool right = true)
        {
            // 拖出窗口、切换应用或丢失捕获时仍要补发松开，授权变化不能留下按下状态。
            if (left && _remoteLeftDown)
            {
                _remoteLeftDown = false;
                _client?.QueueCommand(new ProtocolFrame(FrameType.MouseLeftUp, Array.Empty<byte>()));
            }
            if (right && _remoteRightDown)
            {
                _remoteRightDown = false;
                _client?.QueueCommand(new ProtocolFrame(FrameType.MouseRightUp, Array.Empty<byte>()));
            }
            if (!_remoteLeftDown && !_remoteRightDown && RemoteImage.IsMouseCaptured)
                RemoteImage.ReleaseMouseCapture();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (TrySendPointer(e))
                _client.QueueCommand(ProtocolFrame.CreateMouseWheel(e.Delta));
        }

        #endregion

        #region 键盘事件

        private static Key GetInputKey(KeyEventArgs e)
        {
            // WPF 对 Alt 组合键、输入法和死键使用占位值，必须先取回实际按键。
            switch (e.Key)
            {
                case Key.System: return e.SystemKey;
                case Key.ImeProcessed: return e.ImeProcessedKey;
                case Key.DeadCharProcessed: return e.DeadCharProcessedKey;
                default: return e.Key;
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key key = GetInputKey(e);
            // Alt+F4 仍由本地窗口处理，不能意外关闭对端正在编辑的程序。
            if (key == Key.F4 && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
                return;
            if (key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (key == Key.F11 || key == Key.F12)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    if (key == Key.F11)
                        ToggleFullscreen();
                    else
                        ToggleStatsPin();
                }
                return;
            }

            if (key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                    OnSendFile(null, null);
                return;
            }

            if (!_isConnected)
                return;
            if (!CanControlInput())
            {
                NotifyReadOnlySession();
                return;
            }

            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk <= 0 || vk >= _pressedRemoteKeys.Length)
                return;

            // 在本地控件处理 Tab、空格等按键之前转发。长按产生的重复按下正常保留。
            e.Handled = true;
            _pressedRemoteKeys[vk] = true;
            _client.QueueCommand(ProtocolFrame.CreateKeyEvent(FrameType.KeyDown, vk));
        }

        private void OnPreviewKeyUp(object sender, KeyEventArgs e)
        {
            int vk = KeyInterop.VirtualKeyFromKey(GetInputKey(e));
            if (vk <= 0 || vk >= _pressedRemoteKeys.Length || !_pressedRemoteKeys[vk])
                return;

            e.Handled = true;
            _pressedRemoteKeys[vk] = false;
            _client?.QueueCommand(ProtocolFrame.CreateKeyEvent(FrameType.KeyUp, vk));
        }

        private void ReleaseRemoteKeys()
        {
            for (int vk = 1; vk < _pressedRemoteKeys.Length; vk++)
            {
                if (!_pressedRemoteKeys[vk])
                    continue;
                _pressedRemoteKeys[vk] = false;
                if (_isConnected)
                    _client?.QueueCommand(ProtocolFrame.CreateKeyEvent(FrameType.KeyUp, vk));
            }
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Copy;
            else
                e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (!_isConnected) return;
            if (!CanReceiveFiles())
            {
                PostStatus("被控端未授权接收文件");
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files != null && files.Length > 0)
                {
                    QueueFileBatch(files);
                }
            }
        }

        #endregion

        private bool StartSessionWorkers()
        {
            lock (_fileLifetime)
            {
                // Connect 返回前接收线程就可能报告断线。停止后的窗口不能重新拉起线程。
                if (_fileStopRequested || _isClosing || !_client.IsConnected)
                    return false;
                if (_fileTransferThread != null)
                    return true;

                _clipboard = new ClipboardWorker(GetClipboardSession,
                    (session, bytes) => _client?.QueueCommand(new ProtocolFrame(FrameType.ClipboardText, bytes)));
                var thread = new Thread(FileTransferLoop) { IsBackground = true, Name = "FileTransferQueue" };
                thread.Start();
                _fileTransferThread = thread;
                _isConnected = true;
                return true;
            }
        }

        private void StopSessionWorkers()
        {
            ClipboardWorker clipboard;
            lock (_fileLifetime)
            {
                if (_fileStopRequested)
                    return;
                _fileStopRequested = true;
                _isConnected = false;
                clipboard = _clipboard;
                _clipboard = null;
                _fileTransferCancellation.Cancel();
                _fileQueue.CompleteAdding();
                // 仍在读文件时由文件线程退出后释放，避免取消与 Dispose 并发。
                if (_fileTransferThread == null || _fileWorkerExited)
                {
                    _fileQueue.Dispose();
                    _fileTransferCancellation.Dispose();
                }
            }
            SetFileReply(FileReplyKind.Failed, _isClosing ? "窗口已关闭" : "连接已断开");
            clipboard?.Dispose();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            _isClosing = true;
            StopSessionWorkers();
            lock (_pendingFrameLock)
            {
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
            }

            _statsTimer?.Stop();
            if (_statsTimer != null)
                _statsTimer.Tick -= UpdateStats;
            _hideStatsTimer?.Stop();
            _latencyWatch.Stop();

            if (_client != null)
            {
                _client.FrameReceived -= OnFrameReceived;
                _client.Disconnected -= OnDisconnected;
                _client.Dispose();
            }

            if (_fileTransferThread != null && !_fileTransferThread.Join(500))
                FrameDiagnostics.RecordEvent("文件线程仍在退出，延后释放队列");
        }
    }
}
