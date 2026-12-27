using System;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using RawRectangle = SharpDX.Mathematics.Interop.RawRectangle;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;
using Resource = SharpDX.DXGI.Resource;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>
    /// DXGI Desktop Duplication 屏幕捕获
    /// 延迟 ~8ms（vs GDI BitBlt 的 ~38ms），与 VSync 对齐
    /// </summary>
    public class DXGICapture : IDisposable
    {
        /// <summary>
        /// 等待新帧的超时。只影响静止桌面多久重试一次，不限制有变化时的帧率
        /// （有新帧时 Acquire 会立即返回）。100ms 避免静止画面空转耗 CPU。
        /// </summary>
        private const int AcquireTimeoutMilliseconds = 100;

        private Device _device;
        private DeviceContext _context;
        private OutputDuplication _duplication;
        private Texture2D _stagingTex;
        private HdrConverter _hdrConverter;
        private string _deviceName;
        private byte[] _pixelBuffer; // 复用的像素缓冲区，避免每帧分配 8MB
        private int _adapterOutputIndex = -1;
        private bool _frameAcquired;
        private static readonly int MoveRectBytes = Marshal.SizeOf<OutputDuplicateMoveRectangle>();
        private static readonly int DirtyRectBytes = Marshal.SizeOf<RawRectangle>();
        private OutputDuplicateMoveRectangle[] _moveRects = Array.Empty<OutputDuplicateMoveRectangle>();
        private RawRectangle[] _dirtyRects = Array.Empty<RawRectangle>();
        private bool _disposed;

        public int Width { get; private set; }
        public int Height { get; private set; }
        internal bool CaptureFailed { get; private set; }
        public bool Initialized { get; private set; }
        public int MonitorIndex { get; private set; }

        /// <summary>初始化 DXGI 拷贝</summary>
        public bool Initialize(int monitorIndex = 0)
        {
            if (_disposed)
                return false;

            DisposeCaptureResources();
            MonitorIndex = monitorIndex;

            try
            {
                int outputIndex;
                using (var adapter = GetOutputAdapter(monitorIndex, out outputIndex))
                {
                    if (adapter == null)
                        return false;

                    // 必须在 adapter 仍有效时创建设备；Device 会持有自己的 COM 引用。
                    _device = new Device(adapter, DeviceCreationFlags.BgraSupport);
                    _context = _device.ImmediateContext;
                    _adapterOutputIndex = outputIndex;
                    CreateDuplication();
                }

                Initialized = true;
                return true;
            }
            catch (Exception ex)
            {
                Utils.FrameDiagnostics.RecordEvent($"DXGI 初始化失败，使用 GDI：{ex.Message}");
                DisposeCaptureResources();
                return false;
            }
        }

        private void CreateDuplication()
        {
            ReleaseFrameNoThrow();
            _duplication?.Dispose();
            _duplication = null;

            using (var dxgiDevice = _device.QueryInterface<SharpDX.DXGI.Device>())
            using (var adapter = dxgiDevice.GetParent<Adapter>())
            using (var output = adapter.GetOutput(_adapterOutputIndex))
            using (var output1 = output.QueryInterface<Output1>())
            {
                if (!TryCreateFloatDuplication(output))
                    _duplication = output1.DuplicateOutput(_device);
            }
        }

        private bool TryCreateFloatDuplication(Output output)
        {
            // 驱动报告的显示器色彩空间与桌面纹理格式可能不同。先保留浮点格式的机会，
            // 最终根据实际取得的纹理决定是否转换，普通 BGRA 画面不会重复校色。
            using (var output5 = output.QueryInterfaceOrNull<Output5>())
            {
                if (output5 == null)
                    return false;

                var formats = new[] { Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm };
                try
                {
                    _duplication = output5.DuplicateOutput1(_device, 0, formats.Length, formats);
                }
                catch (SharpDXException ex)
                {
                    Utils.FrameDiagnostics.RecordEvent($"HDR 浮点采集不可用，回退 BGRA，错误码 {ex.ResultCode}");
                    return false;
                }

                _deviceName = output.Description.DeviceName;
                return true;
            }
        }

        /// <summary>
        /// 按 Screen.DeviceName 将显示器映射为所属 adapter 和 adapter 内的 output 索引。
        /// 返回的 adapter 由调用方释放；选中它之前不会在本方法中 Dispose。
        /// </summary>
        private Adapter GetOutputAdapter(int monitorIndex, out int adapterOutputIndex)
        {
            adapterOutputIndex = -1;
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (monitorIndex < 0 || monitorIndex >= screens.Length)
                return null;

            string targetDeviceName = screens[monitorIndex].DeviceName;
            using (var factory = new Factory1())
            {
                for (int ai = 0; ai < factory.GetAdapterCount1(); ai++)
                {
                    Adapter adapter = null;
                    try
                    {
                        adapter = factory.GetAdapter1(ai);
                        for (int oi = 0; oi < adapter.GetOutputCount(); oi++)
                        {
                            using (var output = adapter.GetOutput(oi))
                            {
                                var description = output.Description;
                                if (description.IsAttachedToDesktop &&
                                    string.Equals(description.DeviceName, targetDeviceName,
                                        StringComparison.OrdinalIgnoreCase))
                                {
                                    adapterOutputIndex = oi;
                                    var selectedAdapter = adapter;
                                    adapter = null;
                                    return selectedAdapter;
                                }
                            }
                        }
                    }
                    finally
                    {
                        adapter?.Dispose();
                    }
                }
            }

            return null;
        }

        /// <summary>捕获下一帧</summary>
        public bool TryAcquireNextFrame(out byte[] pixels, out bool sizeChanged)
        {
            return TryAcquireNextFrame(out pixels, out sizeChanged, out _);
        }

        /// <summary>
        /// 捕获下一帧，同时返回本帧的脏矩形（多个区域按包围盒合并）。
        ///
        /// 桌面复制会在 frameInfo 里给出变化的矩形，静止界面通常只有一小块。
        /// 只读回脏矩形而不是整屏，能同时省下 GPU→CPU 拷贝和 JPEG 编码量。
        /// dirtyRect 为整屏表示「无法判断变化范围」，调用方按整帧处理。
        /// </summary>
        public bool TryAcquireNextFrame(
            out byte[] pixels,
            out bool sizeChanged,
            out SharpDX.Mathematics.Interop.RawRectangle dirtyRect)
        {
            return TryAcquireNextFrame(false, out pixels, out sizeChanged, out dirtyRect);
        }

        internal bool TryAcquireNextFrame(bool forceFullFrame, out byte[] pixels,
            out bool sizeChanged, out RawRectangle dirtyRect)
        {
            CaptureFailed = false;
            pixels = null;
            sizeChanged = false;
            dirtyRect = new SharpDX.Mathematics.Interop.RawRectangle();

            if (!Initialized || _disposed)
                return false;

            Resource resource = null;
            bool acquiredThisCall = false;
            var acquireWatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                OutputDuplicateFrameInformation frameInfo;
                // 超时只影响静止桌面多久重试一次，不限制有变化时的帧率
                // （有新帧时 Acquire 会立即返回）。100ms 避免静止画面空转耗 CPU。
                Result result = _duplication.TryAcquireNextFrame(
                    AcquireTimeoutMilliseconds, out frameInfo, out resource);
                acquireWatch.Stop();

                if (result.Failure)
                {
                    if (result.Code == SharpDX.DXGI.ResultCode.WaitTimeout.Result.Code)
                        return false; // 无新帧
                    CaptureFailed = true;
                    if (result.Code == SharpDX.DXGI.ResultCode.AccessLost.Result.Code)
                    {
                        Reinitialize();
                        return false;
                    }
                    return false;
                }

                acquiredThisCall = true;
                _frameAcquired = true;
                // 只有鼠标更新的通知不能用来初始化桌面底图。
                if (resource == null || (_stagingTex == null && frameInfo.LastPresentTime == 0))
                {
                    ReleaseFrameNoThrow();
                    return false;
                }

                using (var texture = resource.QueryInterface<Texture2D>())
                {
                    var desc = texture.Description;

                    if (_stagingTex == null ||
                        _stagingTex.Description.Width != desc.Width ||
                        _stagingTex.Description.Height != desc.Height ||
                        _stagingTex.Description.Format != desc.Format)
                    {
                        _stagingTex?.Dispose();
                        _stagingTex = CreateStagingTexture(desc.Width, desc.Height, desc.Format);
                        Width = desc.Width;
                        Height = desc.Height;
                        sizeChanged = true;
                        string mode = $"DXGI {Width}x{Height} {desc.Format}";
                        if (desc.Format == Format.R16G16B16A16_Float)
                        {
                            double whiteScale = DisplayWhiteLevel.GetWhiteScale(_deviceName);
                            _hdrConverter = new HdrConverter(whiteScale);
                            mode += $" HDR 转换，SDR 白点 {whiteScale * 80:F1} 尼特";
                        }
                        Utils.FrameDiagnostics.SetCaptureMode(mode);
                        Utils.FrameDiagnostics.RecordEvent(mode);
                    }

                    var region = ComputeDirtyRegion(frameInfo, desc.Width, desc.Height);
                    // 重连或补图时必须重新读取整张纹理，防止复用失效的局部缓存。
                    var isFullFrame = forceFullFrame || sizeChanged || IsEmpty(region);

                    // GPU 端拷贝：尺寸变化时必须整屏，否则只拷贝脏区域
                    if (isFullFrame)
                        _context.CopyResource(texture, _stagingTex);
                    else
                        CopyRegion(texture, _stagingTex, region);

                    // Map 到 CPU
                    DataBox mapSource = default(DataBox);
                    bool mapped = false;
                    try
                    {
                        mapSource = _context.MapSubresource(
                            _stagingTex, 0, MapMode.Read, MapFlags.None);
                        mapped = true;

                        int rowPitch = mapSource.RowPitch;
                        int bpp = 4;
                        int stride = Width * bpp;
                        int totalSize = stride * Height;

                        var copyWatch = System.Diagnostics.Stopwatch.StartNew();

                        // 复用缓冲区：分辨率不变时只分配一次，避免每帧 8MB 的 GC 压力。
                        if (_pixelBuffer == null || _pixelBuffer.Length != totalSize)
                            _pixelBuffer = new byte[totalSize];

                        pixels = _pixelBuffer;

                        if (desc.Format == Format.R16G16B16A16_Float)
                        {
                            // 只转换本次更新的区域，其他位置复用上一帧转换后的 BGRA。
                            if (isFullFrame)
                                _hdrConverter.CopyToBgra(mapSource.DataPointer, rowPitch, pixels, Width,
                                    0, 0, Width, Height);
                            else
                                _hdrConverter.CopyToBgra(mapSource.DataPointer, rowPitch, pixels, Width,
                                    region.Left, region.Top, region.Right, region.Bottom);
                        }
                        else if (!isFullFrame)
                        {
                            CopyBgraRegion(mapSource.DataPointer, rowPitch, pixels, stride, region);
                        }
                        else if (rowPitch == stride)
                        {
                            Marshal.Copy(mapSource.DataPointer, pixels, 0, totalSize);
                        }
                        else
                        {
                            for (int y = 0; y < Height; y++)
                            {
                                IntPtr srcRow = IntPtr.Add(mapSource.DataPointer, y * rowPitch);
                                Marshal.Copy(srcRow, pixels, y * stride, stride);
                            }
                        }
                        copyWatch.Stop();

                        // 记录本帧各阶段耗时，仅诊断用。
                        Utils.FrameDiagnostics.RecordAcquire(acquireWatch.ElapsedMilliseconds);
                        Utils.FrameDiagnostics.RecordCopy(copyWatch.ElapsedMilliseconds);

                        dirtyRect = region;

                        // 关键：像素已经拷到 CPU 缓冲区，立刻释放帧。
                        // DXGI 要求 ReleaseFrame 之后才交付下一帧，而编码要花 10~15ms，
                        // 把释放留到编码之后会让这段窗口内的 vsync 全部丢弃，帧率被压到一半。
                        // 这里提前释放，由 ScreenCapture 不再重复释放。
                        if (!ReleaseFrameNoThrow())
                        {
                            CaptureFailed = true;
                            Initialized = false;
                            return false;
                        }
                        return true;
                    }
                    finally
                    {
                        if (mapped)
                            _context.UnmapSubresource(_stagingTex, 0);
                    }
                }
            }
            catch (SharpDXException ex)
            {
                // Acquire 成功后，后续 Query/Copy/Map/Marshal 任一步异常都必须配对释放帧。
                bool released = !acquiredThisCall || ReleaseFrameNoThrow();
                if (!released ||
                    ex.ResultCode.Code == SharpDX.DXGI.ResultCode.AccessLost.Result.Code)
                {
                    Reinitialize();
                }

                CaptureFailed = true;
                System.Diagnostics.Debug.WriteLine($"[DXGICapture] Acquire: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                if (acquiredThisCall && !ReleaseFrameNoThrow())
                    Reinitialize();

                CaptureFailed = true;
                System.Diagnostics.Debug.WriteLine($"[DXGICapture] Acquire: {ex.Message}");
                return false;
            }
            finally
            {
                resource?.Dispose();
            }
        }

        /// <summary>
        /// 合并本帧所有脏矩形为一个包围盒。
        ///
        /// SharpDX 4.2 的 OutputDuplicateFrameInformation 只给出元数据缓冲区大小，
        /// 矩形本身要调用 GetFrameDirtyRects / GetFrameMoveRects 另行取回。
        /// 返回空矩形表示无法判断（调用方按整屏处理）。
        /// </summary>
        private SharpDX.Mathematics.Interop.RawRectangle ComputeDirtyRegion(
            OutputDuplicateFrameInformation frameInfo,
            int width,
            int height)
        {
            if (frameInfo.TotalMetadataBufferSize <= 0)
                return new SharpDX.Mathematics.Interop.RawRectangle();

            int left = int.MaxValue, top = int.MaxValue;
            int right = int.MinValue, bottom = int.MinValue;

            try
            {
                // DXGI 提供的是两类矩形合计的字节数。分别按此上限复用数组，
                // 避免用空缓冲区探测时触发 DXGI_ERROR_MORE_DATA。
                int bytes = frameInfo.TotalMetadataBufferSize;
                int moveCapacity = (bytes + MoveRectBytes - 1) / MoveRectBytes;
                int dirtyCapacity = (bytes + DirtyRectBytes - 1) / DirtyRectBytes;
                if (_moveRects.Length < moveCapacity)
                    _moveRects = new OutputDuplicateMoveRectangle[moveCapacity];
                if (_dirtyRects.Length < dirtyCapacity)
                    _dirtyRects = new RawRectangle[dirtyCapacity];

                _duplication.GetFrameMoveRects(bytes, _moveRects, out int moveBytes);
                _duplication.GetFrameDirtyRects(bytes, _dirtyRects, out int dirtyBytes);
                if (moveBytes < 0 || dirtyBytes < 0 || moveBytes > bytes || dirtyBytes > bytes ||
                    moveBytes % MoveRectBytes != 0 || dirtyBytes % DirtyRectBytes != 0)
                    return new RawRectangle();

                // 只读本帧实际返回的部分，数组尾部可能仍然保存上一帧的矩形。
                for (int i = 0; i < moveBytes / MoveRectBytes; i++)
                    Accumulate(_moveRects[i].DestinationRect, ref left, ref top, ref right, ref bottom);

                for (int i = 0; i < dirtyBytes / DirtyRectBytes; i++)
                    Accumulate(_dirtyRects[i], ref left, ref top, ref right, ref bottom);
            }
            catch (SharpDXException ex)
            {
                // 取元数据失败时退回整屏，宁可多编码也不能丢画面。
                System.Diagnostics.Debug.WriteLine(
                    $"[DXGICapture] Read dirty rects failed: {ex.Message}");
                return new SharpDX.Mathematics.Interop.RawRectangle();
            }

            if (right <= left || bottom <= top)
                return new SharpDX.Mathematics.Interop.RawRectangle();

            left = Math.Max(0, left);
            top = Math.Max(0, top);
            right = Math.Min(width, right);
            bottom = Math.Min(height, bottom);

            if (right <= left || bottom <= top)
                return new SharpDX.Mathematics.Interop.RawRectangle();

            return new SharpDX.Mathematics.Interop.RawRectangle
            {
                Left = left,
                Top = top,
                Right = right,
                Bottom = bottom
            };
        }

        // GPU 行距可能包含对齐填充，目标数组按桌面宽度紧密排列。
        internal static void CopyBgraRegion(IntPtr source, int rowPitch, byte[] pixels, int stride, RawRectangle region)
        {
            int leftBytes = region.Left * 4;
            int rowBytes = (region.Right - region.Left) * 4;
            for (int row = region.Top; row < region.Bottom; row++)
            {
                var start = IntPtr.Add(source, row * rowPitch + leftBytes);
                Marshal.Copy(start, pixels, row * stride + leftBytes, rowBytes);
            }
        }

        private static void Accumulate(
            SharpDX.Mathematics.Interop.RawRectangle rect,
            ref int left,
            ref int top,
            ref int right,
            ref int bottom)
        {
            left = Math.Min(left, rect.Left);
            top = Math.Min(top, rect.Top);
            right = Math.Max(right, rect.Right);
            bottom = Math.Max(bottom, rect.Bottom);
        }

        /// <summary>RawRectangle 没有 IsEmpty，用宽高判断。</summary>
        private static bool IsEmpty(SharpDX.Mathematics.Interop.RawRectangle rect)
            => rect.Right <= rect.Left || rect.Bottom <= rect.Top;

        /// <summary>只把脏区域从桌面纹理拷到 staging 纹理，其余像素保持上一次的内容。</summary>
        private void CopyRegion(Texture2D source, Texture2D destination, SharpDX.Mathematics.Interop.RawRectangle region)
        {
            _context.CopySubresourceRegion(
                source,
                0,
                new ResourceRegion(region.Left, region.Top, 0, region.Right, region.Bottom, 1),
                destination,
                0,
                region.Left,
                region.Top,
                0);
        }

        /// <summary>释放当前帧</summary>
        public void ReleaseFrame()
        {
            if (!ReleaseFrameNoThrow())
                Reinitialize();
        }

        private bool ReleaseFrameNoThrow()
        {
            if (!_frameAcquired)
                return true;

            _frameAcquired = false;
            try
            {
                _duplication?.ReleaseFrame();
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DXGICapture] Release: {ex.Message}");
                return false;
            }
        }

        private Texture2D CreateStagingTexture(int width, int height, Format format)
        {
            var desc = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CpuAccessFlags = CpuAccessFlags.Read,
                OptionFlags = ResourceOptionFlags.None
            };
            return new Texture2D(_device, desc);
        }

        private void Reinitialize()
        {
            if (_disposed)
                return;

            int monitorIndex = MonitorIndex;
            Initialize(monitorIndex);
        }

        private void DisposeCaptureResources()
        {
            Initialized = false;
            ReleaseFrameNoThrow();

            _stagingTex?.Dispose();
            _stagingTex = null;
            _hdrConverter = null;
            _duplication?.Dispose();
            _duplication = null;
            _context?.Dispose();
            _context = null;
            _device?.Dispose();
            _device = null;

            _adapterOutputIndex = -1;
            Width = 0;
            Height = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DisposeCaptureResources();
        }
    }
}
