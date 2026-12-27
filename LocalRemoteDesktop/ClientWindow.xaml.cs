using System;
using System.Collections.Concurrent;
using System.IO;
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
        private bool _isConnected;
        private bool _isFullscreen = true;
        private System.Windows.Forms.Screen _screen;
        private int _remoteWidth, _remoteHeight; // 远程桌面分辨率
        private bool _statsBarPinned; // F12 固定显示
        private readonly string _targetHost;
        private readonly int _targetPort;
        private volatile bool _isClosing;
        private bool _hasWarnedReadOnly;

        // 帧率统计
        private long _displayedFrameCount;   // 只计真正显示出来的画面
        private long _receivedImageCount;
        private long _totalDisplayed;
        private long _bytesReceived;
        private long _statsWindowStartTicks; // Stopwatch ticks，避免 DateTime 时钟跳变
        private System.Windows.Threading.DispatcherTimer _statsTimer;
        private System.Windows.Threading.DispatcherTimer _hideStatsTimer;
        private System.Windows.Threading.DispatcherTimer _heartbeatTimer;
        private System.Diagnostics.Stopwatch _latencyWatch = new System.Diagnostics.Stopwatch();
        private long _roundTripMilliseconds;
        private long _lastHeartbeatSentAt; // 上次心跳发送时 Stopwatch ticks

        // 解码：整屏可替换待处理画面，增量必须按顺序合成
        private readonly object _pendingFrameLock = new object();
        private TileFrame _pendingFrame;
        private System.Windows.Media.Imaging.WriteableBitmap _canvas;
        private bool _isDecodingFrame;
        private byte[] _decodedPixels;
        private volatile bool _hasReceivedFrame;
        private int _hasReportedFrameError;
        private int _screenVersion;
        private int _needsFullFrame;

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
            BtnToggleFullscreen.Content = "⛶ 窗口化";

            // 帧率统计定时器（每 500ms 刷新）
            _statsTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _statsTimer.Tick += UpdateStats;
            _statsTimer.Start();

            // 鼠标移入 StatsBar 区域时显示
            MouseMove += (s, e) =>
            {
                var pos = e.GetPosition(this);
                if (pos.Y < 40)
                    ShowStatsBar();
            };

            // 心跳定时器：每 2 秒发一次，测量往返延迟（RTT）
            _latencyWatch.Start();
            _statsWindowStartTicks = _latencyWatch.ElapsedTicks;
            _heartbeatTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _heartbeatTimer.Tick += (s, e) =>
            {
                if (_isConnected)
                {
                    // 补图失败时随心跳重试，避免连续坏帧引起请求风暴。
                    if (Volatile.Read(ref _needsFullFrame) != 0)
                        _client?.QueueCommand(new ProtocolFrame(FrameType.RequestFullFrame, Array.Empty<byte>()));

                    _lastHeartbeatSentAt = _latencyWatch.ElapsedTicks;
                    // payload: 8 字节 Stopwatch ticks
                    var ts = BitConverter.GetBytes(_lastHeartbeatSentAt);
                    _client?.QueueCommand(new ProtocolFrame(FrameType.Heartbeat, ts));
                }
            };
            _heartbeatTimer.Start();

            _fileTransferThread = new Thread(FileTransferLoop)
            {
                IsBackground = true,
                Name = "FileTransferQueue"
            };
            _fileTransferThread.Start();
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
            StatsBar.Visibility = Visibility.Visible;
            BtnToggleFullscreen.Content = "⛶ 窗口化";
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
            StatsBar.Visibility = Visibility.Visible;
            BtnToggleFullscreen.Content = "⛶ 全屏";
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
            Focus();
            ThreadPool.QueueUserWorkItem(_ => ConnectToServer());
        }

        private void ConnectToServer()
        {
            try
            {
                FrameDiagnostics.RecordEvent($"控制端 {App.DisplayVersion} 开始连接");
                _client = new RemoteClient();
                _client.FrameReceived += OnFrameReceived;
                _client.Disconnected += OnDisconnected;

                if (_client.Connect(_targetHost, _targetPort))
                {
                    if (_isClosing)
                    {
                        _client.Dispose();
                        return;
                    }

                    _isConnected = _client.IsConnected;
                    if (!_isConnected)
                        return;
                    Dispatcher.Invoke(() =>
                    {
                        // 接收线程可能已经显示了首帧或报告了解码错误。
                        if (!_isConnected || _hasReceivedFrame || Volatile.Read(ref _hasReportedFrameError) != 0)
                            return;

                        StatusText.Text = "已连接 — 正在接收画面";
                        StatusText.Visibility = Visibility.Visible;
                    });

                    // 启动剪贴板同步（每 500ms 检测一次）
                    StartClipboardSync();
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
            Interlocked.Add(ref _bytesReceived, frame.Payload?.Length ?? 0);

            switch (frame.Type)
            {
                case FrameType.ScreenInfo:
                    HandleScreenInfo(frame);
                    break;

                case FrameType.TileImage:
                    if (Interlocked.Increment(ref _receivedImageCount) == 1)
                        FrameDiagnostics.RecordEvent($"控制端收到首个图像包，{frame.Payload.Length} 字节");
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
                        long rttTicks = _latencyWatch.ElapsedTicks - sentTicks;
                        if (rttTicks < 0)
                            break;
                        _roundTripMilliseconds = rttTicks * 1000 / System.Diagnostics.Stopwatch.Frequency;
                    }
                    break;

                case FrameType.ClipboardText:
                    ReceiveClipboard(frame);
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
            if (_isClosing)
                return;

            var payload = frame.Payload;
            bool isFullFrame = true;
            TileFrame pending;
            if (HasJpegHeader(payload, 0))
            {
                pending = new TileFrame(_screenVersion, 0, 0, _remoteWidth, _remoteHeight, payload);
            }
            else if (HasJpegHeader(payload, ProtocolFrame.TileHeaderSize))
            {
                var tile = ProtocolFrame.ParseTile(payload);
                if (tile.w <= 0 || tile.h <= 0)
                {
                    ReportFirstFrameError("画面区域尺寸无效");
                    return;
                }

                isFullFrame = tile.x == 0 && tile.y == 0 && tile.w == _remoteWidth && tile.h == _remoteHeight;
                pending = new TileFrame(_screenVersion, tile.x, tile.y, tile.w, tile.h, tile.jpeg);
            }
            else
            {
                ReportFirstFrameError("无法识别画面格式，请检查两端版本");
                return;
            }

            lock (_pendingFrameLock)
            {
                // 局部更新必须有完整底图，不能让随后到达的小块覆盖尚未解码的首帧。
                while (!isFullFrame && _pendingFrame != null && !_isClosing)
                    Monitor.Wait(_pendingFrameLock, 100);

                if (_isClosing)
                    return;

                _pendingFrame = pending;
                if (_isDecodingFrame)
                    return;
                _isDecodingFrame = true;
            }

            ThreadPool.QueueUserWorkItem(_ => DecodePendingFrames());
        }

        private static bool HasJpegHeader(byte[] payload, int offset)
        {
            // JPEG 以 SOI (FF D8) 开始，后面紧跟下一个标记的 FF。
            return payload != null && payload.Length >= offset + 3 &&
                payload[offset] == 0xFF && payload[offset + 1] == 0xD8 && payload[offset + 2] == 0xFF;
        }

        private void ReportFirstFrameError(string message)
        {
            if (Interlocked.Exchange(ref _needsFullFrame, 1) == 0)
                _client?.QueueCommand(new ProtocolFrame(FrameType.RequestFullFrame, Array.Empty<byte>()));

            // 连续坏帧只提示一次，仍继续接收，首张有效画面会自动隐藏提示。
            if (Interlocked.Exchange(ref _hasReportedFrameError, 1) != 0)
                return;
            FrameDiagnostics.RecordEvent($"控制端 {message}");
            if (!_hasReceivedFrame)
                PostStatus(message);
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
                    if (!_isClosing && pending.Version == Volatile.Read(ref _screenVersion))
                        ReportFirstFrameError($"画面处理失败：{ex.Message}");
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
            }

            public int Version { get; }
            public int Width { get; }
            public int Height { get; }
            public int X { get; }
            public int Y { get; }
            public byte[] Jpeg { get; }
        }

        private void DecodeAndDisplay(TileFrame tile)
        {
            int width, height;
            using (var stream = new MemoryStream(tile.Jpeg, false))
            {
                var decoder = new System.Windows.Media.Imaging.JpegBitmapDecoder(
                    stream, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                System.Windows.Media.Imaging.BitmapSource bitmap = decoder.Frames[0];
                if (bitmap.Format != System.Windows.Media.PixelFormats.Bgr32)
                {
                    bitmap = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                        bitmap, System.Windows.Media.PixelFormats.Bgr32, null, 0);
                }

                width = bitmap.PixelWidth;
                height = bitmap.PixelHeight;
                if (tile.Width > 0 && (tile.Width != width || tile.Height != height))
                    throw new InvalidDataException("JPEG 尺寸与画面头不一致");
                // 在解码线程上完成像素转换。跨线程只交付普通字节，避免 WPF 延迟解码占用 UI。
                int length = checked(width * height * 4);
                if (_decodedPixels == null || _decodedPixels.Length < length)
                    _decodedPixels = new byte[length];
                bitmap.CopyPixels(_decodedPixels, width * 4, 0);
            }

            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            if (!_hasReceivedFrame)
            {
                FrameDiagnostics.RecordEvent($"控制端首帧解码 {width}x{height}，JPEG {tile.Jpeg.Length} 字节，" +
                    FrameDiagnostics.DescribePixels(_decodedPixels, width, height));
            }

            // 一次只提交一帧。写入完成后才复用缓冲区，UI 忙时不积压整屏图像。
            Dispatcher.Invoke(() => DisplayPixels(tile, width, height),
                System.Windows.Threading.DispatcherPriority.Render);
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
                    _remoteWidth, _remoteHeight, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null);
                RemoteImage.Source = _canvas;
            }

            _canvas.WritePixels(new Int32Rect(0, 0, width, height), _decodedPixels, width * 4, tile.X, tile.Y);
            if (isFullFrame)
            {
                Interlocked.Exchange(ref _needsFullFrame, 0);
                Interlocked.Exchange(ref _hasReportedFrameError, 0);
            }
            Interlocked.Increment(ref _displayedFrameCount);
            Interlocked.Increment(ref _totalDisplayed);
            if (!_hasReceivedFrame)
            {
                _hasReceivedFrame = true;
                StatusText.Visibility = Visibility.Collapsed;
            }
        }

        private void OnDisconnected()
        {
            _isConnected = false;
            Interlocked.Increment(ref _screenVersion);
            lock (_pendingFrameLock)
                _pendingFrame = null;
            FrameDiagnostics.RecordEvent($"控制端断开，收图 {Interlocked.Read(ref _receivedImageCount)}，" +
                $"已显示 {Interlocked.Read(ref _totalDisplayed)}");
            SetFileReply(FileReplyKind.Failed, "连接已断开");
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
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

            if (_isClosing || (w == _remoteWidth && h == _remoteHeight))
                return;

            lock (_pendingFrameLock)
                _pendingFrame = null;

            // 在界面线程串行切换尺寸和画布。返回后接收线程才能给新帧编号。
            Dispatcher.Invoke(() =>
            {
                Interlocked.Increment(ref _screenVersion);
                _remoteWidth = w;
                _remoteHeight = h;
                _canvas = null;
                RemoteImage.Source = null;
            });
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
            if (_statsBarPinned) return;
            StatsBar.Opacity = 1;
            _hideStatsTimer?.Stop();
            _hideStatsTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _hideStatsTimer.Tick += (s, e) =>
            {
                if (!_statsBarPinned)
                    StatsBar.Opacity = 0;
                _hideStatsTimer.Stop();
            };
            _hideStatsTimer.Start();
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

            var elapsedTicks = _latencyWatch.ElapsedTicks - _statsWindowStartTicks;
            var elapsedSeconds = (double)elapsedTicks / System.Diagnostics.Stopwatch.Frequency;
            if (elapsedSeconds <= 0) return;

            var displayedFrames = Interlocked.Exchange(ref _displayedFrameCount, 0);
            var receivedBytes = Interlocked.Exchange(ref _bytesReceived, 0);

            int fps = (int)Math.Round(displayedFrames / elapsedSeconds);
            double kbps = receivedBytes / elapsedSeconds / 1024.0;

            StatsFps.Text = $"FPS: {fps}";
            StatsBandwidth.Text = $"带宽: {kbps:F0} KB/s";
            StatsLatency.Text = $"RTT: {_roundTripMilliseconds}ms";
            StatsResolution.Text = $"{_remoteWidth}x{_remoteHeight}   收图 {Interlocked.Read(ref _receivedImageCount)}" +
                $" / 显示 {Interlocked.Read(ref _totalDisplayed)}";

            _statsWindowStartTicks = _latencyWatch.ElapsedTicks;
        }

        #endregion

        #region 剪贴板同步

        private string _lastClipboardText;
        private System.Windows.Threading.DispatcherTimer _clipboardTimer;

        private void StartClipboardSync()
        {
            _clipboardTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _clipboardTimer.Tick += PollClipboard;
            _clipboardTimer.Start();
        }

        private void PollClipboard(object sender, EventArgs e)
        {
            if (!_isConnected) return;
            // 未授权剪贴板时连本机剪贴板都不读，避免无谓占用。
            if (_client == null ||
                (_client.Permissions & SessionPermissions.SyncClipboard) == 0)
            {
                return;
            }

            try
            {
                string text;
                if (ClipboardHelper.TryGetText(out text))
                {
                    if (!string.IsNullOrEmpty(text) && text != _lastClipboardText)
                    {
                        _lastClipboardText = text;
                        var payload = System.Text.Encoding.UTF8.GetBytes(text);
                        _client?.QueueCommand(new ProtocolFrame(FrameType.ClipboardText, payload));
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"读取剪贴板失败：{ex.Message}");
            }
        }

        private void ReceiveClipboard(ProtocolFrame frame)
        {
            if (_client == null ||
                (_client.Permissions & SessionPermissions.SyncClipboard) == 0)
            {
                return;
            }

            try
            {
                var text = System.Text.Encoding.UTF8.GetString(frame.Payload);
                if (string.IsNullOrEmpty(text) || text == _lastClipboardText)
                    return;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosing || text == _lastClipboardText)
                        return;

                    if (ClipboardHelper.TrySetText(text))
                        _lastClipboardText = text;
                }));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"同步剪贴板失败：{ex.Message}");
            }
        }

        private void StopClipboardSync()
        {
            if (_clipboardTimer != null)
            {
                _clipboardTimer.Stop();
                _clipboardTimer.Tick -= PollClipboard;
            }
            _clipboardTimer = null;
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

        private readonly BlockingCollection<FileTransferItem> _fileQueue =
            new BlockingCollection<FileTransferItem>();
        private readonly CancellationTokenSource _fileTransferCancellation =
            new CancellationTokenSource();
        private readonly AutoResetEvent _fileReplyEvent = new AutoResetEvent(false);
        private readonly object _fileReplyLock = new object();
        private Thread _fileTransferThread;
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
            {
                foreach (var file in dialog.FileNames)
                    QueueFile(file, Path.GetFileName(file), false);
            }
        }

        private void SendFile(string filePath)
        {
            QueueFile(filePath, Path.GetFileName(filePath), false);
        }

        private void QueueFile(string filePath, string relativePath, bool isFolderFile)
        {
            if (_isClosing || !File.Exists(filePath))
                return;

            var item = new FileTransferItem
            {
                FilePath = filePath,
                RelativePath = relativePath,
                IsFolderFile = isFolderFile
            };

            if (_fileQueue.TryAdd(item))
                SetFileStatus($"已排队: {relativePath}（队列 {_fileQueue.Count}）");
        }

        private void FileTransferLoop()
        {
            try
            {
                foreach (var item in _fileQueue.GetConsumingEnumerable(
                    _fileTransferCancellation.Token))
                {
                    if (_fileTransferCancellation.IsCancellationRequested)
                        break;

                    TransferFile(item);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void TransferFile(FileTransferItem item)
        {
            var requestAccepted = false;
            var endSent = false;

            try
            {
                if (!_isConnected)
                {
                    SetFileStatus($"发送失败: {item.RelativePath}（连接已断开）");
                    return;
                }

                var fileInfo = new FileInfo(item.FilePath);
                var pathBytes = System.Text.Encoding.UTF8.GetBytes(item.RelativePath);
                var requestPayload = new byte[9 + pathBytes.Length];
                Buffer.BlockCopy(BitConverter.GetBytes(fileInfo.Length), 0, requestPayload, 0, 8);
                requestPayload[8] = item.IsFolderFile ? (byte)1 : (byte)0;
                Buffer.BlockCopy(pathBytes, 0, requestPayload, 9, pathBytes.Length);

                ResetFileReply();
                SetFileStatus($"请求发送: {item.RelativePath} ({FormatSize(fileInfo.Length)})");
                _client?.Send(new ProtocolFrame(FrameType.FileRequest, requestPayload));

                string replyMessage;
                var reply = WaitForFileReply(false, 15000, out replyMessage);
                if (reply != FileReplyKind.Accepted)
                {
                    SetFileStatus($"发送失败: {item.RelativePath}（{ReplyText(reply, replyMessage)}）");
                    return;
                }

                requestAccepted = true;
                SetFileStatus($"发送: {item.RelativePath} 0%");

                const int chunkSize = 256 * 1024;
                long totalSent = 0;
                var buffer = new byte[chunkSize];
                var sequence = 0;

                using (var stream = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, chunkSize, FileOptions.SequentialScan))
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
                        _client?.Send(new ProtocolFrame(FrameType.FileData, payload));
                        totalSent += read;

                        var progress = fileInfo.Length == 0
                            ? 100
                            : (int)(totalSent * 100 / fileInfo.Length);
                        SetFileStatus($"发送: {item.RelativePath} {progress}%");

                        FileReplyKind currentReply;
                        lock (_fileReplyLock)
                            currentReply = _fileReplyKind;
                        if (currentReply == FileReplyKind.Failed ||
                            currentReply == FileReplyKind.Rejected)
                            break;
                    }
                }

                _client?.Send(new ProtocolFrame(FrameType.FileEnd, Array.Empty<byte>()));
                endSent = true;

                reply = WaitForFileReply(true, 30000, out replyMessage);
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
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SetFileStatus($"发送失败: {item.RelativePath}（{ex.Message}）");
            }
            finally
            {
                // 本地读取中途失败时也发送结束帧，让服务端校验失败并清理临时文件。
                if (requestAccepted && !endSent && _isConnected &&
                    !_fileTransferCancellation.IsCancellationRequested)
                {
                    _client?.Send(new ProtocolFrame(FrameType.FileEnd, Array.Empty<byte>()));
                }
            }
        }

        private void ResetFileReply()
        {
            lock (_fileReplyLock)
            {
                _fileReplyKind = FileReplyKind.None;
                _fileReplyMessage = null;
            }

            while (_fileReplyEvent.WaitOne(0))
            {
            }
        }

        private void SetFileReply(FileReplyKind kind, string message)
        {
            lock (_fileReplyLock)
            {
                _fileReplyKind = kind;
                _fileReplyMessage = message;
            }
            _fileReplyEvent.Set();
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
                _fileReplyEvent.WaitOne(Math.Min(remaining, 250));
            }

            message = _fileTransferCancellation.IsCancellationRequested
                ? "传输已取消"
                : "等待服务端响应超时";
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
            catch
            {
                return fallback;
            }
        }

        private void SetFileStatus(string text)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(() => FileStatusText.Text = text));
        }

        private void SendFolder(string folderPath)
        {
            var folderName = Path.GetFileName(folderPath);
            if (string.IsNullOrEmpty(folderName)) folderName = "files";

            var allFiles = Directory.GetFiles(folderPath, "*.*", SearchOption.AllDirectories);
            foreach (var file in allFiles)
            {
                // 计算相对路径（含文件夹名）
                var relativePath = folderName + "\\" +
                    file.Substring(folderPath.Length).TrimStart('\\', '/');
                QueueFile(file, relativePath, true);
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

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!CanControlInput() || _remoteWidth == 0 || _remoteHeight == 0) return;

            // 获取鼠标相对于 RemoteImage 控件的位置
            var pos = e.GetPosition(RemoteImage);
            double imgW = RemoteImage.ActualWidth;
            double imgH = RemoteImage.ActualHeight;
            if (imgW <= 0 || imgH <= 0) return;

            // 计算 Stretch="Uniform" 下实际画面的矩形区域（处理 letterboxing）
            double scale = Math.Min(imgW / _remoteWidth, imgH / _remoteHeight);
            double drawW = _remoteWidth * scale;
            double drawH = _remoteHeight * scale;
            double offsetX = (imgW - drawW) / 2;
            double offsetY = (imgH - drawH) / 2;

            // 光标在画面内的相对位置
            double relX = (pos.X - offsetX) / drawW;
            double relY = (pos.Y - offsetY) / drawH;

            // 裁剪到 [0, 1]（光标可能在 letterbox 黑边区域外）
            relX = Math.Max(0, Math.Min(1, relX));
            relY = Math.Max(0, Math.Min(1, relY));

            var frame = ProtocolFrame.CreateMouseMove((float)relX, (float)relY);
            _client?.QueueCommand(frame);
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_isConnected) return;
            if (!CanControlInput())
            {
                NotifyReadOnlySession();
                return;
            }

            FrameType type;
            switch (e.ChangedButton)
            {
                case MouseButton.Left: type = FrameType.MouseLeftDown; break;
                case MouseButton.Right: type = FrameType.MouseRightDown; break;
                default: return;
            }
            _client?.QueueCommand(new ProtocolFrame(type, Array.Empty<byte>()));
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            // 松开事件不看授权：授权在按下期间被收回时，仍要把 Up 发出去，避免被控端残留按下状态。
            if (!_isConnected) return;

            FrameType type;
            switch (e.ChangedButton)
            {
                case MouseButton.Left: type = FrameType.MouseLeftUp; break;
                case MouseButton.Right: type = FrameType.MouseRightUp; break;
                default: return;
            }
            _client?.QueueCommand(new ProtocolFrame(type, Array.Empty<byte>()));
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!CanControlInput()) return;

            _client?.QueueCommand(ProtocolFrame.CreateMouseWheel(e.Delta));
        }

        #endregion

        #region 键盘事件

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.F11)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                OnSendFile(null, null);
                e.Handled = true;
            }
            else if (e.Key == Key.F12)
            {
                _statsBarPinned = !_statsBarPinned;
                StatsBar.Opacity = _statsBarPinned ? 1 : 0;
                e.Handled = true;
            }
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (!_isConnected) return;
            if (e.Key == Key.Escape || e.Key == Key.F11) return;
            if (!CanControlInput())
            {
                NotifyReadOnlySession();
                return;
            }

            var vk = KeyInterop.VirtualKeyFromKey(e.Key);
            _client?.QueueCommand(ProtocolFrame.CreateKeyEvent(FrameType.KeyDown, vk));
        }

        private void OnKeyUp(object sender, KeyEventArgs e)
        {
            // 松开事件不看授权：与鼠标按钮同理，授权在按下期间被收回时仍要补发 KeyUp。
            if (!_isConnected) return;
            if (e.Key == Key.Escape || e.Key == Key.F11) return;

            var vk = KeyInterop.VirtualKeyFromKey(e.Key);
            _client?.QueueCommand(ProtocolFrame.CreateKeyEvent(FrameType.KeyUp, vk));
        }

        private void OnTextInput(object sender, TextCompositionEventArgs e) { }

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
                    foreach (var path in files)
                    {
                        if (Directory.Exists(path))
                            SendFolder(path);
                        else if (File.Exists(path))
                            SendFile(path);
                    }
                }
            }
        }

        #endregion

        private void OnClosed(object sender, EventArgs e)
        {
            _isClosing = true;
            _isConnected = false;
            lock (_pendingFrameLock)
                Monitor.PulseAll(_pendingFrameLock);

            _statsTimer?.Stop();
            if (_statsTimer != null)
                _statsTimer.Tick -= UpdateStats;
            _heartbeatTimer?.Stop();
            _hideStatsTimer?.Stop();
            StopClipboardSync();
            _latencyWatch.Stop();

            _fileTransferCancellation.Cancel();
            _fileQueue.CompleteAdding();
            SetFileReply(FileReplyKind.Failed, "窗口已关闭");

            if (_client != null)
            {
                _client.FrameReceived -= OnFrameReceived;
                _client.Disconnected -= OnDisconnected;
                _client.Dispose();
            }

            if (_fileTransferThread != null && _fileTransferThread.IsAlive)
                _fileTransferThread.Join(500);
        }
    }
}
