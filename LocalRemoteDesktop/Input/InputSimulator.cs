using System;
using System.Runtime.InteropServices;

namespace LocalRemoteDesktop.Input
{
    /// <summary>
    /// 模拟鼠标键盘输入 (调用 Win32 API)
    /// </summary>
    public static class InputSimulator
    {
        #region Win32 API 导入

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        private static extern uint MapVirtualKey(uint code, uint mapType);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern short GetAsyncKeyState(int vKey);

        #endregion

        #region 结构定义

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public int type; // 0=鼠标, 1=键盘
            public INPUTUNION u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        #endregion

        #region 常量

        private const int INPUT_MOUSE = 0;
        private const int INPUT_KEYBOARD = 1;

        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;

        private const uint KEYEVENTF_KEYDOWN = 0x0000;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint MAPVK_VK_TO_VSC_EX = 4;

        #endregion

        /// <summary>
        /// 移动鼠标到指定归一化坐标 (0.0-1.0)。
        /// 必须传入采集所用显示器的边界，否则非主屏会话会按主屏尺寸换算，光标落在错误的显示器上。
        /// </summary>
        public static void MoveMouse(float normX, float normY, System.Drawing.Rectangle screenBounds)
        {
            if (!TryMoveMouse(normX, normY, screenBounds))
                System.Diagnostics.Debug.WriteLine("[Input] 鼠标定位失败，目标未确认");
        }

        internal static bool TryMoveMouse(float normX, float normY, System.Drawing.Rectangle screenBounds)
        {
            if (!TryGetPointerTarget(normX, normY, screenBounds, out var target))
                return false;

            // 系统可能限制指针活动区域，成功返回后仍需核对实际坐标。
            return SetCursorPos(target.X, target.Y) && GetCursorPos(out POINT actual) &&
                actual.X == target.X && actual.Y == target.Y;
        }

        internal static bool TryGetPointerTarget(float normX, float normY, System.Drawing.Rectangle screenBounds,
            out System.Drawing.Point target)
        {
            target = default;
            if (screenBounds.Width <= 0 || screenBounds.Height <= 0 ||
                float.IsNaN(normX) || float.IsNaN(normY) || normX < 0 || normY < 0 || normX > 1 || normY > 1)
                return false;

            // 先换算屏内像素，再加上显示器原点。左侧和上方副屏的原点可以为负。
            int pixelX = screenBounds.X + (int)Math.Round(normX * (screenBounds.Width - 1));
            int pixelY = screenBounds.Y + (int)Math.Round(normY * (screenBounds.Height - 1));
            target = new System.Drawing.Point(pixelX, pixelY);
            return true;
        }

        /// <summary>鼠标左键按下</summary>
        public static void MouseLeftDown()
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_LEFTDOWN,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        /// <summary>鼠标左键释放</summary>
        public static void MouseLeftUp()
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_LEFTUP,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        /// <summary>鼠标右键按下</summary>
        public static void MouseRightDown()
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_RIGHTDOWN,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        /// <summary>鼠标右键释放</summary>
        public static void MouseRightUp()
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_RIGHTUP,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        /// <summary>鼠标滚轮 (正=向上, 负=向下, 限定范围)</summary>
        public static void MouseWheel(int delta)
        {
            delta = Math.Max(-1200, Math.Min(1200, delta));
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = (uint)delta,
                        dwFlags = MOUSEEVENTF_WHEEL,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        /// <summary>按下被控端虚拟键。</summary>
        public static void KeyDown(int virtualKey)
        {
            SendKeyboardInput(virtualKey, KEYEVENTF_KEYDOWN);
        }

        /// <summary>释放被控端虚拟键。</summary>
        public static void KeyUp(int virtualKey)
        {
            SendKeyboardInput(virtualKey, KEYEVENTF_KEYUP);
        }

        private static void SendKeyboardInput(int virtualKey, uint flags)
        {
            if (virtualKey <= 0 || virtualKey > 255)
                return;

            // 按被控端布局补齐扫描码，E0 前缀用于区分方向键、右 Ctrl 等扩展键。
            uint scan = MapVirtualKey((uint)virtualKey, MAPVK_VK_TO_VSC_EX);
            if ((scan & 0xFF00) == 0xE000)
                flags |= KEYEVENTF_EXTENDEDKEY;

            var input = new INPUT { type = INPUT_KEYBOARD };
            input.u.ki.wVk = (ushort)virtualKey;
            input.u.ki.wScan = (ushort)(scan & 0xFF);
            input.u.ki.dwFlags = flags;
            if (SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) != 1)
            {
                // 不记录具体键值，避免日志包含用户输入。
                int error = Marshal.GetLastWin32Error();
                Utils.FrameDiagnostics.RecordEvent($"键盘输入未被系统接收，Win32 错误码 {error}");
            }
        }
    }
}
