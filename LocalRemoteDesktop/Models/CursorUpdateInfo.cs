namespace LocalRemoteDesktop.Models
{
    /// <summary>远端光标更新：位置为指针热点在远程屏幕中的像素坐标；形状变化时才附带 BGRA32 位图。</summary>
    public sealed class CursorUpdateInfo
    {
        // DXGI 已把指针合成到桌面时，控制端同时关闭独立图层和本地箭头。
        internal bool InFrame { get; set; }
        internal bool ResetShape { get; set; }
        public bool Visible { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public bool HasShape { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int HotspotX { get; set; }
        public int HotspotY { get; set; }
        public byte[] ShapeBgra { get; set; }
    }
}
