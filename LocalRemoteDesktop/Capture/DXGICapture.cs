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
        private HdrGpuConverter _gpu;
        private DisplayWhiteLevel _display;
        private Format _sourceFormat;
        private bool _refreshColor;
        private bool _disableGpu;
        private bool _legacy;
        private long _gpuRetryAt;
        private long _legacyRetryAt;
        private static readonly long RetryTicks = 30L * System.Diagnostics.Stopwatch.Frequency;
        internal string ConversionMode { get; private set; } = "DXGI 等待首帧";
        private bool _hasDesktop;
        private string _deviceName;
        private byte[] _pixelBuffer; // 复用的像素缓冲区，避免每帧分配 8MB
        private int _adapterOutputIndex = -1;
        private bool _frameAcquired;
        private static readonly int MoveRectBytes = Marshal.SizeOf<OutputDuplicateMoveRectangle>();
        private static readonly int DirtyRectBytes = Marshal.SizeOf<RawRectangle>();
        private const int MaxDirtyRegions = 2048;
        private OutputDuplicateMoveRectangle[] _moveRects = Array.Empty<OutputDuplicateMoveRectangle>();
        private RawRectangle[] _dirtyRects = Array.Empty<RawRectangle>();
        private RawRectangle[] _dirtyRegions = Array.Empty<RawRectangle>();
        private int _dirtyRegionCount;
        private CursorShapeSnapshot _cursorShape;
        private bool _cursorShapeFetchFailed;
        private bool _disposed;

        public int Width { get; private set; }
        public int Height { get; private set; }
        internal bool CaptureFailed { get; private set; }
        internal bool HasDesktop => _hasDesktop;
        internal bool SkippedPointerUpdate { get; private set; }
        // 本帧所有实际变化区域（脏矩形 + 移动目标矩形），供 128 分块筛选使用；数组复用。
        internal RawRectangle[] DirtyRegions => _dirtyRegions;
        internal int DirtyRegionCount => _dirtyRegionCount;
        internal CursorShapeSnapshot CursorShape => _cursorShape;
        internal bool PointerInDesktop { get; private set; }
        public bool Initialized { get; private set; }
        public int MonitorIndex { get; private set; }

        /// <summary>初始化 DXGI 拷贝</summary>
        public bool Initialize(int monitorIndex = 0)
        {
            if (_disposed)
                return false;

            DisposeCaptureResources();
            if (MonitorIndex != monitorIndex)
                ResetFallbacks();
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
                _deviceName = output.Description.DeviceName;
                _display = new DisplayWhiteLevel();
                if (_legacy || !TryCreateFloatDuplication(output))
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
            SkippedPointerUpdate = false;
            _dirtyRegionCount = 0;
            pixels = null;
            sizeChanged = false;
            dirtyRect = new SharpDX.Mathematics.Interop.RawRectangle();

            if (!Initialized || _disposed)
                return false;

            Resource resource = null;
            bool acquiredThisCall = false;
            var acquireWatch = new System.Diagnostics.Stopwatch();

            try
            {
                // 每秒最多检查一次。即使桌面完全静止，也不能漏掉亮度变化。
                if (_legacy && System.Diagnostics.Stopwatch.GetTimestamp() >= _legacyRetryAt)
                {
                    ResetFallbacks();
                    Reinitialize();
                    return false;
                }
                bool? previousHdr = _display.IsHdr;
                bool changed = _display.Refresh(_deviceName);
                // 某些驱动切换到 HDR 后旧复制对象仍然只提供 BGRA8，重新协商浮点格式。
                if (_display.TopologyChanged)
                {
                    ResetFallbacks();
                    Reinitialize();
                    return false;
                }
                if (previousHdr == false && _display.IsHdr == true &&
                    _sourceFormat == Format.B8G8R8A8_UNorm && !_legacy)
                {
                    Reinitialize();
                    return false;
                }
                if (changed && _sourceFormat == Format.R16G16B16A16_Float)
                {
                    _refreshColor = true;
                    _hdrConverter = null;
                }
                acquireWatch.Start();
                OutputDuplicateFrameInformation frameInfo;
                // 超时只影响静止桌面多久重试一次，不限制有变化时的帧率
                // （有新帧时 Acquire 会立即返回）。100ms 避免静止画面空转耗 CPU。
                Result result = _duplication.TryAcquireNextFrame(
                    AcquireTimeoutMilliseconds, out frameInfo, out resource);
                acquireWatch.Stop();

                if (result.Failure)
                {
                    if (result.Code == SharpDX.DXGI.ResultCode.WaitTimeout.Result.Code)
                    {
                        if (!_refreshColor || !_hasDesktop)
                            return false;
                        bool refreshAll = true;
                        pixels = ConvertDesktop(null, ref refreshAll, default(RawRectangle));
                        _dirtyRegionCount = 0;
                        // 空变化区域通知编码端用本次白点重新发送整张底图。
                        return true;
                    }
                    CaptureFailed = true;
                    if (RequiresNewDevice(result.Code))
                    {
                        ResetFallbacks();
                        Reinitialize();
                        return false;
                    }
                    return false;
                }

                acquiredThisCall = true;
                _frameAcquired = true;
                // 普通桌面帧没有鼠标信息，沿用上一次有效的独立指针状态。
                if (frameInfo.LastMouseUpdateTime != 0)
                    PointerInDesktop = !frameInfo.PointerPosition.Visible;
                TryUpdateCursorShape(frameInfo);
                // 只有鼠标更新的通知不能用来初始化桌面底图。
                if (resource == null || (!_hasDesktop && frameInfo.LastPresentTime == 0))
                {
                    ReleaseFrame();
                    return false;
                }

                using (var texture = resource.QueryInterface<Texture2D>())
                {
                    var desc = texture.Description;

                    sizeChanged = Width != desc.Width || Height != desc.Height || _sourceFormat != desc.Format;
                    // 硬件光标独立移动时桌面像素没变。必须先核对纹理尺寸与格式，不能漏掉换屏或补图。
                    if (ShouldSkipPointerUpdate(frameInfo, forceFullFrame, sizeChanged))
                    {
                        if (ReleaseFrameNoThrow())
                            SkippedPointerUpdate = true;
                        else
                        {
                            CaptureFailed = true;
                            Initialized = false;
                        }
                        return false;
                    }
                    if (sizeChanged)
                    {
                        ResetConversion();
                        Width = desc.Width;
                        Height = desc.Height;
                        _sourceFormat = desc.Format;
                    }

                    var region = ComputeDirtyRegion(frameInfo, Width, Height);
                    bool full = !_hasDesktop || forceFullFrame || _refreshColor || IsEmpty(region);
                    pixels = ConvertDesktop(texture, ref full, region);
                    Utils.FrameDiagnostics.RecordAcquire(acquireWatch.ElapsedMilliseconds);
                    if (full)
                        _dirtyRegionCount = 0;
                    else
                        dirtyRect = region;

                    if (!ReleaseFrameNoThrow())
                    {
                        CaptureFailed = true;
                        Initialized = false;
                        return false;
                    }
                    return true;
                }
            }
            catch (SharpDXException ex)
            {
                // Acquire 成功后，后续 Query/Copy/Map/Marshal 任一步异常都必须配对释放帧。
                bool released = !acquiredThisCall || ReleaseFrameNoThrow();
                bool lost = RequiresNewDevice(ex.ResultCode.Code);
                if (lost)
                    ResetFallbacks();
                if (!released || lost || (_legacy && _sourceFormat == Format.R16G16B16A16_Float))
                {
                    Reinitialize();
                }

                CaptureFailed = true;
                System.Diagnostics.Debug.WriteLine($"[DXGICapture] Acquire: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                bool released = !acquiredThisCall || ReleaseFrameNoThrow();
                if (!released || (_legacy && _sourceFormat == Format.R16G16B16A16_Float))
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

        private bool ShouldSkipPointerUpdate(OutputDuplicateFrameInformation info, bool forceFullFrame, bool sizeChanged)
        {
            return _hasDesktop && !forceFullFrame && !sizeChanged && !_refreshColor &&
                   info.LastPresentTime == 0 && info.LastMouseUpdateTime != 0 && info.TotalMetadataBufferSize == 0;
        }

        /// <summary>
        /// 在持有桌面帧期间读取光标形状。位置由独立光标线程通过 GetCursorPos 轮询，
        /// 这样鼠标移动不必等待桌面图像编码。
        /// </summary>
        private void TryUpdateCursorShape(OutputDuplicateFrameInformation frame_info)
        {
            if (_duplication == null)
                return;
            bool shape_advertised = frame_info.PointerShapeBufferSize > 0;
            if (!shape_advertised &&
                (_cursorShape != null || _cursorShapeFetchFailed || frame_info.LastMouseUpdateTime == 0))
                return;

            int capacity = Math.Max(65536, frame_info.PointerShapeBufferSize);
            try
            {
                while (true)
                {
                    var raw = new byte[capacity];
                    GCHandle pin = GCHandle.Alloc(raw, GCHandleType.Pinned);
                    int required = capacity;
                    OutputDuplicatePointerShapeInformation shape_info = default(OutputDuplicatePointerShapeInformation);
                    bool ok = true;
                    try
                    {
                        _duplication.GetFramePointerShape(capacity, pin.AddrOfPinnedObject(),
                            out required, out shape_info);
                    }
                    catch (SharpDXException ex)
                    {
                        ok = false;
                        if (ex.ResultCode.Code != SharpDX.DXGI.ResultCode.MoreData.Result.Code)
                            throw;
                    }
                    finally
                    {
                        pin.Free();
                    }

                    if (!ok)
                    {
                        if (required <= capacity || required > 512 * 1024)
                        {
                            _cursorShapeFetchFailed = !shape_advertised;
                            return;
                        }
                        capacity = required;
                        continue;
                    }
                    int width = shape_info.Width;
                    int height = shape_info.Height;
                    int pitch = shape_info.Pitch;
                    byte[] bgra = CursorShapeDecoder.Decode(shape_info.Type, width, height, pitch,
                        raw, Math.Min(raw.Length, required > 0 ? required : raw.Length));
                    if (bgra == null)
                    {
                        _cursorShapeFetchFailed = !shape_advertised;
                        return;
                    }

                    // 使用解码后的实际高度，单色光标的原始高度包含两层掩码。
                    height = bgra.Length / (width * 4);
                    int hotspot_x = shape_info.HotSpot.X;
                    int hotspot_y = shape_info.HotSpot.Y;
                    bool changed = _cursorShape == null || _cursorShape.Width != width ||
                        _cursorShape.Height != height || _cursorShape.HotspotX != hotspot_x ||
                        _cursorShape.HotspotY != hotspot_y || !BytesEqual(_cursorShape.Bgra, bgra);
                    if (changed)
                    {
                        _cursorShape = new CursorShapeSnapshot
                        {
                            Width = width,
                            Height = height,
                            HotspotX = hotspot_x,
                            HotspotY = hotspot_y,
                            Bgra = bgra,
                        };
                    }
                    _cursorShapeFetchFailed = false;
                    return;
                }
            }
            catch (SharpDXException ex)
            {
                _cursorShapeFetchFailed = !shape_advertised;
                System.Diagnostics.Debug.WriteLine($"[DXGICapture] Read cursor shape failed: {ex.Message}");
            }
            catch (Exception ex)
            {
                _cursorShapeFetchFailed = !shape_advertised;
                System.Diagnostics.Debug.WriteLine($"[DXGICapture] Decode cursor shape failed: {ex.Message}");
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }
            return true;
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
            _dirtyRegionCount = 0;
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

                int moveCount = moveBytes / MoveRectBytes;
                int dirtyCount = dirtyBytes / DirtyRectBytes;
                int totalRegions = moveCount + dirtyCount;
                if (totalRegions > MaxDirtyRegions)
                    return new RawRectangle();

                if (_dirtyRegions.Length < totalRegions)
                    _dirtyRegions = new RawRectangle[totalRegions];

                // 只读本帧实际返回的部分，数组尾部可能仍然保存上一帧的矩形。
                int regionCount = 0;
                for (int i = 0; i < moveCount; i++)
                {
                    if (!AppendDirtyRegion(_moveRects[i].DestinationRect, width, height, ref left, ref top,
                        ref right, ref bottom, ref regionCount))
                        return new RawRectangle();
                }

                for (int i = 0; i < dirtyCount; i++)
                {
                    if (!AppendDirtyRegion(_dirtyRects[i], width, height, ref left, ref top,
                        ref right, ref bottom, ref regionCount))
                        return new RawRectangle();
                }

                _dirtyRegionCount = regionCount;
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

        // 把单个矩形裁剪到桌面范围并记录；返回 false 表示矩形数量已超过固定容量。
        private bool AppendDirtyRegion(RawRectangle rect, int width, int height,
            ref int left, ref int top, ref int right, ref int bottom, ref int regionCount)
        {
            int clippedLeft = Math.Max(0, Math.Min(width, rect.Left));
            int clippedTop = Math.Max(0, Math.Min(height, rect.Top));
            int clippedRight = Math.Max(0, Math.Min(width, rect.Right));
            int clippedBottom = Math.Max(0, Math.Min(height, rect.Bottom));
            if (clippedRight <= clippedLeft || clippedBottom <= clippedTop)
                return true;
            if (regionCount >= _dirtyRegions.Length || regionCount >= MaxDirtyRegions)
                return false;

            _dirtyRegions[regionCount++] = new RawRectangle
            {
                Left = clippedLeft,
                Top = clippedTop,
                Right = clippedRight,
                Bottom = clippedBottom
            };
            left = Math.Min(left, clippedLeft);
            top = Math.Min(top, clippedTop);
            right = Math.Max(right, clippedRight);
            bottom = Math.Max(bottom, clippedBottom);
            return true;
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

        private void SwitchToCpu(Exception ex)
        {
            // 编译器缺失、着色器编译失败或硬件不支持时，等设备重新创建再检测。
            bool unsupported = ex is DllNotFoundException || ex is EntryPointNotFoundException ||
                ex is NotSupportedException ||
                ex.HResult == SharpDX.DXGI.ResultCode.Unsupported.Result.Code;
            _disableGpu = true;
            _gpuRetryAt = unsupported ? 0 : System.Diagnostics.Stopwatch.GetTimestamp() + RetryTicks;
            Utils.FrameDiagnostics.RecordGpuFallback();
            string retryMode = unsupported ? "设备变化后重试" : "30 秒后重试";
            Utils.FrameDiagnostics.RecordEvent($"HDR GPU 转换失败，切换 CPU，{retryMode}：{ex.Message}");
            ResetConversion();
        }

        private byte[] ConvertDesktop(Texture2D texture, ref bool full, RawRectangle region)
        {
            bool fp16 = _sourceFormat == Format.R16G16B16A16_Float;
            bool report = !_hasDesktop || _refreshColor;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var area = full ? new RawRectangle(0, 0, Width, Height) : region;
            byte[] pixels = null;
            // 仅使用新桌面纹理恢复。旧 CPU 的 staging 纹理为 FP16，不能当作 GPU 的 BGRA8 输出。
            bool retry = fp16 && texture != null && _disableGpu && _gpuRetryAt > 0 &&
                System.Diagnostics.Stopwatch.GetTimestamp() >= _gpuRetryAt;
            if (retry)
            {
                ResetConversion();
                _disableGpu = false;
                _gpuRetryAt = 0;
                full = true;
                report = true;
                area = new RawRectangle(0, 0, Width, Height);
            }

            if (fp16 && !_disableGpu)
            {
                try
                {
                    if (_gpu == null)
                        _gpu = new HdrGpuConverter(_device, _context, Width, Height);
                    var converted = _gpu.Convert(texture, area, _display.Scale);
                    pixels = ReadPixels(converted, Format.B8G8R8A8_UNorm, full, area);
                    if (retry)
                        Utils.FrameDiagnostics.RecordEvent("HDR GPU 转换已恢复，刷新整屏");
                }
                catch (Exception ex)
                {
                    if (ex is SharpDXException error && RequiresNewDevice(error.ResultCode.Code))
                        throw;

                    SwitchToCpu(ex);
                    if (texture == null)
                        throw;
                    report = true;
                    full = true;
                    area = new RawRectangle(0, 0, Width, Height);
                }
            }

            if (pixels == null)
            {
                try
                {
                    if (fp16 && _hdrConverter == null)
                        _hdrConverter = new HdrConverter(_display.Scale);
                    pixels = ReadPixels(texture, _sourceFormat, full, area);
                }
                catch (Exception ex) when (fp16)
                {
                    if (ex is SharpDXException error && RequiresNewDevice(error.ResultCode.Code))
                        throw;
                    _legacy = true;
                    _legacyRetryAt = System.Diagnostics.Stopwatch.GetTimestamp() + RetryTicks;
                    Utils.FrameDiagnostics.RecordEvent("HDR CPU 转换失败，准备改用 BGRA8：" + ex.Message);
                    throw;
                }
            }

            _hasDesktop = true;
            _refreshColor = false;
            Utils.FrameDiagnostics.RecordCopy(watch.ElapsedMilliseconds);
            if (report)
            {
                string mode = $"DXGI {Width}x{Height} {_sourceFormat} {_deviceName} {_display.Mode}";
                if (fp16)
                    mode += $" {(_gpu == null ? "CPU" : "GPU")} 转换，白点 {_display.Scale * 80:F1} 尼特";
                ConversionMode = mode;
                Utils.FrameDiagnostics.SetCaptureMode(mode);
                Utils.FrameDiagnostics.RecordEvent($"{mode}，转换及读回 {watch.Elapsed.TotalMilliseconds:F2} ms");
            }
            return pixels;
        }

        private byte[] ReadPixels(Texture2D source, Format format, bool isFullFrame, RawRectangle region)
        {
            if (_stagingTex == null)
                _stagingTex = CreateStagingTexture(Width, Height, format);
            if (source != null)
            {
                if (isFullFrame)
                    _context.CopyResource(source, _stagingTex);
                else
                    CopyRegion(source, _stagingTex, region);
            }

            var mapSource = _context.MapSubresource(_stagingTex, 0, MapMode.Read, MapFlags.None);
            try
            {
                int rowPitch = mapSource.RowPitch;
                int stride = Width * 4;
                int totalSize = checked(stride * Height);

                // 复用缓冲区：分辨率不变时只分配一次，避免每帧 8MB 的 GC 压力。
                if (_pixelBuffer == null || _pixelBuffer.Length != totalSize)
                    _pixelBuffer = new byte[totalSize];

                var pixels = _pixelBuffer;

                if (_hdrConverter != null)
                {
                    // 只转换本次更新的区域，其他位置复用上一帧转换后的 BGRA。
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
                return pixels;
            }
            finally
            {
                _context.UnmapSubresource(_stagingTex, 0);
            }
        }

        private void ResetConversion()
        {
            _hasDesktop = false;
            _gpu?.Dispose();
            _gpu = null;
            _stagingTex?.Dispose();
            _stagingTex = null;
            _hdrConverter = null;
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

        private static bool RequiresNewDevice(int code)
        {
            return code == SharpDX.DXGI.ResultCode.AccessLost.Result.Code ||
                code == SharpDX.DXGI.ResultCode.DeviceReset.Result.Code ||
                code == SharpDX.DXGI.ResultCode.DeviceRemoved.Result.Code ||
                code == SharpDX.DXGI.ResultCode.DeviceHung.Result.Code;
        }

        private void ResetFallbacks()
        {
            PointerInDesktop = false;
            _cursorShape = null;
            _disableGpu = false;
            _gpuRetryAt = 0;
            _legacy = false;
            _legacyRetryAt = 0;
            _cursorShapeFetchFailed = false;
        }

        // DXGI 返回本进程在当前适配器的内存分段用量，集显的本地段也可能使用系统内存。
        internal string DescribeGpuMemory()
        {
            if (_device == null)
                return "显存不可用";
            try
            {
                using (var dxgi = _device.QueryInterface<SharpDX.DXGI.Device>())
                using (var adapter = dxgi.GetParent<Adapter>())
                using (var memory = adapter.QueryInterfaceOrNull<Adapter3>())
                {
                    if (memory == null)
                        return "显存不可用";
                    long local = memory.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local).CurrentUsage;
                    long shared = memory.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal).CurrentUsage;
                    return $"GPU 本地段={local / 1048576.0:F1} MiB，非本地段={shared / 1048576.0:F1} MiB";
                }
            }
            catch (SharpDXException ex)
            {
                return "显存查询失败 " + ex.ResultCode;
            }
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

            ResetConversion();
            _display?.Dispose();
            _display = null;
            ConversionMode = "DXGI 等待首帧";
            _pixelBuffer = null;
            _sourceFormat = Format.Unknown;
            _refreshColor = false;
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
