using System;
using System.Linq;
using System.Net;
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

        private ServerRunner _serverRunner;
        private SingleInstanceGuard _instanceGuard;
        private MainWindow _mainWindow;
        private int _jpegQuality = ScreenCapture.DefaultJpegQuality;

        internal int JpegQuality => _jpegQuality;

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
                _serverRunner.Start(DefaultPort, _jpegQuality);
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
            _serverRunner?.SetJpegQuality(quality);
        }

        internal static string GetLocalAddressText()
        {
            var addresses = GetLocalIPv4Addresses();
            if (addresses.Length == 0)
                return "未检测到局域网地址";

            return string.Join("\n", addresses.Select(a => $"{a}:{DefaultPort}"));
        }

        private static string[] GetLocalIPv4Addresses()
        {
            try
            {
                return Dns.GetHostEntry(Dns.GetHostName())
                    .AddressList
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork &&
                                !IPAddress.IsLoopback(a))
                    .Select(a => a.ToString())
                    .ToArray();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[App] GetLocalIPv4Addresses failed: {ex.Message}");
                return Array.Empty<string>();
            }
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
            _instanceGuard?.Dispose();
            _instanceGuard = null;
            base.OnExit(e);
        }
    }
}
