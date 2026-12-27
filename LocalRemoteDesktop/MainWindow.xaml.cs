using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Utils;

namespace LocalRemoteDesktop
{
    /// <summary>
    /// 主窗口。托盘不可用时由它承载全部操作：查看本机地址、发起连接、
    /// 调整画质、开关开机自启。
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly App _app;
        private bool _suppressEvents;

        internal MainWindow(App app)
        {
            InitializeComponent();
            Title = $"LocalRemoteDesktop {App.DisplayVersion} — 局域网远程桌面";
            _app = app;

            LoadQualityOptions();
            LoadRecentConnections();
            RefreshState();

            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            timer.Tick += (s, e) => RefreshState();
            timer.Start();
        }

        private void LoadQualityOptions()
        {
            _suppressEvents = true;
            foreach (var quality in App.JpegQualityPresets)
            {
                QualityCombo.Items.Add(new ComboBoxItem
                {
                    Content = App.DescribeQuality(quality),
                    Tag = quality
                });
            }

            SelectQuality(_app.JpegQuality);
            _suppressEvents = false;
        }

        private void SelectQuality(int quality)
        {
            foreach (ComboBoxItem item in QualityCombo.Items)
            {
                if ((int)item.Tag == quality)
                {
                    QualityCombo.SelectedItem = item;
                    return;
                }
            }
        }

        private void LoadRecentConnections()
        {
            RecentCombo.Items.Clear();
            var recent = ConnectionHistory.Load();
            if (recent.Count == 0)
            {
                RecentPanel.Visibility = Visibility.Collapsed;
                return;
            }

            RecentPanel.Visibility = Visibility.Visible;
            foreach (var entry in recent)
                RecentCombo.Items.Add($"{entry.Ip}:{entry.Port}");
        }

        private void RefreshState()
        {
            var isListening = _app.IsListening;
            StatusValue.Text = isListening ? $"监听中（端口 {App.DefaultPort}）" : "未监听";
            StatusValue.Foreground = isListening
                ? System.Windows.Media.Brushes.SeaGreen
                : System.Windows.Media.Brushes.Firebrick;

            AddressValue.Text = App.GetLocalAddressText();

            var client = _app.CurrentClientAddress;
            ClientValue.Text = string.IsNullOrEmpty(client) ? "无" : client;

            _suppressEvents = true;
            AutoStartCheck.IsChecked = App.IsAutoStartEnabled();
            _suppressEvents = false;
        }

        private void OnConnect(object sender, RoutedEventArgs e)
        {
            _app.PromptConnect();
        }

        private void OnRecentSelected(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || RecentCombo.SelectedIndex < 0)
                return;

            var text = RecentCombo.SelectedItem as string;
            if (string.IsNullOrEmpty(text))
                return;

            var parts = text.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[1], out var port))
                return;

            RecentCombo.SelectedIndex = -1;
            _app.PromptConnect(parts[0], port);
        }

        private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || !(QualityCombo.SelectedItem is ComboBoxItem item))
                return;

            if (item.Tag is int quality)
                _app.ApplyJpegQuality(quality);
        }

        private void OnAutoStartToggled(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents)
                return;

            var wanted = AutoStartCheck.IsChecked == true;
            if (wanted != App.IsAutoStartEnabled())
                App.SetAutoStart(wanted);

            RefreshState();
        }

        private void OnExitClicked(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }
    }
}
