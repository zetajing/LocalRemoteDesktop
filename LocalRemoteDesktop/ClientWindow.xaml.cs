using System;
using System.Collections.Concurrent;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
        private System.Windows.Media.Imaging.WriteableBitmap _fullFrameCanvas;
        private bool _isDecodingFrame;
        private byte[] _decodedPixels;
        // JPEG 通常直接输出 Bgr24，画布使用相同格式，每个像素少一次补齐和一个字节的缓冲。
        private const int BytesPerPixel = 3;
        private volatile bool _hasReceivedFrame;
        private int _hasReportedFrameError;
        private int _screenVersion;
        private readonly object _sizeLock = new object();
        private int _incomingWidth, _incomingHeight;
        private int _needsFullFrame;
        private bool _skipPatches;
        private int _recoveryGeneration;
        private long _lastFullRequestTicks;

        // 画质协商与新分块协议状态
        private AppSettings _settings;
        private bool _serverSupportsTileProtocol;
        private bool _qualityRequestSent;
        private bool _hasQualityState;
        private QualityStateInfo _effectiveQuality;
        private bool _suppressQualityEvents;
        private bool _suppressDisplayEvents;

        // 显示比例与物理像素 1:1：1 个远程像素对应 1 个屏幕物理像素，
        // WPF 使用 DIP，因此显示尺寸要除以当前显示器 DPI 缩放。
        private enum DisplayScaleKind
        {
            Fit,
            HighQualityFit,
            OneToOne,
            Custom,
        }

        private const int EdgePanMarginDips = 24;
        private const double EdgePanStepDips = 18;
        private const int EdgePanIntervalMilliseconds = 16;
        private const int DefaultTileSize = 128;
        private const int MaxBatchDecodeBytes = 16 * 1024 * 1024;
        private const int MaxBatchQueueItems = 256;
        private const int MaxBatchQueueBytes = 32 * 1024 * 1024;
        private static readonly long FullFrameStallTimeoutTicks =
            3L * System.Diagnostics.Stopwatch.Frequency;
        private DisplayScaleKind _displayScaleKind = DisplayScaleKind.Fit;
        private double _customScalePercent = 100;
        private bool _isUpdatingLayout;
        private long _lastEdgePanTicks;

        // 分块版本保护：固定容量数组，随分辨率重建，不随运行时间增长。
        private uint[] _tileVersions;
        private bool[] _tileLossy;
        private int _tileColumns;
        private int _tileRows;
        private int _tileSize = DefaultTileSize;
        private byte[] _batchDecodedPixels;
        private byte[] _rowStagingPixels;
        private readonly Queue<TileFrame> _batchQueue = new Queue<TileFrame>();
        private int _batchQueuedBytes;
        private int _batchesBeforeNextMerge;
        private long _batchReportStart;
        private int _mergedTiles;
        private readonly List<long> _queueTimes = new List<long>();
        private readonly List<long> _decodeTimes = new List<long>();
        private readonly List<long> _displayTimes = new List<long>();
        private const int MERGE_QUEUE_THRESHOLD = 4;
        private static readonly System.Threading.Tasks.ParallelOptions DecodeOptions =
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount) };
        private bool _isDecodingBatch;
        private bool[] _fullFrameReceived;
        private volatile bool _hasTileBase;
        private volatile bool _fullFrameInProgress;
        private uint _fullFrameSequence;
        private int _fullFrameExpectedTiles;
        private int _fullFrameAppliedCount;
        private long _fullFrameStartedTicks;

        // 远端光标叠加层：位置/形状与桌面图像分离，独立低延迟刷新。
        private readonly object _cursorLock = new object();
        private int _pendingCursorX;
        private int _pendingCursorY;
        private bool _pendingCursorVisible;
        private ImageSource _pendingCursorShape;
        private bool _pendingCursorShapeIncluded;
        private bool _cursorUpdatePosted;
        private ImageSource _cursorShape;
        private ImageSource _defaultCursorShape;
        private int _cursorShapeWidth;
        private int _cursorShapeHeight;
        private int _pendingCursorHotspotX;
        private int _pendingCursorHotspotY;
        private int _cursorHotspotX;
        private int _cursorHotspotY;
        private int _cursorRemoteX;
        private int _cursorRemoteY;
        private bool _cursorVisible;
        private bool _cursorReceived;
        private bool _cursorInFrame;
        private bool _pendingCursorInFrame;
        private readonly System.Windows.Threading.DispatcherTimer _pointerTimer =
            new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private double _localPointerX;
        private double _localPointerY;

        public ClientWindow(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("远程主机不能为空。", nameof(host));
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            _targetHost = host;
            _targetPort = port;

            InitializeComponent();
            _defaultCursorShape = CreateDefaultCursorShape();
            _settings = AppSettings.Load();
            LoadSettingsIntoControls();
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
            _pointerTimer.Tick += (sender, args) => StopLocalPointer();
            RemoteImage.LostMouseCapture += (sender, args) =>
            {
                ReleaseRemoteButtons();
                if (!RemoteImage.IsMouseOver)
                    StopLocalPointer();
            };
            RemoteImage.MouseLeave += (sender, args) =>
            {
                if (!RemoteImage.IsMouseCaptured)
                    StopLocalPointer();
            };
            Activated += (sender, args) => RemoteImage.Focus();
            Deactivated += (sender, args) =>
            {
                ReleaseRemoteKeys();
                ReleaseRemoteButtons();
                StopLocalPointer();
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
            // WPF 的 Left/Top/Width/Height 是 DIP；Screen.Bounds 是物理像素，
            // PerMonitorV2 下不能直接混用，否则 125%/150% DPI 会超出屏幕。
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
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
            Width = SystemParameters.PrimaryScreenWidth * 0.75;
            Height = SystemParameters.PrimaryScreenHeight * 0.75;
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = (SystemParameters.PrimaryScreenHeight - Height) / 2;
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

        #region 显示比例与物理像素 1:1

        private bool IsFitMode()
            => _displayScaleKind == DisplayScaleKind.Fit || _displayScaleKind == DisplayScaleKind.HighQualityFit;

        private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateDisplayLayout();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            UpdateDisplayLayout();
        }

        private void OnDisplayScaleChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressDisplayEvents || !(DisplayScaleCombo.SelectedItem is ComboBoxItem item) ||
                item.Tag == null)
                return;
            ApplyDisplayScaleKey(item.Tag.ToString(), true);
            RemoteImage.Focus();
        }

        private void ApplyDisplayScaleKey(string key, bool save)
        {
            string normalized = AppSettings.NormalizeDisplayScale(key) ?? "fit";
            if (normalized == "fit")
            {
                _displayScaleKind = DisplayScaleKind.Fit;
            }
            else if (normalized == "hd")
            {
                _displayScaleKind = DisplayScaleKind.HighQualityFit;
            }
            else if (normalized == "1:1")
            {
                _displayScaleKind = DisplayScaleKind.OneToOne;
                _customScalePercent = 100;
            }
            else
            {
                _displayScaleKind = DisplayScaleKind.Custom;
                _customScalePercent = Math.Max(10, Math.Min(800,
                    double.Parse(normalized, System.Globalization.CultureInfo.InvariantCulture)));
            }

            bool previous_suppress = _suppressDisplayEvents;
            _suppressDisplayEvents = true;
            foreach (ComboBoxItem item in DisplayScaleCombo.Items)
            {
                if (item.Tag != null && string.Equals(item.Tag.ToString(), normalized,
                        StringComparison.OrdinalIgnoreCase))
                {
                    DisplayScaleCombo.SelectedItem = item;
                    break;
                }
            }
            _suppressDisplayEvents = previous_suppress;

            if (save && _settings != null)
            {
                _settings.DisplayScale = normalized;
                SaveSettings();
            }
            UpdateDisplayLayout();
        }

        private void GetDpiScale(out double dpi_x, out double dpi_y)
        {
            dpi_x = 1;
            dpi_y = 1;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null)
                return;
            var transform = source.CompositionTarget.TransformToDevice;
            if (transform.M11 > 0.1)
                dpi_x = transform.M11;
            if (transform.M22 > 0.1)
                dpi_y = transform.M22;
        }

        private void UpdateDisplayLayout()
        {
            if (_isUpdatingLayout || _isClosing || _remoteWidth <= 0 || _remoteHeight <= 0)
                return;
            double view_width = Viewport.ActualWidth;
            double view_height = Viewport.ActualHeight;
            if (view_width <= 1 || view_height <= 1)
                return;

            GetDpiScale(out double dpi_x, out double dpi_y);
            bool is_fit = IsFitMode();
            bool was_zoom = !is_fit && (Viewport.ScrollableWidth > 0 || Viewport.ScrollableHeight > 0);
            double center_x = 0.5, center_y = 0.5;
            if (was_zoom && ViewportHost.Width > 0 && ViewportHost.Height > 0)
            {
                center_x = (Viewport.HorizontalOffset + view_width / 2) / ViewportHost.Width;
                center_y = (Viewport.VerticalOffset + view_height / 2) / ViewportHost.Height;
            }

            CalculateDisplayLayout(_remoteWidth, _remoteHeight, view_width, view_height, dpi_x, dpi_y,
                _displayScaleKind == DisplayScaleKind.Fit,
                _displayScaleKind == DisplayScaleKind.HighQualityFit,
                _displayScaleKind == DisplayScaleKind.OneToOne, _customScalePercent,
                out double image_width, out double image_height,
                out double host_width, out double host_height);
            if (image_width <= 0 || image_height <= 0)
                return;

            _isUpdatingLayout = true;
            try
            {
                Viewport.HorizontalScrollBarVisibility = is_fit
                    ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
                Viewport.VerticalScrollBarVisibility = is_fit
                    ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
                if (_displayScaleKind == DisplayScaleKind.OneToOne)
                    RenderOptions.SetBitmapScalingMode(RemoteImage, BitmapScalingMode.NearestNeighbor);
                else
                    RenderOptions.SetBitmapScalingMode(RemoteImage, BitmapScalingMode.HighQuality);

                ViewportHost.Width = Math.Max(1, host_width);
                ViewportHost.Height = Math.Max(1, host_height);
                RemoteImage.Width = Math.Max(1, image_width);
                RemoteImage.Height = Math.Max(1, image_height);
                CursorLayer.Width = Math.Max(1, image_width);
                CursorLayer.Height = Math.Max(1, image_height);
                UpdateCursorOverlay();
                Viewport.UpdateLayout();

                if (!is_fit && was_zoom)
                {
                    double offset_x = center_x * host_width - view_width / 2;
                    double offset_y = center_y * host_height - view_height / 2;
                    offset_x = Math.Max(0, Math.Min(Viewport.ScrollableWidth, offset_x));
                    offset_y = Math.Max(0, Math.Min(Viewport.ScrollableHeight, offset_y));
                    Viewport.ScrollToHorizontalOffset(offset_x);
                    Viewport.ScrollToVerticalOffset(offset_y);
                }
                else if (!was_zoom)
                {
                    Viewport.ScrollToHorizontalOffset(0);
                    Viewport.ScrollToVerticalOffset(0);
                }
            }
            finally
            {
                _isUpdatingLayout = false;
            }
        }

        // 独立计算方法便于离线验证 DPI 与 1:1 物理像素换算。
        private static void CalculateDisplayLayout(int remote_width, int remote_height,
            double view_width, double view_height, double dpi_x, double dpi_y,
            bool is_fit, bool is_hd_fit, bool is_one_to_one, double custom_percent,
            out double image_width, out double image_height, out double host_width, out double host_height)
        {
            image_width = image_height = host_width = host_height = 0;
            if (remote_width <= 0 || remote_height <= 0 || view_width <= 0 || view_height <= 0)
                return;
            if (is_fit || is_hd_fit)
            {
                double scale = Math.Min(view_width / remote_width, view_height / remote_height);
                image_width = remote_width * scale;
                image_height = remote_height * scale;
                host_width = view_width;
                host_height = view_height;
                return;
            }

            double zoom = is_one_to_one ? 1.0 : Math.Max(0.1, custom_percent / 100.0);
            if (dpi_x <= 0.1)
                dpi_x = 1.0;
            if (dpi_y <= 0.1)
                dpi_y = 1.0;
            image_width = remote_width * zoom / dpi_x;
            image_height = remote_height * zoom / dpi_y;
            host_width = Math.Max(view_width, image_width);
            host_height = Math.Max(view_height, image_height);
        }

        private void AdjustZoomByWheel(int delta)
        {
            if (delta == 0)
                return;
            double[] steps = { 75, 100, 125, 150, 200 };
            double current = _displayScaleKind == DisplayScaleKind.Custom ? _customScalePercent : 100;
            int index = 0;
            for (int i = 0; i < steps.Length; i++)
            {
                if (steps[i] <= current + 0.01)
                    index = i;
            }
            if (delta > 0 && current >= steps[index] - 0.01)
                index = Math.Min(steps.Length - 1, index + 1);
            else if (delta < 0 && current <= steps[index] + 0.01)
                index = Math.Max(0, index - 1);
            ApplyDisplayScaleKey(((int)steps[index]).ToString(
                System.Globalization.CultureInfo.InvariantCulture), true);
        }

        private void TryAutoPanViewport(MouseEventArgs e)
        {
            if (IsFitMode() || _isClosing || StatsBar.IsMouseOver)
                return;
            double view_width = Viewport.ViewportWidth;
            double view_height = Viewport.ViewportHeight;
            if (Viewport.ScrollableWidth <= 0 && Viewport.ScrollableHeight <= 0)
                return;
            Point position = e.GetPosition(Viewport);
            if (position.X < 0 || position.Y < 0 || position.X > view_width || position.Y > view_height)
                return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastEdgePanTicks != 0 &&
                (now - _lastEdgePanTicks) * 1000 / System.Diagnostics.Stopwatch.Frequency <
                EdgePanIntervalMilliseconds)
                return;

            double delta_x = 0, delta_y = 0;
            if (position.X <= EdgePanMarginDips)
                delta_x = -EdgePanStepDips;
            else if (position.X >= view_width - EdgePanMarginDips)
                delta_x = EdgePanStepDips;
            if (position.Y <= EdgePanMarginDips)
                delta_y = -EdgePanStepDips;
            else if (position.Y >= view_height - EdgePanMarginDips)
                delta_y = EdgePanStepDips;
            if (delta_x == 0 && delta_y == 0)
                return;
            _lastEdgePanTicks = now;
            double offset_x = Math.Max(0, Math.Min(Viewport.ScrollableWidth,
                Viewport.HorizontalOffset + delta_x));
            double offset_y = Math.Max(0, Math.Min(Viewport.ScrollableHeight,
                Viewport.VerticalOffset + delta_y));
            Viewport.ScrollToHorizontalOffset(offset_x);
            Viewport.ScrollToVerticalOffset(offset_y);
            // ScrollViewer 延迟应用滚动，先完成布局再读取鼠标相对图片的位置。
            Viewport.UpdateLayout();
        }

        private static bool IsWithinScrollBar(object source)
        {
            var dependency = source as DependencyObject;
            while (dependency != null)
            {
                if (dependency is System.Windows.Controls.Primitives.ScrollBar)
                    return true;
                if (dependency is Visual)
                    dependency = VisualTreeHelper.GetParent(dependency);
                else
                    dependency = LogicalTreeHelper.GetParent(dependency);
            }
            return false;
        }

        #endregion

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            RemoteImage.Focus();
            UpdateDisplayLayout();
            ThreadPool.QueueUserWorkItem(_ => ConnectToServer());
        }

        private void LoadSettingsIntoControls()
        {
            _suppressQualityEvents = true;
            foreach (ComboBoxItem item in QualityCombo.Items)
            {
                if (item.Tag != null && int.TryParse(item.Tag.ToString(), out int mode) &&
                    mode == (int)_settings.QualityMode)
                {
                    QualityCombo.SelectedItem = item;
                    break;
                }
            }
            QualityCombo.IsEnabled = false;
            _suppressQualityEvents = false;
            QualityStatusText.Text = "等待连接";
            QualityStatusText.ToolTip = "连接新版被控端后可在当前会话切换画质";

            _suppressDisplayEvents = true;
            ApplyDisplayScaleKey(_settings.DisplayScale, false);
            _suppressDisplayEvents = false;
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

                case FrameType.TileBatch:
                    if (Interlocked.Increment(ref _receivedImageCount) == 1)
                        FrameDiagnostics.RecordEvent($"控制端收到首个分块批次，{frame.PayloadLength} 字节");
                    HandleTileBatch(frame);
                    break;

                case FrameType.TileEnd:
                    HandleTileEnd();
                    break;

                case FrameType.SessionInfo:
                    HandleSessionInfo(frame);
                    break;

                case FrameType.QualityState:
                    HandleQualityState(frame);
                    break;

                case FrameType.CursorUpdate:
                    HandleCursorUpdate(frame);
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
                        if (ShouldRequestFullFrameOnHeartbeat())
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
            if ((permissions & SessionPermissions.ControlInput) == 0)
            {
                PostUi(() =>
                {
                    ReleaseRemoteButtons();
                    StopLocalPointer();
                });
            }
            bool supports_tile = ProtocolFrame.SupportsTileProtocol(frame.Payload);
            _serverSupportsTileProtocol = supports_tile;
            if (!supports_tile)
            {
                FrameDiagnostics.RecordEvent("被控端为旧版协议，控制端使用兼容 JPEG 显示");
                PostUi(() =>
                {
                    _suppressQualityEvents = true;
                    QualityCombo.SelectedIndex = -1;
                    QualityCombo.IsEnabled = false;
                    _suppressQualityEvents = false;
                    QualityStatusText.Text = "旧版 JPEG";
                    QualityStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0xCA, 0xDE));
                    QualityStatusText.ToolTip = "被控端为旧版本，不支持会话画质切换";
                });
                return;
            }

            PostUi(() =>
            {
                QualityCombo.IsEnabled = true;
                if (!_hasQualityState)
                {
                    QualityStatusText.Text = "切换中…";
                    QualityStatusText.ToolTip = "正在请求当前会话画质";
                }
            });
            SendQualityRequestIfNeeded();
        }

        private void PostUi(Action action)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;
            try
            {
                Dispatcher.BeginInvoke(action);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Client] PostUi failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 心跳时检查补图请求。完整底图传输期间不重复请求；若传输超过 3 秒没有收尾，
        /// 视为卡死并重新请求，避免最后一批丢失后永久停在半张底图。
        /// </summary>
        private bool ShouldRequestFullFrameOnHeartbeat()
        {
            if (Volatile.Read(ref _needsFullFrame) == 0)
                return false;
            if (_fullFrameInProgress)
            {
                long started = Interlocked.Read(ref _fullFrameStartedTicks);
                if (started != 0 && System.Diagnostics.Stopwatch.GetTimestamp() - started < FullFrameStallTimeoutTicks)
                    return false;
                _fullFrameInProgress = false;
                _hasTileBase = false;
            }
            return true;
        }

        private void SendQualityRequestIfNeeded()
        {
            if (_qualityRequestSent || !_serverSupportsTileProtocol || _client == null || _isClosing)
                return;
            var mode = _settings.QualityMode;
            int quality = _settings.GetRequestedJpegQuality();
            _qualityRequestSent = true;
            _client.QueueCommand(ProtocolFrame.CreateQualityRequest(mode, quality));
            FrameDiagnostics.RecordEvent($"控制端请求会话画质 {mode} Q{quality}");
        }

        private void OnQualitySelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressQualityEvents || !(QualityCombo.SelectedItem is ComboBoxItem item) ||
                item.Tag == null || !int.TryParse(item.Tag.ToString(), out int mode_value))
                return;
            var mode = (ImageQualityMode)mode_value;
            _settings.QualityMode = mode;
            SaveSettings();
            RemoteImage.Focus();

            if (!_serverSupportsTileProtocol || _client == null || !_isConnected)
            {
                if (!_serverSupportsTileProtocol && _hasQualityState == false)
                    QualityStatusText.Text = "旧版不支持";
                return;
            }

            int quality = _settings.GetRequestedJpegQuality();
            _qualityRequestSent = true;
            _client.QueueCommand(ProtocolFrame.CreateQualityRequest(mode, quality));
            QualityStatusText.Text = "切换中…";
            QualityStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0xCA, 0xDE));
            FrameDiagnostics.RecordEvent($"控制端切换会话画质 {mode} Q{quality}");
        }

        private void SaveSettings()
        {
            if (_settings == null || _settings.Save())
                return;
            QualityStatusText.ToolTip = "设置已应用，但 settings.ini 写入失败，请检查程序目录写入权限";
            FileStatusText.Text = "设置保存失败：请检查程序目录写入权限";
            FileStatusText.Visibility = Visibility.Visible;
            ShowStatsBar();
        }

        private void HandleQualityState(ProtocolFrame frame)
        {
            if (!ProtocolFrame.TryParseQualityState(frame.Payload, out QualityStateInfo state))
                return;
            // 运行期编码器回退只更新实际画质显示，不打断当前画面；模式切换仍走完整底图刷新。
            bool informational = (state.UpdateFlags & QualityStateInfo.UpdateNoFullRefresh) != 0 &&
                _effectiveQuality != null && _effectiveQuality.Mode == state.Mode;
            _effectiveQuality = state;
            _hasQualityState = true;
            FrameDiagnostics.RecordEvent("控制端收到画质状态：" + state.Description);

            if (!informational)
            {
                lock (_pendingFrameLock)
                {
                    ClearBatchQueueLocked();
                    _pendingFrame?.Owner?.ReleaseImage();
                    _pendingFrame = null;
                    _skipPatches = false;
                    _recoveryGeneration++;
                    Interlocked.Exchange(ref _needsFullFrame, 1);
                    Interlocked.Exchange(ref _hasReportedFrameError, 0);
                    Monitor.PulseAll(_pendingFrameLock);
                }
                // 旧模式下的解码结果不能覆盖新画质，等被控端随后发送的完整分块底图。
                Interlocked.Increment(ref _screenVersion);
                _hasTileBase = false;
                _fullFrameInProgress = false;
                _fullFrameSequence = 0;
                _fullFrameExpectedTiles = 0;
                _fullFrameAppliedCount = 0;
                Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
            }

            PostUi(() =>
            {
                if (_isClosing)
                    return;
                _suppressQualityEvents = true;
                foreach (ComboBoxItem item in QualityCombo.Items)
                {
                    if (item.Tag != null && int.TryParse(item.Tag.ToString(), out int mode) &&
                        mode == (int)state.Mode)
                    {
                        QualityCombo.SelectedItem = item;
                        break;
                    }
                }
                _suppressQualityEvents = false;
                QualityCombo.IsEnabled = true;
                bool fallback = state.Mode == ImageQualityMode.HighDefinition &&
                    state.Chroma != QualityStateInfo.Chroma444;
                QualityStatusText.Text = FormatQualityStatus(state);
                QualityStatusText.Foreground = fallback
                    ? new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x6B))
                    : new SolidColorBrush(Color.FromRgb(0xB9, 0xCA, 0xDE));
                QualityStatusText.ToolTip = state.Description;
            });
        }

        private static string FormatQualityStatus(QualityStateInfo state)
        {
            if (state.Mode == ImageQualityMode.Lossless)
                return "原画·无损";
            if (state.Mode == ImageQualityMode.Smooth)
                return $"流畅·4:2:0 Q{state.JpegQuality}";
            if (state.Chroma == QualityStateInfo.Chroma444)
                return $"高清·4:4:4 Q{state.JpegQuality}";
            return $"高清·4:2:0 回退";
        }

        private static ImageSource CreateDefaultCursorShape()
        {
            var geometry = StreamGeometry.Parse(
                "M 0,0 L 0,18 L 4.5,13.5 L 8,21 L 10.5,20 L 7,12.5 L 13,12.5 Z");
            geometry.Freeze();
            var drawing = new GeometryDrawing(Brushes.White, new Pen(Brushes.Black, 1.5), geometry);
            var image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }

        /// <summary>接收被控端独立光标帧：在接收线程创建冻结位图，UI 线程合并应用最新位置。</summary>
        private void HandleCursorUpdate(ProtocolFrame frame)
        {
            if (!ProtocolFrame.TryParseCursorUpdate(frame.Payload, out CursorUpdateInfo info))
                return;
            ImageSource shape = null;
            if (info.HasShape && info.ShapeBgra != null && info.Width > 0 && info.Height > 0)
            {
                var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
                    info.Width, info.Height, 96, 96, PixelFormats.Bgra32, null,
                    info.ShapeBgra, info.Width * 4);
                bitmap.Freeze();
                shape = bitmap;
            }

            bool post = false;
            lock (_cursorLock)
            {
                _pendingCursorX = info.X;
                _pendingCursorY = info.Y;
                _pendingCursorVisible = info.Visible;
                _pendingCursorInFrame = info.InFrame;
                if (shape != null || info.ResetShape)
                {
                    _pendingCursorShape = shape;
                    _pendingCursorShapeIncluded = true;
                    _pendingCursorHotspotX = info.HotspotX;
                    _pendingCursorHotspotY = info.HotspotY;
                }
                if (!_cursorUpdatePosted)
                {
                    _cursorUpdatePosted = true;
                    post = true;
                }
            }
            if (post)
                PostUi(ApplyCursorUpdate);
        }

        private void ApplyCursorUpdate()
        {
            int x, y;
            bool visible;
            bool shape_included;
            ImageSource shape;
            lock (_cursorLock)
            {
                x = _pendingCursorX;
                y = _pendingCursorY;
                visible = _pendingCursorVisible;
                _cursorInFrame = _pendingCursorInFrame;
                shape_included = _pendingCursorShapeIncluded;
                shape = _pendingCursorShape;
                if (shape_included)
                {
                    // 位图与热点必须来自同一帧，避免接收线程在解锁后切换形状。
                    _cursorHotspotX = _pendingCursorHotspotX;
                    _cursorHotspotY = _pendingCursorHotspotY;
                }
                _pendingCursorShapeIncluded = false;
                _cursorUpdatePosted = false;
            }
            _cursorReceived = true;
            _cursorRemoteX = x;
            _cursorRemoteY = y;
            _cursorVisible = visible;
            if (shape_included)
                _cursorShape = shape;
            if (shape_included && shape != null)
            {
                _cursorShapeWidth = Math.Max(1, (int)Math.Round(shape.Width));
                _cursorShapeHeight = Math.Max(1, (int)Math.Round(shape.Height));
            }
            UpdateCursorOverlay();
        }

        private void StopLocalPointer()
        {
            _pointerTimer.Stop();
            UpdateCursorOverlay();
        }

        private void UpdateCursorOverlay()
        {
            if (RemoteCursorImage == null || CursorLayer == null || RemoteImage == null)
                return;
            bool has_layout = _remoteWidth > 0 && _remoteHeight > 0 &&
                RemoteImage.Width > 0 && RemoteImage.Height > 0;
            bool show = has_layout && _cursorReceived && _cursorVisible && !_cursorInFrame;
            // 仅在画面上隐藏本地箭头，黑边、滚动条和工具栏保留正常指针。
            bool hide_local = show || (has_layout && _cursorInFrame);
            RemoteImage.Cursor = hide_local ? Cursors.None : Cursors.Arrow;
            RemoteImage.ForceCursor = hide_local;
            RemoteCursorImage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show)
                return;

            double scale_x = RemoteImage.Width / _remoteWidth;
            double scale_y = RemoteImage.Height / _remoteHeight;
            double pointer_x = _pointerTimer.IsEnabled ? _localPointerX : _cursorRemoteX;
            double pointer_y = _pointerTimer.IsEnabled ? _localPointerY : _cursorRemoteY;
            bool has_shape = _cursorShape != null;
            int cursor_width = has_shape ? _cursorShapeWidth : 21;
            int cursor_height = has_shape ? _cursorShapeHeight : 22;
            RemoteCursorImage.Source = has_shape ? _cursorShape : _defaultCursorShape;
            RemoteCursorImage.Width = Math.Max(1, cursor_width * scale_x);
            RemoteCursorImage.Height = Math.Max(1, cursor_height * scale_y);
            // 服务端发送的是光标热点（指针尖端）坐标；形状左上角 = 热点 - 形状热点偏移，
            // 否则 I 形/手型/十字等非零热点光标会整体偏移，导致鼠标位置对不上。
            Canvas.SetLeft(RemoteCursorImage, (pointer_x - _cursorHotspotX) * scale_x);
            Canvas.SetTop(RemoteCursorImage, (pointer_y - _cursorHotspotY) * scale_y);
            RenderOptions.SetBitmapScalingMode(RemoteCursorImage,
                _displayScaleKind == DisplayScaleKind.OneToOne
                    ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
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
                GetIncomingSize(out int incoming_width, out int incoming_height);
                int x = 0, y = 0, width = incoming_width, height = incoming_height;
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

                bool full = x == 0 && y == 0 && width == incoming_width && height == incoming_height;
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

        /// <summary>
        /// 解析分块批次并放入有界解码队列，接收线程不做同步等待；队列满时丢弃当前帧并要求完整底图，
        /// 保证心跳和输入不会被解码/UI 卡顿拖住。
        /// </summary>
        private void HandleTileBatch(ProtocolFrame frame)
        {
            bool queued = false;
            try
            {
                int payload_length = frame.PayloadLength;
                var records = new List<TileRecordInfo>();
                if (!TileBatchProtocol.TryParseHeader(frame.Payload, 0, payload_length,
                        out TileBatchHeader header, out _, out string error) ||
                    !TileBatchProtocol.TryParseRecords(frame.Payload, 0, payload_length, header,
                        records, out error))
                {
                    ReportFirstFrameError(error ?? "分块批次无效");
                    return;
                }

                bool is_full = header.IsFullFrameStart || header.IsFullFramePart;
                var pending = TileFrame.CreateBatch(_screenVersion, header, records, frame,
                    _recoveryGeneration);
                bool start_worker = false;
                lock (_pendingFrameLock)
                {
                    // 恢复期间只接受新的完整底图起始批次，其余批次直接丢弃，避免半帧覆盖。
                    if (!header.IsFullFrameStart && _skipPatches)
                        return;
                    if (_isClosing || pending.Version != _screenVersion)
                        return;
                    if (header.IsFullFrameStart)
                    {
                        // 新完整底图开始：丢弃旧帧尚未解码的批次，避免旧画面占用队列。
                        ClearBatchQueueLocked();
                        _skipPatches = false;
                    }
                    else if (_batchQueue.Count >= MaxBatchQueueItems ||
                             pending.PayloadBytes > MaxBatchQueueBytes - _batchQueuedBytes)
                    {
                        // 有界队列已满：立即失败并请求完整底图，不在接收线程等待。
                        ClearBatchQueueLocked();
                        _hasTileBase = false;
                        _fullFrameInProgress = false;
                        ReportFrameError("解码积压，重新请求底图", true);
                        return;
                    }
                    pending.IsFullFrame = is_full;
                    pending.RecoveryGeneration = _recoveryGeneration;
                    pending.QueuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    _batchQueue.Enqueue(pending);
                    _batchQueuedBytes += pending.PayloadBytes;
                    queued = true;
                    if (!_isDecodingBatch)
                    {
                        _isDecodingBatch = true;
                        start_worker = true;
                    }
                }
                if (start_worker)
                    ThreadPool.QueueUserWorkItem(_ => DecodeBatchQueue());
            }
            finally
            {
                if (!queued)
                    frame.ReleaseImage();
            }
        }

        private void DecodeBatchQueue()
        {
            while (!_isClosing)
            {
                TileFrame pending;
                lock (_pendingFrameLock)
                {
                    if (_batchQueue.Count == 0)
                    {
                        _isDecodingBatch = false;
                        return;
                    }
                    if (_batchesBeforeNextMerge == 0 && _batchQueue.Count >= MERGE_QUEUE_THRESHOLD)
                        MergeQueuedTilesLocked();
                    if (_batchesBeforeNextMerge > 0)
                        _batchesBeforeNextMerge--;
                    pending = _batchQueue.Dequeue();
                    _batchQueuedBytes -= pending.PayloadBytes;
                }

                try
                {
                    // 被后续更新完全覆盖的批次仍通过 finally 归还接收缓冲。
                    if (pending.BatchRecords.Count > 0)
                        DecodeAndDisplayBatch(pending);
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
            lock (_pendingFrameLock)
                _isDecodingBatch = false;
        }

        // 只合并当前排队的这一批，避免持续滚动时一直等更新的画面而不显示。
        // 反向扫描，同位置、同尺寸且版本更高的实时块才能替代旧块，不能整帧丢弃。
        private void MergeQueuedTilesLocked()
        {
            var batches = _batchQueue.ToArray();
            _batchesBeforeNextMerge = batches.Length;
            var latest = batches[batches.Length - 1];
            var newest = new Dictionary<long, uint>();
            for (int i = batches.Length - 1; i >= 0; i--)
            {
                var batch = batches[i];
                if (batch.IsFullFrame || batch.Version != latest.Version ||
                    batch.RecoveryGeneration != latest.RecoveryGeneration ||
                    batch.BatchHeader.TileSize != latest.BatchHeader.TileSize ||
                    batch.BatchRecords.Count > TileBatchProtocol.MaxTilesPerBatch)
                    break;
                if (batch.BatchRepair)
                    continue;

                var records = batch.BatchRecords;
                for (int j = records.Count - 1; j >= 0; j--)
                {
                    var record = records[j];
                    // 协议中的 X、Y、宽、高均为 16 位无符号值。
                    long key = ((long)record.X << 48) | ((long)record.Y << 32) |
                        ((long)record.Width << 16) | (ushort)record.Height;
                    if (newest.TryGetValue(key, out uint version) && version > record.Version)
                    {
                        records.RemoveAt(j);
                        _mergedTiles++;
                    }
                    else
                        newest[key] = record.Version;
                }
            }
        }

        // 调用者必须持有 _pendingFrameLock。
        private void ClearBatchQueueLocked()
        {
            while (_batchQueue.Count > 0)
            {
                var item = _batchQueue.Dequeue();
                item.Owner?.ReleaseImage();
            }
            _batchQueuedBytes = 0;
            _batchesBeforeNextMerge = 0;
        }

        private void ClearBatchQueue()
        {
            lock (_pendingFrameLock)
                ClearBatchQueueLocked();
        }

        private sealed class DecodedBatchTile
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;
            public uint Version;
            public bool IsRepair;
            public TileEncoding Encoding;
            public int Offset;
            public int TileIndex;
            public bool KeepLossy;
        }

        // 批次按顺序解码，统计只由解码线程更新。控制端没有本机采集时也要独立输出。
        private void RecordDisplayTimes(long queued, long started, long decoded)
        {
            if (queued == 0)
                return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long frequency = System.Diagnostics.Stopwatch.Frequency;
            if (_batchReportStart == 0)
                _batchReportStart = queued;
            if (_queueTimes.Count < 4096)
            {
                _queueTimes.Add(started - queued);
                _decodeTimes.Add(decoded - started);
                _displayTimes.Add(now - decoded);
            }
            if (now - _batchReportStart < 5 * frequency)
                return;

            _queueTimes.Sort();
            _decodeTimes.Sort();
            _displayTimes.Sort();
            int index = (int)Math.Ceiling(_queueTimes.Count * 0.95) - 1;
            double ms = 1000.0 / frequency;
            FrameDiagnostics.RecordEvent($"控制端分块 {_queueTimes.Count} 批，合并 {_mergedTiles} 块，" +
                $"P95 排队={_queueTimes[index] * ms:F2}ms，解码={_decodeTimes[index] * ms:F2}ms，" +
                $"等待及写入画布={_displayTimes[index] * ms:F2}ms");
            _queueTimes.Clear();
            _decodeTimes.Clear();
            _displayTimes.Clear();
            _mergedTiles = 0;
            _batchReportStart = now;
        }

        private void DecodeAndDisplayBatch(TileFrame tile)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            GetIncomingSize(out int incoming_width, out int incoming_height);
            int target_width = incoming_width > 0 ? incoming_width : _remoteWidth;
            int target_height = incoming_height > 0 ? incoming_height : _remoteHeight;
            if (target_width <= 0 || target_height <= 0)
                throw new InvalidDataException("缺少远程分辨率");

            int total_bytes = 0;
            foreach (var record in tile.BatchRecords)
            {
                if (record.X < 0 || record.Y < 0 || record.Width <= 0 || record.Height <= 0 ||
                    record.X + record.Width > target_width || record.Y + record.Height > target_height)
                    throw new InvalidDataException("分块更新超出远程分辨率");
                if (record.DataOffset < 0 || record.DataOffset > tile.Owner.PayloadLength - record.DataLength)
                    throw new InvalidDataException("分块数据越界");
                total_bytes = checked(total_bytes + record.Width * record.Height * BytesPerPixel);
                if (total_bytes > MaxBatchDecodeBytes)
                    throw new InvalidDataException("分块批次解码数据过大");
            }
            if (total_bytes <= 0)
                throw new InvalidDataException("分块批次为空");
            if (_batchDecodedPixels == null || _batchDecodedPixels.Length < total_bytes)
                _batchDecodedPixels = new byte[total_bytes];

            int compressed_count = 0;
            var decoded = new List<DecodedBatchTile>(tile.BatchRecords.Count);
            int cursor = 0;
            foreach (var record in tile.BatchRecords)
            {
                int length = checked(record.Width * record.Height * BytesPerPixel);
                if (record.Encoding == TileEncoding.Png || record.Encoding == TileEncoding.Jpeg)
                    compressed_count++;
                decoded.Add(new DecodedBatchTile
                {
                    X = record.X,
                    Y = record.Y,
                    Width = record.Width,
                    Height = record.Height,
                    Version = record.Version,
                    IsRepair = tile.BatchRepair,
                    Encoding = record.Encoding,
                    Offset = cursor,
                });
                cursor += length;
            }

            // 解码器各自使用独立的流，输出区域互不重叠。整批完成后才交给 UI 和释放原始数据。
            if (compressed_count >= 4 && DecodeOptions.MaxDegreeOfParallelism > 1)
            {
                System.Threading.Tasks.Parallel.For(0, decoded.Count, DecodeOptions, i =>
                {
                    DecodeBatchRecord(tile.Owner.Payload, tile.BatchRecords[i], _batchDecodedPixels, decoded[i].Offset);
                });
            }
            else
            {
                for (int i = 0; i < decoded.Count; i++)
                    DecodeBatchRecord(tile.Owner.Payload, tile.BatchRecords[i], _batchDecodedPixels, decoded[i].Offset);
            }

            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            if (!_hasReceivedFrame && decoded.Count > 0)
            {
                var first = decoded[0];
                FrameDiagnostics.RecordEvent($"控制端首帧分块解码 {target_width}x{target_height}，" +
                    $"批次 {tile.Owner.PayloadLength} 字节，{decoded.Count} 块，" +
                    FrameDiagnostics.DescribePixels(_batchDecodedPixels, first.Width, first.Height, BytesPerPixel));
            }

            // 图像写入放到 Background：鼠标/键盘（Input）和远端光标（Normal）优先于画面更新，
            // 避免高分辨率整屏刷新阻塞输入处理。
            long decoded_at = System.Diagnostics.Stopwatch.GetTimestamp();
            Dispatcher.Invoke(() => DisplayBatch(tile, decoded, target_width, target_height),
                System.Windows.Threading.DispatcherPriority.Background);
            RecordDisplayTimes(tile.QueuedAt, started, decoded_at);
            if (Interlocked.Read(ref _totalDisplayed) == 1)
                FrameDiagnostics.RecordEvent("控制端首帧已写入画布");
        }

        private static void DecodeBatchRecord(byte[] payload, TileRecordInfo record,
            byte[] destination, int destination_offset)
        {
            int length = record.Width * record.Height * BytesPerPixel;
            switch (record.Encoding)
            {
                case TileEncoding.SolidColor:
                    if (record.DataLength != 3)
                        throw new InvalidDataException("纯色分块数据长度无效");
                    byte blue = payload[record.DataOffset];
                    byte green = payload[record.DataOffset + 1];
                    byte red = payload[record.DataOffset + 2];
                    for (int i = 0; i < length; i += 3)
                    {
                        destination[destination_offset + i] = blue;
                        destination[destination_offset + i + 1] = green;
                        destination[destination_offset + i + 2] = red;
                    }
                    return;

                case TileEncoding.RawBgr24:
                    if (record.DataLength != length)
                        throw new InvalidDataException("Raw 分块长度与尺寸不一致");
                    Buffer.BlockCopy(payload, record.DataOffset, destination, destination_offset, length);
                    return;

                case TileEncoding.Png:
                    DecodeBitmap(payload, record, destination, destination_offset, true);
                    return;

                case TileEncoding.Jpeg:
                    DecodeBitmap(payload, record, destination, destination_offset, false);
                    return;

                default:
                    throw new InvalidDataException("未知分块编码");
            }
        }

        private static void DecodeBitmap(byte[] payload, TileRecordInfo record, byte[] destination,
            int destination_offset, bool is_png)
        {
            using (var stream = new MemoryStream(payload, record.DataOffset, record.DataLength, false))
            {
                System.Windows.Media.Imaging.BitmapDecoder decoder = is_png
                    ? (System.Windows.Media.Imaging.BitmapDecoder)new System.Windows.Media.Imaging.PngBitmapDecoder(
                        stream, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                        System.Windows.Media.Imaging.BitmapCacheOption.None)
                    : new System.Windows.Media.Imaging.JpegBitmapDecoder(
                        stream, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                        System.Windows.Media.Imaging.BitmapCacheOption.None);
                System.Windows.Media.Imaging.BitmapSource bitmap = decoder.Frames[0];
                if (bitmap.PixelWidth != record.Width || bitmap.PixelHeight != record.Height)
                    throw new InvalidDataException("分块图片尺寸与记录不一致");
                if (bitmap.Format != PixelFormats.Bgr24)
                {
                    bitmap = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                        bitmap, PixelFormats.Bgr24, null, 0);
                }
                bitmap.CopyPixels(new Int32Rect(0, 0, record.Width, record.Height), destination,
                    record.Width * BytesPerPixel, destination_offset);
            }
        }

        private void EnsureTileTracking(int width, int height, int tile_size)
        {
            int columns = (width + tile_size - 1) / tile_size;
            int rows = (height + tile_size - 1) / tile_size;
            int count = checked(columns * rows);
            if (_tileVersions != null && _tileColumns == columns && _tileRows == rows &&
                _tileSize == tile_size && _tileVersions.Length == count &&
                _fullFrameReceived != null && _fullFrameReceived.Length == count)
                return;
            _tileColumns = columns;
            _tileRows = rows;
            _tileSize = tile_size;
            _tileVersions = new uint[count];
            _tileLossy = new bool[count];
            _fullFrameReceived = new bool[count];
            _hasTileBase = false;
            _fullFrameInProgress = false;
            _fullFrameSequence = 0;
            _fullFrameExpectedTiles = 0;
            _fullFrameAppliedCount = 0;
            Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
        }

        private void DisplayBatch(TileFrame tile, List<DecodedBatchTile> decoded, int target_width,
            int target_height)
        {
            if (_isClosing || tile.Version != _screenVersion)
                return;
            if (_remoteWidth != target_width || _remoteHeight != target_height)
            {
                ReleaseRemoteButtons();
                _pointerTimer.Stop();
                _remoteWidth = target_width;
                _remoteHeight = target_height;
                _canvas = null;
                _fullFrameCanvas = null;
                RemoteImage.Source = null;
                _tileVersions = null;
                _tileLossy = null;
                _fullFrameReceived = null;
                _hasTileBase = false;
                _fullFrameInProgress = false;
                _fullFrameSequence = 0;
                _fullFrameExpectedTiles = 0;
                _fullFrameAppliedCount = 0;
                Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
            }

            var header = tile.BatchHeader;
            EnsureTileTracking(target_width, target_height, header.TileSize);
            bool is_full = header.IsFullFrameStart || header.IsFullFramePart;
            if (header.IsFullFrameStart)
            {
                Array.Clear(_tileVersions, 0, _tileVersions.Length);
                Array.Clear(_tileLossy, 0, _tileLossy.Length);
                Array.Clear(_fullFrameReceived, 0, _fullFrameReceived.Length);
                // 完整底图可能跨多个批次。先在独立画布拼好，避免半张新图覆盖上一帧。
                _fullFrameCanvas = new System.Windows.Media.Imaging.WriteableBitmap(
                    target_width, target_height, 96, 96, PixelFormats.Bgr24, null);
                _fullFrameSequence = header.FrameSequence;
                _fullFrameExpectedTiles = _tileColumns * _tileRows;
                _fullFrameAppliedCount = 0;
                _fullFrameInProgress = true;
                _hasTileBase = false;
                Interlocked.Exchange(ref _fullFrameStartedTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref _needsFullFrame, 1);
            }
            else if (header.IsFullFramePart)
            {
                // 完整底图必须从 FullFrameStart 开始按同一帧序号连续到达；缺起始批次直接请求重发。
                if (!_fullFrameInProgress || header.FrameSequence != _fullFrameSequence)
                {
                    ReportFullFrameIncomplete("完整底图缺少起始批次");
                    return;
                }
            }
            else if (!_hasTileBase || _fullFrameInProgress)
                throw new InvalidDataException("缺少完整底图");

            var target_canvas = is_full ? _fullFrameCanvas : _canvas;
            if (target_canvas == null || target_canvas.PixelWidth != target_width ||
                target_canvas.PixelHeight != target_height)
                throw new InvalidDataException("分块画布与远程分辨率不一致");

            int applied = 0;
            var accepted = new List<DecodedBatchTile>(decoded.Count);
            foreach (var item in decoded)
            {
                if (item.X < 0 || item.Y < 0 || item.X + item.Width > target_width ||
                    item.Y + item.Height > target_height)
                    throw new InvalidDataException("分块更新超出远程分辨率");
                if (item.X % header.TileSize != 0 || item.Y % header.TileSize != 0 ||
                    item.Width > header.TileSize || item.Height > header.TileSize)
                    throw new InvalidDataException("分块未按固定尺寸对齐");

                if (is_full && (item.Width != Math.Min(header.TileSize, target_width - item.X) ||
                    item.Height != Math.Min(header.TileSize, target_height - item.Y)))
                    throw new InvalidDataException("完整底图分块未覆盖整个网格");

                int column = item.X / header.TileSize;
                int row = item.Y / header.TileSize;
                if (column < 0 || column >= _tileColumns || row < 0 || row >= _tileRows)
                    throw new InvalidDataException("分块坐标超出分块网格");
                int index = row * _tileColumns + column;
                uint current_version = _tileVersions[index];
                bool accept;
                if (is_full)
                    accept = true;
                else if (item.Version > current_version)
                    accept = true;
                else if (item.Version == current_version && item.IsRepair && _tileLossy[index])
                    accept = true;
                else
                    accept = false;
                if (!accept)
                    continue;
                item.TileIndex = index;
                item.KeepLossy = item.Encoding == TileEncoding.Jpeg && !item.IsRepair;
                accepted.Add(item);
                if (is_full && !_fullFrameReceived[index])
                {
                    _fullFrameReceived[index] = true;
                    _fullFrameAppliedCount++;
                }
            }

            // 同一行相邻分块合并成一次 WritePixels，避免整屏几十次 WPF 写画布调用拖慢显示和接收。
            if (accepted.Count > 0)
            {
                accepted.Sort((left, right) => left.Y != right.Y
                    ? left.Y.CompareTo(right.Y) : left.X.CompareTo(right.X));
                int cursor = 0;
                while (cursor < accepted.Count)
                {
                    var first = accepted[cursor];
                    int group_x = first.X;
                    int group_y = first.Y;
                    int group_height = first.Height;
                    int group_width = first.Width;
                    int next = cursor + 1;
                    while (next < accepted.Count && accepted[next].Y == group_y &&
                           accepted[next].Height == group_height &&
                           accepted[next].X == group_x + group_width)
                    {
                        group_width += accepted[next].Width;
                        next++;
                    }

                    // 独立发送的点击区域从解码缓冲起点直接写入，省去逐行中转复制。
                    if (next == cursor + 1 && first.Offset == 0)
                    {
                        target_canvas.WritePixels(new Int32Rect(0, 0, group_width, group_height),
                            _batchDecodedPixels, group_width * BytesPerPixel, group_x, group_y);
                        _tileVersions[first.TileIndex] = first.Version;
                        _tileLossy[first.TileIndex] = first.KeepLossy;
                        applied++;
                        cursor = next;
                        continue;
                    }

                    int stride = checked(group_width * BytesPerPixel);
                    int total_bytes = checked(stride * group_height);
                    if (_rowStagingPixels == null || _rowStagingPixels.Length < total_bytes)
                        _rowStagingPixels = new byte[total_bytes];
                    for (int k = cursor; k < next; k++)
                    {
                        var item = accepted[k];
                        int tile_stride = item.Width * BytesPerPixel;
                        int destination_x = (item.X - group_x) * BytesPerPixel;
                        for (int row = 0; row < group_height; row++)
                        {
                            Buffer.BlockCopy(_batchDecodedPixels,
                                item.Offset + row * tile_stride, _rowStagingPixels,
                                row * stride + destination_x, tile_stride);
                        }
                    }
                    target_canvas.WritePixels(new Int32Rect(0, 0, group_width, group_height),
                        _rowStagingPixels, stride, group_x, group_y);
                    for (int k = cursor; k < next; k++)
                    {
                        var item = accepted[k];
                        _tileVersions[item.TileIndex] = item.Version;
                        _tileLossy[item.TileIndex] = item.KeepLossy;
                    }
                    applied += next - cursor;
                    cursor = next;
                }
            }

            bool full_complete = false;
            if (is_full)
            {
                bool last_batch = (header.Flags & TileBatchProtocol.FlagLastBatch) != 0;
                if (last_batch)
                {
                    full_complete = _fullFrameInProgress && header.FrameSequence == _fullFrameSequence &&
                        _fullFrameExpectedTiles > 0 &&
                        _fullFrameAppliedCount == _fullFrameExpectedTiles;
                    _fullFrameInProgress = false;
                    _fullFrameCanvas = null;
                    if (full_complete && tile.RecoveryGeneration == _recoveryGeneration)
                    {
                        lock (_pendingFrameLock)
                        {
                            if (tile.Version != _screenVersion || tile.RecoveryGeneration != _recoveryGeneration)
                                return;
                            _hasTileBase = true;
                            _skipPatches = false;
                            Interlocked.Exchange(ref _needsFullFrame, 0);
                            Interlocked.Exchange(ref _hasReportedFrameError, 0);
                            Interlocked.Exchange(ref _lastFullRequestTicks, 0);
                        }
                        _canvas = target_canvas;
                        RemoteImage.Source = _canvas;
                        UpdateDisplayLayout();
                    }
                    else
                    {
                        ReportFullFrameIncomplete(full_complete
                            ? "画质切换期间完整底图已过期" : "完整底图分块不完整");
                    }
                }
            }

            bool should_count = !tile.BatchRepair && applied > 0 && (is_full
                ? full_complete
                : ((header.Flags & TileBatchProtocol.FlagLastBatch) != 0 || !header.IsFullFramePart));
            if (applied > 0 && should_count)
            {
                Interlocked.Increment(ref _displayedFrameCount);
                Interlocked.Increment(ref _totalDisplayed);
            }
            if (should_count && !_hasReceivedFrame)
            {
                _hasReceivedFrame = true;
                StatusText.Visibility = Visibility.Collapsed;
                BottomHint.Visibility = Visibility.Collapsed;
                ShowStatsBar();
            }
        }

        private void ReportFirstFrameError(string message)
        {
            ReportFrameError(message, false);
        }

        private void ReportFrameError(string message, bool force_request)
        {
            bool request;
            lock (_pendingFrameLock)
            {
                _skipPatches = true;
                _recoveryGeneration++;
                Interlocked.Exchange(ref _needsFullFrame, 1);
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long last = Interlocked.Read(ref _lastFullRequestTicks);
                request = force_request || last == 0 ||
                    now - last >= 250L * System.Diagnostics.Stopwatch.Frequency / 1000;
                if (request)
                    Interlocked.Exchange(ref _lastFullRequestTicks, now);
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
                // 批次按顺序处理，待处理的底图一定比失败帧新。让它先尝试恢复。
                if (_isClosing || failed.Version != _screenVersion ||
                    failed.RecoveryGeneration != _recoveryGeneration || _pendingFrame?.IsFullFrame == true)
                    return;

                // 依赖失败帧的增量不能再合成到画布。
                if (failed.IsBatch)
                {
                    ClearBatchQueueLocked();
                }
                else
                {
                    _pendingFrame?.Owner?.ReleaseImage();
                    _pendingFrame = null;
                    Monitor.PulseAll(_pendingFrameLock);
                }
                _hasTileBase = false;
                _fullFrameInProgress = false;
                Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
                ReportFrameError(message, true);
            }
        }

        private void ReportFullFrameIncomplete(string message)
        {
            ClearBatchQueue();
            _fullFrameInProgress = false;
            _hasTileBase = false;
            Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
            ReportFrameError(message, true);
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
                    if (pending.IsBatch)
                        DecodeAndDisplayBatch(pending);
                    else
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

            private TileFrame(int version)
            {
                Version = version;
                Jpeg = Array.Empty<byte>();
            }

            internal static TileFrame CreateBatch(int version, TileBatchHeader header,
                List<TileRecordInfo> records, ProtocolFrame owner, int recovery_generation)
            {
                return new TileFrame(version)
                {
                    IsBatch = true,
                    BatchHeader = header,
                    BatchRecords = records,
                    Owner = owner,
                    RecoveryGeneration = recovery_generation,
                    IsFullFrame = header.IsFullFrameStart || header.IsFullFramePart,
                    PayloadBytes = owner == null ? 0 : owner.PayloadLength,
                };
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
            internal bool IsBatch { get; private set; }
            internal int PayloadBytes { get; private set; }
            internal long QueuedAt;
            internal TileBatchHeader BatchHeader { get; private set; }
            internal List<TileRecordInfo> BatchRecords { get; private set; }
            internal bool BatchRepair => BatchHeader != null && BatchHeader.IsRepair;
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
                ClearBatchQueueLocked();
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
            }
            _hasTileBase = false;
            _fullFrameInProgress = false;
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
                _pointerTimer.Stop();
                _cursorInFrame = false;
                _cursorReceived = false;
                _cursorVisible = false;
                UpdateCursorOverlay();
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
            bool unavailable = w == 0 && h == 0;
            if (!unavailable && (w == 0 || h == 0)) return;

            GetIncomingSize(out int old_width, out int old_height);
            if (_isClosing || (!unavailable && w == old_width && h == old_height))
                return;

            lock (_pendingFrameLock)
            {
                ClearBatchQueueLocked();
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
            }

            // 接收线程直接切换编号，不因 UI 忙而阻塞后续心跳。重建优先于 Render 写图。
            int version = Interlocked.Increment(ref _screenVersion);
            SetIncomingSize(w, h);
            _hasTileBase = false;
            _fullFrameInProgress = false;
            _fullFrameSequence = 0;
            _fullFrameExpectedTiles = 0;
            _fullFrameAppliedCount = 0;
            Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
            Action resize = () =>
            {
                if (_isClosing || version != _screenVersion)
                    return;
                ReleaseRemoteButtons();
                _pointerTimer.Stop();
                _remoteWidth = w;
                _remoteHeight = h;
                _canvas = null;
                _fullFrameCanvas = null;
                RemoteImage.Source = null;
                _tileVersions = null;
                _tileLossy = null;
                _fullFrameReceived = null;
                _tileColumns = 0;
                _tileRows = 0;
                if (unavailable)
                {
                    _hasReceivedFrame = false;
                    RemoteCursorImage.Visibility = Visibility.Collapsed;
                    StatusText.Text = "远端桌面暂时无法采集，正在自动重试…";
                    StatusText.Visibility = Visibility.Visible;
                }
                _hasTileBase = false;
                _fullFrameInProgress = false;
                UpdateDisplayLayout();
            };
            if (Dispatcher.CheckAccess())
                resize();
            else
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, resize);
            FrameDiagnostics.RecordEvent($"控制端收到分辨率 {w}x{h}");
        }

        private void SetIncomingSize(int width, int height)
        {
            lock (_sizeLock)
            {
                _incomingWidth = width;
                _incomingHeight = height;
            }
        }

        private void GetIncomingSize(out int width, out int height)
        {
            lock (_sizeLock)
            {
                width = _incomingWidth;
                height = _incomingHeight;
            }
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
            if (_statsBarPinned || StatsBar.IsMouseOver || QualityCombo.IsDropDownOpen ||
                DisplayScaleCombo.IsDropDownOpen)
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
                    if (_isDecodingFrame || _isDecodingBatch || _batchQueue.Count > 0)
                        return;
                    _decodedPixels = null;
                    _batchDecodedPixels = null;
                    _rowStagingPixels = null;
                }
                RemoteImage.Source = null;
                _canvas = null;
                _fullFrameCanvas = null;
                _tileVersions = null;
                _tileLossy = null;
                _fullFrameReceived = null;
                _tileColumns = 0;
                _tileRows = 0;
                _hasTileBase = false;
                _fullFrameInProgress = false;
                _fullFrameSequence = 0;
                _fullFrameExpectedTiles = 0;
                _fullFrameAppliedCount = 0;
                Interlocked.Exchange(ref _fullFrameStartedTicks, 0);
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

            if (!dragging && (IsWithinScrollBar(e.OriginalSource) || !RemoteImage.IsMouseOver))
                return false;

            var position = e.GetPosition(RemoteImage);
            if (!TryMapPointer(position, RemoteImage.RenderSize, _remoteWidth, _remoteHeight,
                dragging, out float x, out float y))
                return false;
            QueuePointerMove(x, y);
            return true;
        }

        private void QueuePointerMove(float x, float y)
        {
            _client.QueueCommand(ProtocolFrame.CreateMouseMove(x, y));
            // 移动时立即使用本次发送的位置。短暂停顿后，恢复显示被控端实际反馈。
            if (_cursorReceived && _cursorVisible && !_cursorInFrame)
            {
                _localPointerX = x * (_remoteWidth - 1);
                _localPointerY = y * (_remoteHeight - 1);
                _pointerTimer.Stop();
                _pointerTimer.Start();
                UpdateCursorOverlay();
            }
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
            // WPF 图层间换算可能把零坐标变成约 -1e-13，忽略远小于一个像素的舍入误差。
            const double EDGE_TOLERANCE = 0.000001;
            if (!dragging && (pixelX < -EDGE_TOLERANCE || pixelY < -EDGE_TOLERANCE ||
                pixelX >= width || pixelY >= height))
                return false;

            x = (float)Math.Min(1, Math.Max(0, pixelX / Math.Max(1, width - 1)));
            y = (float)Math.Min(1, Math.Max(0, pixelY / Math.Max(1, height - 1)));
            return true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!RemoteImage.IsMouseCaptured && IsWithinScrollBar(e.OriginalSource))
                return;
            TryAutoPanViewport(e);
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
            if (IsWithinScrollBar(e.OriginalSource))
                return;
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

            PressRemoteButton(e.ChangedButton);
        }

        private void PressRemoteButton(MouseButton button)
        {
            bool left = button == MouseButton.Left;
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

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            base.OnPreviewMouseWheel(e);
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                AdjustZoomByWheel(e.Delta);
                return;
            }
            if (IsWithinScrollBar(e.OriginalSource))
                return;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && !IsFitMode())
            {
                e.Handled = true;
                ScrollViewportByWheel(e.Delta);
                return;
            }
            // 1:1/缩放时 ScrollViewer 会截走普通滚轮；默认仍把滚轮转发给远程应用，
            // 本地平移用 Shift+滚轮、滚动条或鼠标靠近边缘自动平移。
            if (TrySendPointer(e))
            {
                _client.QueueCommand(ProtocolFrame.CreateMouseWheel(e.Delta));
                e.Handled = true;
            }
        }

        private void ScrollViewportByWheel(int delta)
        {
            if (delta == 0)
                return;
            double step = -delta / 120.0 * 60.0;
            double offset = Math.Max(0, Math.Min(Viewport.ScrollableHeight,
                Viewport.VerticalOffset + step));
            Viewport.ScrollToVerticalOffset(offset);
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
            _pointerTimer.Stop();
            ReleaseRemoteButtons();
            StopSessionWorkers();
            lock (_pendingFrameLock)
            {
                ClearBatchQueueLocked();
                _pendingFrame?.Owner?.ReleaseImage();
                _pendingFrame = null;
                Monitor.PulseAll(_pendingFrameLock);
            }
            _tileVersions = null;
            _tileLossy = null;
            _fullFrameReceived = null;
            _rowStagingPixels = null;
            _hasTileBase = false;
            _fullFrameInProgress = false;
            Interlocked.Exchange(ref _fullFrameStartedTicks, 0);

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
