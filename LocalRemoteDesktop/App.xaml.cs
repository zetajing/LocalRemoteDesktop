using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Utils;

namespace LocalRemoteDesktop
{
    /// <summary>
    /// 程序入口。启动后显示主窗口，同时后台监听局域网连接。
    ///
    /// 不使用托盘图标：托盘在某些 Windows 11 环境里不显示新图标，
    /// 一旦不可见程序就变成「在跑但没法操作」，所以改为显式窗口。
    /// </summary>
    public partial class App : Application
    {
        internal const int DefaultPort = 8932;
        internal static readonly string DisplayVersion = typeof(App).Assembly.GetName().Version.ToString(3);

        private ServerRunner _serverRunner;
        private SingleInstanceGuard _instanceGuard;
        private MainWindow _mainWindow;
        private int _jpegQuality = ScreenCapture.DefaultJpegQuality;
        private AppSettings _settings;

        internal int JpegQuality => _jpegQuality;
        internal AppSettings Settings => _settings;

        /// <summary>画质档位。数值是 JPEG 质量。</summary>
        internal static readonly int[] JpegQualityPresets = { 60, 75, 85, 90, 95 };

        internal static string DescribeQuality(int quality)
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

        internal bool IsListening => _serverRunner != null;

        /// <summary>当前连进来的控制端地址；没有连接时为 null。</summary>
        internal string CurrentClientAddress => _serverRunner?.CurrentClientAddress;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            _settings = AppSettings.Load();
            _jpegQuality = _settings.LegacyJpegQuality;

            var args = e.Args ?? new string[0];
            bool autoStart = args.Contains("--autostart", StringComparer.OrdinalIgnoreCase);

            // 单实例：已有实例时提示并退出，避免去抢已被占用的监听端口。
            _instanceGuard = new SingleInstanceGuard();
            if (!_instanceGuard.TryAcquire())
            {
                MessageBox.Show(
                    "LocalRemoteDesktop 已经在运行了。",
                    "已经运行",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                _instanceGuard = null;
                Shutdown();
                return;
            }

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

            StartServer();

            _mainWindow = new MainWindow(this);
            MainWindow = _mainWindow;
            _mainWindow.Show();

            // 自启时不抢焦点，避免开机后弹窗挡在桌面前面。
            if (autoStart)
                _mainWindow.WindowState = WindowState.Minimized;
        }

        /// <summary>启动监听。失败时给出可操作的提示并退出。</summary>
        private void StartServer()
        {
            _serverRunner = new ServerRunner();
            try
            {
                _serverRunner.Start(DefaultPort, _jpegQuality, 0,
                    _settings.HighJpegQuality, _settings.StaticRefreshMilliseconds);
            }
            catch (Exception ex)
            {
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
            }
        }

        internal void PromptConnect(string initialHost = null, int? initialPort = null)
        {
            var dialog = new ConnectDialog(initialHost, initialPort ?? DefaultPort)
            {
                Owner = _mainWindow
            };

            if (dialog.ShowDialog() != true)
                return;

            ConnectionHistory.Add(dialog.Host, dialog.Port);
            var clientWindow = new ClientWindow(dialog.Host, dialog.Port);
            clientWindow.Show();
        }

        internal void ApplyJpegQuality(int quality)
        {
            _jpegQuality = quality;
            if (_settings != null)
            {
                _settings.LegacyJpegQuality = quality;
                _settings.Save();
            }
            _serverRunner?.SetJpegQuality(quality);
        }

        internal static string GetLocalAddressText()
        {
            try
            {
                // 带默认网关的网卡优先，标明网卡名称，避免把 VMware 等虚拟地址当成 WLAN。
                var addresses = GetLocalAddresses();
                if (addresses.Length == 0)
                    return "未检测到局域网地址";

                return string.Join("\n", addresses.Select(item =>
                    $"{item.address}:{DefaultPort}  ({item.name})"));
            }
            catch (NetworkInformationException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] 读取网卡失败：{ex.Message}");
                return "无法读取网卡地址";
            }
        }

        private static (IPAddress address, string name)[] GetLocalAddresses()
        {
            var addresses = new System.Collections.Generic.List<(IPAddress address, string name)>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var properties = adapter.GetIPProperties();
                bool hasGateway = properties.GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork);
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    if (hasGateway)
                        addresses.Insert(0, (unicast.Address, adapter.Name));
                    else
                        addresses.Add((unicast.Address, adapter.Name));
                }
            }
            return addresses.ToArray();
        }

        internal string GetLoopWarning(string host, int port)
        {
            if (port != DefaultPort)
                return null;

            const string SELF_WARNING = "这是本机地址，会重复显示自己的桌面。请输入另一台电脑的局域网地址。";
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return SELF_WARNING;

            if (!IPAddress.TryParse(host, out var target))
                return null;

            if (IPAddress.IsLoopback(target) || target.Equals(IPAddress.Any))
                return SELF_WARNING;

            try
            {
                if (GetLocalAddresses().Any(item => item.address.Equals(target)))
                    return SELF_WARNING;
            }
            catch (NetworkInformationException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] 本机地址检查失败：{ex.Message}");
            }

            return GetReverseConnectionWarning(target.ToString(), CurrentClientAddress);
        }

        internal static string GetReverseConnectionWarning(string target, string incomingClient)
        {
            // 连接进来的端口是临时端口，只比较完整 IPv4 地址。
            if (incomingClient != null && incomingClient.StartsWith(target + ":", StringComparison.Ordinal))
                return $"电脑 {target} 正在查看本机。请先在对方的远程窗口按 Esc 断开，再反向连接。";
            return null;
        }

        internal static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    return key?.GetValue("LocalRemoteDesktop") != null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[App] IsAutoStartEnabled failed: {ex.Message}");
                return false;
            }
        }

        internal static void SetAutoStart(bool enabled)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null)
                        return;

                    if (enabled)
                    {
                        key.SetValue("LocalRemoteDesktop",
                            $"\"{System.Reflection.Assembly.GetExecutingAssembly().Location}\" --autostart");
                    }
                    else
                    {
                        key.DeleteValue("LocalRemoteDesktop", false);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[App] SetAutoStart failed: {ex.Message}");
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _serverRunner?.Dispose();
            Utils.FrameDiagnostics.Flush();
            _instanceGuard?.Dispose();
            _instanceGuard = null;
            base.OnExit(e);
        }
    }
}
