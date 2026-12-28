using System;
using System.Collections.Generic;

namespace LocalRemoteDesktop.Input
{
    /// <summary>
    /// 记录某个远程会话已经按下的键和鼠标按钮。
    ///
    /// 控制端在断线、切会话或被拒绝时无法再补发 KeyUp/MouseUp，被控端会残留按下状态
    /// （拖拽一直粘着、Shift 卡住）。因此按下状态必须由被控端自己记账，
    /// 在会话结束时统一释放。
    /// </summary>
    public sealed class InputSession
    {
        private const int MaxTrackedKeys = 256;

        private readonly HashSet<int> _pressedKeys = new HashSet<int>();
        private readonly HashSet<MouseButtonKind> _pressedButtons = new HashSet<MouseButtonKind>();
        private readonly object _syncRoot = new object();

        public enum MouseButtonKind
        {
            Left,
            Right,
        }

        public void KeyDown(int virtualKey)
        {
            lock (_syncRoot)
            {
                if (_pressedKeys.Count >= MaxTrackedKeys && !_pressedKeys.Contains(virtualKey))
                    return;

                _pressedKeys.Add(virtualKey);
            }

            InputSimulator.KeyDown(virtualKey);
        }

        public void KeyUp(int virtualKey)
        {
            lock (_syncRoot)
                _pressedKeys.Remove(virtualKey);

            InputSimulator.KeyUp(virtualKey);
        }

        internal bool PointerBlocked { get; private set; }
        internal bool IsDragging
        {
            get
            {
                lock (_syncRoot)
                    return _pressedButtons.Count > 0;
            }
        }
        // 仅供同一输入线程记录点击区域的发送优先级，不用于注入键鼠。
        internal float PointerX { get; private set; } = float.NaN;
        internal float PointerY { get; private set; } = float.NaN;

        internal void MovePointer(float x, float y, System.Drawing.Rectangle bounds)
        {
            bool moved = InputSimulator.TryMoveMouse(x, y, bounds);
            if (!moved && !PointerBlocked)
                System.Diagnostics.Debug.WriteLine("[Input] 定位失败，暂停点击和滚轮，等待下一次有效定位");
            PointerBlocked = !moved;
            PointerX = x;
            PointerY = y;
        }

        public void MouseDown(MouseButtonKind button)
        {
            if (PointerBlocked)
                return;
            lock (_syncRoot)
                _pressedButtons.Add(button);

            SimulateButton(button, isDown: true);
        }

        public void MouseUp(MouseButtonKind button)
        {
            // 定位失败也要释放已经按下的按钮，未受理的按下则不补发松开。
            lock (_syncRoot)
            {
                if (!_pressedButtons.Remove(button))
                    return;
            }

            SimulateButton(button, isDown: false);
        }

        /// <summary>
        /// 释放本会话记录的全部按下状态。可重复调用；不抛异常。
        /// 返回是否真的释放了东西，便于上层决定要不要记日志。
        /// </summary>
        public bool ReleaseAll()
        {
            int[] keysToRelease;
            MouseButtonKind[] buttonsToRelease;

            lock (_syncRoot)
            {
                if (_pressedKeys.Count == 0 && _pressedButtons.Count == 0)
                    return false;

                keysToRelease = new int[_pressedKeys.Count];
                _pressedKeys.CopyTo(keysToRelease);
                _pressedKeys.Clear();

                buttonsToRelease = new MouseButtonKind[_pressedButtons.Count];
                _pressedButtons.CopyTo(buttonsToRelease);
                _pressedButtons.Clear();
            }

            // 顺序：先松开鼠标按钮，再松键。拖拽中的 MouseUp 依赖已按下的键（如 Shift），
            // 反过来会让资源管理器把松开事件当成普通点击。
            foreach (var button in buttonsToRelease)
            {
                try
                {
                    SimulateButton(button, isDown: false);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[InputSession] Release button {button} failed: {ex.Message}");
                }
            }

            foreach (var virtualKey in keysToRelease)
            {
                try
                {
                    InputSimulator.KeyUp(virtualKey);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[InputSession] Release key {virtualKey} failed: {ex.Message}");
                }
            }

            return true;
        }

        private static void SimulateButton(MouseButtonKind button, bool isDown)
        {
            if (button == MouseButtonKind.Left)
            {
                if (isDown)
                    InputSimulator.MouseLeftDown();
                else
                    InputSimulator.MouseLeftUp();
                return;
            }

            if (isDown)
                InputSimulator.MouseRightDown();
            else
                InputSimulator.MouseRightUp();
        }
    }
}
