using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>
    /// DXGI Desktop Duplication 屏幕捕获 + 全帧 JPEG 编码
    ///
    /// 核心改进 vs 旧版 GDI BitBlt 方案：
    /// ┌─────────────────────┬──────────────┬─────────────────┐
    /// │       项目          │  旧版 (GDI)   │  新版 (DXGI)     │
    /// ├─────────────────────┼──────────────┼─────────────────┤
    /// │ 截屏延迟            │ ~38ms         │ ~8ms             │
    /// │ 变化检测            │ GetPixel 逐像素│ 全帧自动检测     │
    /// │ 纹理拷贝            │ CPU 内存       │ GPU 显存         │
    /// │ VSync 同步          │ 无            │ 自带             │
    /// │ 编码方式            │ Tile JPEG     │ 全帧 JPEG        │
    /// └─────────────────────┴──────────────┴─────────────────┘
    /// </summary>
    public class ScreenCapture : IDisposable
    {
        public const int TileSize = 128; // 保持兼容性（不再实际使用）

        public const int DefaultJpegQuality = 85;
        private const int MinJpegQuality = 10;
        private const int MaxJpegQuality = 100;

        private int _monitorIndex;
        private int _jpegQuality;
        private MemoryStream _reusableStream;
        private readonly object _captureLock = new object();
        private bool _disposed;

        private DXGICapture _dxgiCapture;
        private byte[] _previousFrame; // 用于变化检测的缓存
        private bool _firstFrame = true;
        private DateTime _nextDxgiRetryUtc = DateTime.MinValue;
        private static readonly TimeSpan DxgiRetryDelay = TimeSpan.FromSeconds(5);

        /// <summary>分辨率是否在上次捕获后改变</summary>
        public bool SizeChanged { get; private set; }

        /// <summary>读取并重置 SizeChanged 标记（ServerRunner 在发送 ScreenInfo 后调用）</summary>
        public void ResetSizeChanged() => SizeChanged = false;

        /// <summary>
        /// 让下一次捕获必定产出完整画面。
        /// 新会话不能依赖「画面发生变化」来出图：静止桌面上 DXGI 不再交付新帧，
        /// 控制端会一直黑屏。清掉变化缓存后，下一次捕获按首帧处理。
        /// </summary>
        public void RequestFullFrame()
        {
            lock (_captureLock)
            {
                _firstFrame = true;
                _previousFrame = null;
                SizeChanged = true;
            }
        }

        private ImageCodecInfo _jpegEncoder;
        private EncoderParameters _encoderParams;

        public class TileInfo
        {
            public int X { get; set; }
            public int Y { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public byte[] JpegData { get; set; }
        }

        public ScreenCapture(int jpegQuality = DefaultJpegQuality, int monitorIndex = 0)
        {
            _monitorIndex = monitorIndex;
            _jpegQuality = Math.Max(MinJpegQuality, Math.Min(MaxJpegQuality, jpegQuality));

            // 缓存 JPEG 编码器
            _jpegEncoder = Array.Find(ImageCodecInfo.GetImageEncoders(),
                e => e.FormatID == ImageFormat.Jpeg.Guid);
            _encoderParams = new EncoderParameters(1);
            _encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)_jpegQuality);
        }

        /// <summary>当前 JPEG 质量（10-100）</summary>
        public int JpegQuality => _jpegQuality;

        /// <summary>
        /// 运行时修改 JPEG 质量。编码器参数是复用的，改完立即对下一帧生效。
        /// </summary>
        public void SetJpegQuality(int quality)
        {
            var clamped = Math.Max(MinJpegQuality, Math.Min(MaxJpegQuality, quality));
            lock (_captureLock)
            {
                if (_jpegQuality == clamped)
                    return;

                _jpegQuality = clamped;
                _encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)_jpegQuality);
            }
        }

        /// <summary>切换到指定显示器</summary>
        public void SetMonitor(int index)
        {
            if (index < 0 || index >= System.Windows.Forms.Screen.AllScreens.Length)
                return;

            lock (_captureLock)
            {
                _monitorIndex = index;
                _dxgiCapture?.Dispose();
                _dxgiCapture = null;
                _previousFrame = null;
                _firstFrame = true;
                _nextDxgiRetryUtc = DateTime.MinValue;
            }
        }

        /// <summary>获取当前捕获的显示器索引</summary>
        public int GetMonitorIndex() => _monitorIndex;

        /// <summary>
        /// 捕获屏幕变化并返回变化的 Tile 列表。
        /// 接口保持与旧版兼容，但内部使用 DXGI 全帧捕获 + 像素级变化检测。
        /// </summary>
        public List<TileInfo> CaptureChangedTiles()
        {
            var result = new List<TileInfo>();
            if (_disposed) return result;

            lock (_captureLock)
            {
                // 1. 延迟初始化 DXGI
                if (_dxgiCapture == null || !_dxgiCapture.Initialized)
                {
                    DateTime now = DateTime.UtcNow;
                    if (now < _nextDxgiRetryUtc)
                        return FallbackCapture();

                    _dxgiCapture?.Dispose();
                    _dxgiCapture = new DXGICapture();
                    if (!_dxgiCapture.Initialize(_monitorIndex))
                    {
                        // DXGI 不可用时回退 GDI，并限流重试，避免每帧反复创建设备。
                        _dxgiCapture.Dispose();
                        _dxgiCapture = null;
                        _nextDxgiRetryUtc = now.Add(DxgiRetryDelay);
                        return FallbackCapture();
                    }

                    _nextDxgiRetryUtc = DateTime.MinValue;
                }

                // 2. 捕获帧。dirtyRect 是本帧的变化区域；空表示无法判断，按整屏处理。
                if (!_dxgiCapture.TryAcquireNextFrame(
                    out byte[] pixels, out bool sizeChanged, out SharpDX.Mathematics.Interop.RawRectangle dirtyRect))
                {
                    return result; // 无新帧，等待下一个 vsync
                }

                try
                {
                    int width = _dxgiCapture.Width;
                    int height = _dxgiCapture.Height;

                    if (width <= 0 || height <= 0)
                        return result;

                    // 3. 分辨率变化或首次：发送全帧 ScreenInfo
                    var isFullFrame = _firstFrame || sizeChanged ||
                        dirtyRect.Right <= dirtyRect.Left || dirtyRect.Bottom <= dirtyRect.Top;

                    if (sizeChanged || _firstFrame)
                    {
                        SizeChanged = true;
                        _previousFrame = null;
                    }

                    // 4. 整帧模式仍做像素比较，避免「有帧但内容没变」的无效编码；
                    //    脏矩形模式直接信 DXGI 的判定，省掉整屏抽样比较。
                    bool hasChanges = isFullFrame
                        ? DetectChangesOrFirst(pixels, width, height)
                        : true;

                    if (hasChanges)
                    {
                        var region = isFullFrame
                            ? new SharpDX.Mathematics.Interop.RawRectangle { Left = 0, Top = 0, Right = width, Bottom = height }
                            : dirtyRect;

                        byte[] jpeg = EncodeJpeg(pixels, width, height, region);
                        result.Add(new TileInfo
                        {
                            X = region.Left,
                            Y = region.Top,
                            Width = region.Right - region.Left,
                            Height = region.Bottom - region.Top,
                            JpegData = jpeg
                        });

                        // 只在整帧时更新比较基准：脏矩形模式下未变化区域的像素可能是旧的。
                        if (isFullFrame)
                            _previousFrame = pixels;

                        _firstFrame = false;
                    }
                }
                finally
                {
                    _dxgiCapture.ReleaseFrame();
                }
            }

            return result;
        }

        /// <summary>首帧或尺寸变化一律编码；否则按采样比较判断是否真的有变化。</summary>
        private bool DetectChangesOrFirst(byte[] pixels, int width, int height)
        {
            if (_firstFrame || _previousFrame == null)
                return true;

            return DetectChanges(pixels, _previousFrame, width, height);
        }

        /// <summary>像素级变化检测（隔行采样，50μs 级快速检测）</summary>
        private bool DetectChanges(byte[] current, byte[] previous, int w, int h)
        {
            if (current == null || previous == null || current.Length != previous.Length)
                return true;

            // 采样步长：水平 8px，垂直 4px
            int stride = w * 4;
            int sampleStepX = 8;
            int sampleStepY = 4;

            // 高分辨率下采样约 2% 的像素，50μs 级检测
            for (int y = 0; y < h; y += sampleStepY)
            {
                int rowStart = y * stride;
                for (int x = 0; x < w; x += sampleStepX)
                {
                    int idx = rowStart + x * 4;
                    // 比较 BGRA 值
                    if (current[idx] != previous[idx] ||
                        current[idx + 1] != previous[idx + 1] ||
                        current[idx + 2] != previous[idx + 2])
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 将 BGRA32 像素数据中指定区域编码为 JPEG。
        /// 只编码脏矩形时，JPEG 体积和编码耗时都随区域面积下降。
        /// </summary>
        private byte[] EncodeJpeg(byte[] pixels, int width, int height, SharpDX.Mathematics.Interop.RawRectangle region)
        {
            int regionWidth = Math.Min(region.Right - region.Left, width - region.Left);
            int regionHeight = Math.Min(region.Bottom - region.Top, height - region.Top);
            if (regionWidth <= 0 || regionHeight <= 0)
                return Array.Empty<byte>();

            using (var bmp = new Bitmap(regionWidth, regionHeight,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                var bmpData = bmp.LockBits(
                    new Rectangle(0, 0, regionWidth, regionHeight),
                    ImageLockMode.WriteOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                try
                {
                    int sourceStride = width * 4;
                    int regionStride = regionWidth * 4;

                    // 按行从整屏缓冲区中截取区域，行首偏移到 region.Left。
                    for (int y = 0; y < regionHeight; y++)
                    {
                        int sourceOffset = (region.Top + y) * sourceStride + region.Left * 4;
                        IntPtr destinationRow = IntPtr.Add(bmpData.Scan0, y * bmpData.Stride);
                        Marshal.Copy(pixels, sourceOffset, destinationRow, regionStride);
                    }
                }
                finally
                {
                    bmp.UnlockBits(bmpData);
                }

                return JpegEncode(bmp);
            }
        }

        /// <summary>将 Bitmap 编码为 JPEG 字节数组（复用 MemoryStream）</summary>
        private byte[] JpegEncode(Image image)
        {
            if (_reusableStream == null)
                _reusableStream = new MemoryStream();
            else
                _reusableStream.SetLength(0);

            image.Save(_reusableStream, _jpegEncoder, _encoderParams);
            return _reusableStream.ToArray();
        }

        /// <summary>GDI 回退捕获（当 DXGI 不可用时）</summary>
        private List<TileInfo> FallbackCapture()
        {
            var result = new List<TileInfo>();
            try
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                int idx = Math.Max(0, Math.Min(_monitorIndex, screens.Length - 1));
                var bounds = screens[idx].Bounds;
                int w = bounds.Width, h = bounds.Height;

                using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size,
                        CopyPixelOperation.SourceCopy);

                    byte[] jpeg = JpegEncode(bmp);
                    result.Add(new TileInfo { X = 0, Y = 0, Width = w, Height = h, JpegData = jpeg });
                }
            }
            catch { }
            return result;
        }

        /// <summary>获取当前捕获的显示器尺寸</summary>
        public (int w, int h) GetScreenSize()
        {
            if (_dxgiCapture?.Initialized == true && _dxgiCapture.Width > 0)
                return (_dxgiCapture.Width, _dxgiCapture.Height);

            var bounds = GetCaptureBounds();
            return (bounds.Width, bounds.Height);
        }

        /// <summary>
        /// 当前捕获的显示器在桌面坐标系中的边界。鼠标坐标换算必须用它，
        /// 保证与画面来源是同一块屏，而不是主屏。
        /// </summary>
        public System.Drawing.Rectangle GetCaptureBounds()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0)
                return new System.Drawing.Rectangle(0, 0, 1, 1);

            int index = Math.Max(0, Math.Min(_monitorIndex, screens.Length - 1));
            return screens[index].Bounds;
        }

        /// <summary>获取系统显示器数量</summary>
        public static int GetMonitorCount()
            => System.Windows.Forms.Screen.AllScreens.Length;

        /// <summary>获取各显示器信息</summary>
        public static (int index, int left, int top, int width, int height, bool isPrimary)[] GetMonitorInfo()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            var result = new (int, int, int, int, int, bool)[screens.Length];
            for (int i = 0; i < screens.Length; i++)
            {
                var s = screens[i];
                result[i] = (i, s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height, s.Primary);
            }
            return result;
        }

        public void Dispose()
        {
            lock (_captureLock)
            {
                _disposed = true;
                _dxgiCapture?.Dispose();
                _dxgiCapture = null;
                _reusableStream?.Dispose();
                _reusableStream = null;
                _previousFrame = null;
            }
        }
    }
}
