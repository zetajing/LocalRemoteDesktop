using System;
using System.Threading;

namespace LocalRemoteDesktop.Utils
{
    // 每个端点复用一个 STA，仅保留最新的远程文本。系统剪贴板阻塞时不再创建新线程。
    internal sealed class ClipboardWorker : IDisposable
    {
        internal const int MaxTextBytes = 1024 * 1024;
        private readonly object _sync = new object();
        private readonly Func<long> _getSession;
        private readonly Action<long, byte[]> _send;
        private readonly Thread _worker;
        private volatile bool _stopped;
        private string _pending;
        private long _pendingSession;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        internal ClipboardWorker(Func<long> getSession, Action<long, byte[]> send)
        {
            _getSession = getSession;
            _send = send;
            _worker = new Thread(Run) { IsBackground = true, Name = "ClipboardSync" };
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }

        internal void Receive(byte[] payload)
        {
            long session = _getSession();
            if (session == 0 || payload.Length == 0 || payload.Length > MaxTextBytes)
                return;
            lock (_sync)
            {
                _pendingSession = session;
                _pending = System.Text.Encoding.UTF8.GetString(payload);
                Monitor.Pulse(_sync);
            }
        }

        private void Run()
        {
            uint sequence = 0;
            string previous = null;
            long lastSession = 0;
            while (!_stopped)
            {
                try
                {
                    string incoming;
                    long owner;
                    lock (_sync)
                    {
                        if (_pending == null && !_stopped)
                            Monitor.Wait(_sync, 500);
                        owner = _pendingSession;
                        incoming = _pending;
                        _pending = null;
                    }

                    long session = _getSession();
                    if (_stopped || session == 0)
                        continue;
                    if (session != lastSession)
                    {
                        lastSession = session;
                        previous = null;
                        sequence = 0;
                    }
                    if (incoming != null && owner == session && incoming != previous)
                    {
                        if (ClipboardHelper.TrySetText(incoming))
                            previous = incoming;
                        else
                            FrameDiagnostics.RecordEvent("剪贴板被占用，写入失败");
                    }

                    uint current = GetClipboardSequenceNumber();
                    if (current != 0 && current == sequence)
                        continue;
                    if (!ClipboardHelper.TryGetText(out string text))
                        continue;

                    sequence = current;
                    if (string.IsNullOrEmpty(text) || text == previous)
                        continue;
                    if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
                    {
                        FrameDiagnostics.RecordEvent("剪贴板超过 1 MiB，跳过本次同步");
                        continue;
                    }
                    previous = text;
                    if (!_stopped && _getSession() == session)
                        _send(session, System.Text.Encoding.UTF8.GetBytes(text));
                }
                catch (Exception ex)
                {
                    FrameDiagnostics.RecordEvent("剪贴板同步失败：" + ex.GetType().Name);
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _stopped = true;
                _pending = null;
                Monitor.PulseAll(_sync);
            }
            if (Thread.CurrentThread != _worker && !_worker.Join(500))
                FrameDiagnostics.RecordEvent("剪贴板线程仍在退出，停止接收新任务");
        }
    }

    internal static class ClipboardHelper
    {
        private static readonly object SyncRoot = new object();

        public static bool TrySetText(string text, int attempts = 8, int delayMilliseconds = 40)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            lock (SyncRoot)
            {
                for (var attempt = 0; attempt < attempts; attempt++)
                {
                    try
                    {
                        System.Windows.Forms.Clipboard.SetText(
                            text, System.Windows.Forms.TextDataFormat.UnicodeText);
                        return true;
                    }
                    catch (System.Runtime.InteropServices.ExternalException)
                    {
                        // 其他进程暂时持有剪贴板，稍后重试。
                    }
                    catch (InvalidOperationException)
                    {
                        // 剪贴板当前不可用，稍后重试。
                    }

                    if (attempt + 1 < attempts)
                        Thread.Sleep(delayMilliseconds);
                }
            }

            return false;
        }

        public static bool TryGetText(out string text, int attempts = 4, int delayMilliseconds = 30)
        {
            text = null;

            lock (SyncRoot)
            {
                for (var attempt = 0; attempt < attempts; attempt++)
                {
                    try
                    {
                        if (!System.Windows.Forms.Clipboard.ContainsText())
                            return false;

                        text = System.Windows.Forms.Clipboard.GetText(
                            System.Windows.Forms.TextDataFormat.UnicodeText);
                        return true;
                    }
                    catch (System.Runtime.InteropServices.ExternalException ex)
                    {
                        if (attempt + 1 == attempts)
                            FrameDiagnostics.RecordEvent("读取剪贴板失败：" + ex.GetType().Name);
                    }
                    catch (InvalidOperationException ex)
                    {
                        if (attempt + 1 == attempts)
                            FrameDiagnostics.RecordEvent("读取剪贴板失败：" + ex.GetType().Name);
                    }

                    if (attempt + 1 < attempts)
                        Thread.Sleep(delayMilliseconds);
                }
            }

            return false;
        }
    }
}
