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
        /// GDI 截图会把系统光标烤进位图，与客户端光标叠加层形成双光标。
        /// 截图期间临时隐藏光标，结束后立即恢复（DXGI 采集本身不含光标，无需此操作）。
        /// </summary>
        internal sealed class GdiCursorSuppressor : IDisposable
        {
            private bool _hidden;
            public GdiCursorSuppressor()
            {
                _hidden = ShowCursor(false) < 0;
            }
            public void Dispose()
            {
                if (_hidden)
                    ShowCursor(true);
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
