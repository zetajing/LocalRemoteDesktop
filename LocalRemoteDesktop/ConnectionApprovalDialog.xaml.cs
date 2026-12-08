using System;
using System.Windows;
using System.Windows.Threading;
using LocalRemoteDesktop.Models;

namespace LocalRemoteDesktop
{
    /// <summary>
    /// 被控端的接入确认窗口。关闭窗口、按 Esc 或倒计时结束都按「拒绝」处理，
    /// 保证申请方不会因为没人操作而一直挂着。
    /// </summary>
    public partial class ConnectionApprovalDialog : Window
    {
        private const int CountdownSeconds = 30;

        private readonly DispatcherTimer _countdownTimer;
        private int _remainingSeconds = CountdownSeconds;

        /// <summary>用户的选择。窗口关闭前有效。</summary>
        public SessionVerdict Verdict { get; private set; } = SessionVerdict.Deny;

        public ConnectionApprovalDialog(string remoteAddress)
        {
            InitializeComponent();
            RemoteAddressText.Text = string.IsNullOrWhiteSpace(remoteAddress)
                ? "未知设备"
                : remoteAddress;

            UpdateCountdownText();
            _countdownTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _countdownTimer.Tick += OnCountdownTick;
            _countdownTimer.Start();

            Closed += (s, e) => _countdownTimer.Stop();
            Loaded += (s, e) => Activate();
        }

        private void OnCountdownTick(object sender, EventArgs e)
        {
            _remainingSeconds--;
            if (_remainingSeconds <= 0)
            {
                _countdownTimer.Stop();
                Verdict = SessionVerdict.Deny;
                Close();
                return;
            }

            UpdateCountdownText();
        }

        private void UpdateCountdownText()
        {
            CountdownText.Text = $"若无操作，{_remainingSeconds} 秒后自动拒绝。";
        }

        private void OnApprove(object sender, RoutedEventArgs e)
        {
            Finish(SessionVerdict.Approve);
        }

        private void OnApproveViewOnly(object sender, RoutedEventArgs e)
        {
            Finish(SessionVerdict.ApproveViewOnly);
        }

        private void OnDeny(object sender, RoutedEventArgs e)
        {
            Finish(SessionVerdict.Deny);
        }

        private void Finish(SessionVerdict verdict)
        {
            Verdict = verdict;
            _countdownTimer.Stop();
            Close();
        }
    }
}
