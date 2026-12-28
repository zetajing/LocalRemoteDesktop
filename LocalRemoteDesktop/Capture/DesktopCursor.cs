using System;
using System.Runtime.InteropServices;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>读取当前系统光标位置和显示状态。用于独立于屏幕编码的低延迟远端光标通道。</summary>
    internal static class DesktopCursor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        private const int CURSOR_SHOWING = 0x0001;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll", EntryPoint = "GetCursorInfo", SetLastError = true)]
        private static extern bool GetCursorInfoNative(ref CURSORINFO info);

        [DllImport("user32.dll")]
        private static extern int ShowCursor(bool show);

        /// <summary>
        /// 临时调整调用线程的光标显示计数。无论返回值正负，每次减少都必须配对恢复。
        /// </summary>
        internal sealed class GdiCursorSuppressor : IDisposable
        {
            private bool _needsRestore;
            public GdiCursorSuppressor()
            {
                ShowCursor(false);
                _needsRestore = true;
            }
            public void Dispose()
            {
                if (!_needsRestore)
                    return;
                ShowCursor(true);
                _needsRestore = false;
            }
        }

        /// <summary>获取光标屏幕物理像素坐标与是否显示；失败返回 false。</summary>
        internal static bool TryGet(out int x, out int y, out bool visible)
        {
            x = 0;
            y = 0;
            visible = false;
            if (!GetCursorPos(out POINT point))
                return false;
            x = point.X;
            y = point.Y;
            var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfoNative(ref info))
                visible = (info.flags & CURSOR_SHOWING) != 0;
            else
                visible = true;
            return true;
        }
    }
}
