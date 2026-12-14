using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Utils;

namespace LocalRemoteDesktop
{
    public partial class App : Application
    {
        private const int DefaultPort = 8932;
        public static System.Drawing.Icon AppIcon { get; private set; }

        private ServerRunner _serverRunner;
        private System.Windows.Forms.NotifyIcon _trayIcon;
        private System.Windows.Forms.ContextMenuStrip _trayMenu;
        private SingleInstanceGuard _instanceGuard;
        private int _jpegQuality = ScreenCapture.DefaultJpegQuality;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            var args = e.Args ?? new string[0];
            bool autoStart = args.Contains("--autostart", StringComparer.OrdinalIgnoreCase);

            // 单实例：已有实例时直接退出，避免去抢已被占用的监听端口。
            _instanceGuard = new SingleInstanceGuard();
            if (!_instanceGuard.TryAcquire())
            {
                MessageBox.Show(
                    "LocalRemoteDesktop 已经在运行了，请查看任务栏右下角的托盘图标。",
                    "已经运行",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                _instanceGuard = null;
                Shutdown();
                return;
            }

            // 全局未处理异常捕获
            DispatcherUnhandledException += (s, args2) =>
            {
                MessageBox.Show($"发生未处理错误:\n{args2.Exception.Message}",
                    "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                args2.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, args2) =>
            {
                var ex = args2.ExceptionObject as Exception;
                MessageBox.Show($"后台线程发生未处理异常:\n{ex?.Message}\n\n进程将退出。",
                    "严重错误", MessageBoxButton.OK, MessageBoxImage.Error);
            };

            // 自动启动被控端（后台监听，局域网明文直连）
            _serverRunner = new ServerRunner();
            try
            {
                _serverRunner.Start(DefaultPort, _jpegQuality);
            }
            catch (Exception ex)
            {
                // 端口被占用等启动失败必须明确告知，而不是抛到全局处理器变成「未知错误」。
                MessageBox.Show(
                    $"启动监听失败：{ex.Message}\n\n" +
                    $"可以在命令行用 netstat -ano | findstr :{DefaultPort} 查出占用端口的进程。",
                    "启动失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                _serverRunner.Dispose();
                _serverRunner = null;
                _instanceGuard?.Dispose();
                _instanceGuard = null;
                Shutdown();
                return;
            }

            // 生成动态图标
            GenerateIcon();

            // 创建托盘
            SetupTray();

            // 非自启模式才弹窗提示
            if (!autoStart)
            {
                _trayIcon.ShowBalloonTip(3000, "LocalRemoteDesktop",
                    $"已启动，端口 {DefaultPort}\n右键托盘图标连接远程电脑",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
        }

        private void SetupTray()
        {
            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = AppIcon,
                Text = $"LocalRemoteDesktop (端口 {DefaultPort})",
                Visible = true
            };

            _trayIcon.MouseClick += (s, ev) =>
            {
                if (ev.Button == System.Windows.Forms.MouseButtons.Left)
                    PromptConnect();
            };

            _trayMenu = new System.Windows.Forms.ContextMenuStrip();
            BuildMenu();
            _trayIcon.ContextMenuStrip = _trayMenu;
        }

        /// <summary>画质档位。数值是 JPEG 质量，标签里注明相对 80 的体积变化。</summary>
        private static readonly int[] JpegQualityPresets = { 60, 75, 85, 90, 95 };

        private static string DescribeQuality(int quality)
        {
            switch (quality)
            {
                case 60: return "60 省带宽（约 80%）";
                case 75: return "75 偏省（约 94%）";
                case 85: return "85 推荐（默认）";
                case 90: return "90 清晰（约 +20% 带宽）";
                case 95: return "95 最高（约 +40% 带宽）";
                default: return quality.ToString();
            }
        }

        private void ApplyJpegQuality(int quality)
        {
            _jpegQuality = quality;
            _serverRunner?.SetJpegQuality(quality);
            _trayIcon?.ShowBalloonTip(2000, "LocalRemoteDesktop",
                $"画质已切换为 {quality}，下一帧生效。",
                System.Windows.Forms.ToolTipIcon.Info);
        }

        private void BuildMenu()
        {
            _trayMenu.Items.Clear();
            _trayIcon.Text = $"LocalRemoteDesktop (端口 {DefaultPort})";

            _trayMenu.Items.Add("🔗 连接远程电脑...", null, (s, ev) => PromptConnect());

            var recent = ConnectionHistory.Load();
            if (recent.Count > 0)
            {
                var recentMenu = new System.Windows.Forms.ToolStripMenuItem("📋 最近连接");
                foreach (var h in recent)
                {
                    var item = new System.Windows.Forms.ToolStripMenuItem($"{h.Ip}:{h.Port}");
                    var ip = h.Ip;
                    var port = h.Port;
                    item.Click += (s2, ev2) => PromptConnect(ip, port);
                    recentMenu.DropDownItems.Add(item);
                }
                _trayMenu.Items.Add(recentMenu);
            }

            _trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

            var localIp = GetLocalIp();
            if (!string.IsNullOrEmpty(localIp))
            {
                var ipItem = new System.Windows.Forms.ToolStripMenuItem($"🖥 本机: {localIp}:{DefaultPort}");
                ipItem.Enabled = false;
                _trayMenu.Items.Add(ipItem);
            }

            _trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

            var qualityMenu = new System.Windows.Forms.ToolStripMenuItem("🎨 画质");
            foreach (var quality in JpegQualityPresets)
            {
                var level = quality;
                var item = new System.Windows.Forms.ToolStripMenuItem(
                    (level == _jpegQuality ? "✅ " : "    ") + DescribeQuality(level))
                {
                    Checked = level == _jpegQuality
                };
                item.Click += (s, ev) =>
                {
                    ApplyJpegQuality(level);
                    BuildMenu();
                    _trayIcon.ContextMenuStrip = _trayMenu;
                };
                qualityMenu.DropDownItems.Add(item);
            }
            _trayMenu.Items.Add(qualityMenu);

            _trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

            bool autoStartOn = IsAutoStartEnabled();
            var autoStartItem = new System.Windows.Forms.ToolStripMenuItem(
                autoStartOn ? "✅ 开机自启" : "☐ 开机自启");
            autoStartItem.Click += (s, ev) =>
            {
                ToggleAutoStart();
                BuildMenu();
                _trayIcon.ContextMenuStrip = _trayMenu;
            };
            _trayMenu.Items.Add(autoStartItem);

            _trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            _trayMenu.Items.Add("退出", null, (s, ev) =>
            {
                _trayIcon.Visible = false;
                _serverRunner?.Dispose();
                Shutdown();
            });
        }

        private void PromptConnect(string initialHost = null, int? initialPort = null)
        {
            Dispatcher.Invoke(() =>
            {
                var dialog = new ConnectDialog(initialHost, initialPort ?? DefaultPort);
                if (dialog.ShowDialog() == true)
                {
                    ConnectTo(dialog.Host, dialog.Port);
                }
            });
        }

        private void ConnectTo(string host, int port)
        {
            ConnectionHistory.Add(host, port);

            Dispatcher.Invoke(() =>
            {
                var clientWindow = new ClientWindow(host, port);
                clientWindow.Show();
            });
        }

        private static string GetLocalIp()
        {
            try
            {
                var host = Dns.GetHostEntry(Dns.GetHostName());
                return host.AddressList
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                    ?.ToString();
            }
            catch { return "127.0.0.1"; }
        }

        private static void GenerateIcon()
        {
            try
            {
                int size = 32;
                using (var bmp = new System.Drawing.Bitmap(size, size))
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);

                    // 绿色渐变圆形背景
                    var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new System.Drawing.Point(0, 0), new System.Drawing.Point(size, size),
                        System.Drawing.Color.FromArgb(0x00, 0xC8, 0x53),  // 浅绿
                        System.Drawing.Color.FromArgb(0x1B, 0x5E, 0x20)); // 深绿
                    g.FillEllipse(brush, 2, 2, size - 4, size - 4);

                    // 白色 "MR" 文字
                    using (var font = new System.Drawing.Font("Arial", 14, System.Drawing.FontStyle.Bold))
                    using (var sf = new System.Drawing.StringFormat
                    {
                        Alignment = System.Drawing.StringAlignment.Center,
                        LineAlignment = System.Drawing.StringAlignment.Center
                    })
                    {
                        g.DrawString("MR", font, System.Drawing.Brushes.White, new System.Drawing.RectangleF(2, 2, size - 4, size - 4), sf);
                    }

                    // 生成图标
                    AppIcon = System.Drawing.Icon.FromHandle(bmp.GetHicon());
                }
            }
            catch
            {
                // 失败时用默认
                try
                {
                    AppIcon = System.Drawing.Icon.ExtractAssociatedIcon(
                        System.Reflection.Assembly.GetExecutingAssembly().Location);
                }
                catch { }
            }
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    return key?.GetValue("LocalRemoteDesktop") != null;
                }
            }
            catch { return false; }
        }

        private static void ToggleAutoStart()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (key.GetValue("LocalRemoteDesktop") != null)
                        key.DeleteValue("LocalRemoteDesktop");
                    else
                        key.SetValue("LocalRemoteDesktop",
                            $"\"{System.Reflection.Assembly.GetExecutingAssembly().Location}\" --autostart");
                }
            }
            catch { }
        }

        private void OnExit(object sender, ExitEventArgs e)
        {
            _serverRunner?.Dispose();
            _trayIcon?.Dispose();
            _instanceGuard?.Dispose();
            _instanceGuard = null;
        }
    }
}
