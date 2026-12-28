using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using LocalRemoteDesktop.Models;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>
    /// DXGI 采集、变化检测与画面编码。旧版会话继续走单块 JPEG 兼容路径；
    /// 新版会话按 128x128 固定分块，纯色/文字细线优先无损，动态区域 JPEG，
    /// 并在区域静止后按固定容量状态数组调度无损补图。
    /// </summary>
    public class ScreenCapture : IDisposable
    {
        public const int TileSize = 128;
        public const int DefaultJpegQuality = 85;
        public const int DefaultHighJpegQuality = 95;
        public const int DefaultStaticRefreshMilliseconds = 300;
        public const int DefaultTargetFps = 60;
        private const int MinJpegQuality = 10;
        private const int MaxJpegQuality = 100;
        private const int MaxStaticRefreshMilliseconds = 5000;

        private int _monitorIndex;
        private int _jpegQuality;
        private int _highJpegQuality = DefaultHighJpegQuality;
        private int _staticRefreshMilliseconds = DefaultStaticRefreshMilliseconds;
        private volatile int _qualityGeneration = 1;
        private CaptureQualityConfig _qualityConfig = new CaptureQualityConfig();
        private int _captureErrors;
        private const int MaxCaptureErrors = 3;
        private const int GdiFrameIntervalMs = 67; // GDI 最多约 15 帧/秒
        private long _lastGdiStart;
        private readonly object _captureLock = new object();
        private bool _disposed;

        private DXGICapture _dxgiCapture;
        private bool _firstFrame = true;
        private bool _hasReportedGdiError;
        private bool _needsDxgiBase;
        private long _retryCaptureAt;
        private const int CaptureRetryMilliseconds = 250;
        private DateTime _nextDxgiRetryUtc = DateTime.MinValue;
        private static readonly TimeSpan DxgiRetryDelay = TimeSpan.FromSeconds(5);

        private ImageCodecInfo _jpegEncoder;
        private EncoderParameters _encoderParams;
        private readonly TileEncoder _tileEncoder;

        // 大面积重绘才并行。每个工作槽独占编码器和临时流，最多暂存 64 块，避免按整屏重复分配。
        private const int MAX_WORKERS = 4;
        private const int PARALLEL_THRESHOLD = 4;
        private const int ENCODE_BATCH_SIZE = 64;
        private readonly int _workerCount = Math.Min(MAX_WORKERS, Math.Max(1, Environment.ProcessorCount - 1));
        private readonly TileEncoder[] _encoders = new TileEncoder[MAX_WORKERS];
        private readonly MemoryStream[] _workerStreams = new MemoryStream[MAX_WORKERS];
        private readonly TileInfo[] _batchTiles = new TileInfo[ENCODE_BATCH_SIZE];
        private readonly List<int> _liveIndices = new List<int>();

        // 最近一次成功采集的整屏 BGRA 像素。静止修复直接读取它，不再重新截屏。
        private byte[] _latestPixels;
        private int _latestWidth;
        private int _latestHeight;
        private byte[] _gdiPixels;

        // 固定容量分块状态，按分辨率创建一次，不在每帧或每块上分配对象。
        private int _tileColumns;
        private int _tileRows;
        private int _tilePixelWidth;
        private int _tilePixelHeight;
        private uint[] _tileVersions;
        private long[] _tileLastChangedTicks;
        private bool[] _tileNeedsLosslessRefresh;
        private TileEncoding[] _tileLastEncoding;
        private bool[] _tileIsQueued;
        // 采集缓冲会被下一帧覆盖，单独保留已编码的像素，用于精确过滤重复重绘。
        private byte[] _encodedPixels;
        private bool[] _tileChangedMask;
        private bool _tileBaseValid;
        private int _repairScanCursor;
        private bool _observedJpeg444Fallback;
        private bool _qualityStateChanged;
        private volatile bool _tileProtocolActive;
        private CursorShapeSnapshot _cursorShapeSnapshot;
        internal volatile bool PointerInDesktop;

        /// <summary>分辨率是否在上次捕获后改变</summary>
        public bool SizeChanged { get; private set; }

        /// <summary>重置尺寸变化标记</summary>
        public void ResetSizeChanged() => SizeChanged = false;

        /// <summary>当前 JPEG 质量（旧版/兼容路径，10-100）</summary>
        public int JpegQuality => _jpegQuality;

        /// <summary>当前画质代数；切换画质或新会话时递增，用于丢弃旧模式采集结果。</summary>
        // 配置变更仍在采集锁内串行执行。发送已编码帧只需读取代数，不能等待下一次 DXGI 取帧。
        internal int QualityGeneration => _qualityGeneration;

        /// <summary>当前会话是否已切换到新版分块协议（无锁读取，供光标线程判断）。</summary>
        internal bool IsTileProtocolActive => _tileProtocolActive;

        /// <summary>最近一次从 DXGI 获取的光标形状；无锁读取，可能为 null（客户端使用默认箭头）。</summary>
        internal CursorShapeSnapshot CurrentCursorShape =>
            System.Threading.Volatile.Read(ref _cursorShapeSnapshot);

        /// <summary>一个分块的编码结果，数据位于整帧输出缓冲的 DataOffset 处。</summary>
        public class TileInfo
        {
            public int X { get; set; }
            public int Y { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public byte[] JpegData { get; set; }
            internal int JpegLength { get; set; }
            internal int DataOffset { get; set; }
            public TileEncoding Encoding { get; set; } = TileEncoding.Jpeg;
            public uint TileVersion { get; set; }
            public bool IsRepair { get; set; }
            internal bool IsLossy { get; set; }
            internal bool Actual444 { get; set; }
        }

        /// <summary>一次采集的结果；分块、旧版 JPEG 或静止修复都使用同一结构。</summary>
        internal sealed class CaptureFrame
        {
            internal List<TileInfo> Tiles { get; } = new List<TileInfo>();
            internal int Width { get; set; }
            internal int Height { get; set; }
            internal bool SkippedPointerUpdate { get; set; }
            internal bool HasDesktopUpdate { get; set; }
            internal bool IsFullFrame { get; set; }
            internal bool UsesTileProtocol { get; set; }
            internal bool CaptureUnavailable { get; set; }
            internal bool IsRepair { get; set; }
            internal int QualityGeneration { get; set; }
        }

        public ScreenCapture(int jpegQuality = DefaultJpegQuality, int monitorIndex = 0)
        {
            _monitorIndex = monitorIndex;
            _jpegQuality = ClampQuality(jpegQuality);

            // 旧版路径继续缓存 GDI+ 编码器，保证老控制端兼容与原生库缺失时的回退。
            _jpegEncoder = Array.Find(ImageCodecInfo.GetImageEncoders(),
                e => e.FormatID == ImageFormat.Jpeg.Guid);
            _encoderParams = new EncoderParameters(1);
            _encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)_jpegQuality);

            _tileEncoder = new TileEncoder(new ImageEncoder());
            _qualityConfig = new CaptureQualityConfig
            {
                UseTileProtocol = false,
                Mode = ImageQualityMode.Smooth,
                JpegQuality = _jpegQuality,
                HighJpegQuality = _highJpegQuality,
                StaticRefreshMilliseconds = _staticRefreshMilliseconds,
                TileSize = ScreenCapture.TileSize,
                TargetFps = DefaultTargetFps,
                Generation = _qualityGeneration,
            };
        }

        private static int ClampQuality(int quality)
            => Math.Max(MinJpegQuality, Math.Min(MaxJpegQuality, quality));

        /// <summary>
        /// 新会话默认先按旧版协议出图，只有收到新控制端画质请求后才切换到分块协议，
        /// 这样旧控制端不会收到无法识别的帧类型。
        /// </summary>
        internal QualityStateInfo ConfigureLegacySession()
        {
            lock (_captureLock)
            {
                _qualityConfig = new CaptureQualityConfig
                {
                    UseTileProtocol = false,
                    Mode = ImageQualityMode.Smooth,
                    JpegQuality = _jpegQuality,
                    HighJpegQuality = _highJpegQuality,
                    StaticRefreshMilliseconds = _staticRefreshMilliseconds,
                    TileSize = ScreenCapture.TileSize,
                    TargetFps = DefaultTargetFps,
                    Generation = ++_qualityGeneration,
                };
                _tileProtocolActive = false;
                ResetTileStateLocked();
                _observedJpeg444Fallback = false;
                _qualityStateChanged = false;
                RequestFullFrameLocked();
                return BuildEffectiveQualityLocked();
            }
        }

        /// <summary>切换本会话画质。重置分块版本并要求下一帧发送完整底图。</summary>
        internal QualityStateInfo ConfigureTileSession(ImageQualityMode mode, int jpeg_quality,
            int high_jpeg_quality, int static_refresh_milliseconds)
        {
            lock (_captureLock)
            {
                _highJpegQuality = ClampQuality(high_jpeg_quality);
                _staticRefreshMilliseconds = Math.Max(0,
                    Math.Min(MaxStaticRefreshMilliseconds, static_refresh_milliseconds));
                _qualityConfig = new CaptureQualityConfig
                {
                    UseTileProtocol = true,
                    Mode = mode,
                    JpegQuality = mode == ImageQualityMode.Lossless ? 0 : ClampQuality(jpeg_quality),
                    HighJpegQuality = _highJpegQuality,
                    StaticRefreshMilliseconds = _staticRefreshMilliseconds,
                    TileSize = ScreenCapture.TileSize,
                    TargetFps = DefaultTargetFps,
                    Generation = ++_qualityGeneration,
                };
                _tileProtocolActive = true;
                ResetTileStateLocked();
                _observedJpeg444Fallback = false;
                _qualityStateChanged = false;
                RequestFullFrameLocked();
                return BuildEffectiveQualityLocked();
            }
        }

        private QualityStateInfo BuildEffectiveQualityLocked()
        {
            var config = _qualityConfig;
            var info = new QualityStateInfo
            {
                Mode = config.Mode,
                JpegQuality = config.Mode == ImageQualityMode.Lossless ? 0 : config.JpegQuality,
                TileSize = config.TileSize,
                StaticRefreshMilliseconds = config.StaticRefreshMilliseconds,
                TargetFps = config.TargetFps,
                Flags = QualityStateInfo.FeaturesAll,
            };

            if (!config.UseTileProtocol)
            {
                info.Mode = ImageQualityMode.Smooth;
                info.JpegQuality = config.JpegQuality;
                info.Chroma = QualityStateInfo.Chroma420;
                info.EncoderType = QualityStateInfo.EncoderGdiFallback;
                info.Flags = 0;
                info.Description = $"旧版兼容 JPEG 4:2:0 Q{config.JpegQuality}";
                return info;
            }

            if (config.Mode == ImageQualityMode.Lossless)
            {
                info.Chroma = QualityStateInfo.ChromaLossless;
                info.EncoderType = QualityStateInfo.EncoderLossless;
                info.Flags = QualityStateInfo.FeatureSolid | QualityStateInfo.FeatureRaw |
                    QualityStateInfo.FeaturePng | QualityStateInfo.FeatureTileProtocol;
                info.Description = "无损分块（Solid/Raw/PNG）";
                return info;
            }

            bool can_444 = _tileEncoder.ImageEncoder.IsJpeg444Supported && !_observedJpeg444Fallback;
            bool is_wic = _tileEncoder.ImageEncoder.IsWicAvailable;
            info.EncoderType = is_wic ? QualityStateInfo.EncoderWic : QualityStateInfo.EncoderGdiFallback;
            if (config.Mode == ImageQualityMode.HighDefinition && can_444)
            {
                info.Chroma = QualityStateInfo.Chroma444;
                info.Description = $"{(is_wic ? "WIC" : "GDI+")} JPEG 4:4:4 Q{config.JpegQuality}";
            }
            else
            {
                info.Chroma = QualityStateInfo.Chroma420;
                string fallback = config.Mode == ImageQualityMode.HighDefinition ? "（4:4:4 回退）" : string.Empty;
                info.Description = $"{(is_wic ? "WIC" : "GDI+")} JPEG 4:2:0 Q{config.JpegQuality}{fallback}";
            }
            if (config.Mode == ImageQualityMode.Smooth)
            {
                string repair_chroma = can_444 ? "4:4:4" : "4:2:0";
                info.Description += $"，静止后 {repair_chroma} Q{config.HighJpegQuality} 补图";
            }
            else
                info.Description += "，静止后无损修复";
            return info;
        }

        /// <summary>读取当前实际生效画质，供运行期编码器回退时补发 QualityState。</summary>
        internal QualityStateInfo GetEffectiveQuality()
        {
            lock (_captureLock)
                return BuildEffectiveQualityLocked();
        }

        /// <summary>返回并清除“实际编码回退导致画质状态变化”标记。</summary>
        internal bool ConsumeQualityChanged()
        {
            lock (_captureLock)
            {
                if (!_qualityStateChanged)
                    return false;
                _qualityStateChanged = false;
                return true;
            }
        }

        /// <summary>
        /// 让下一次捕获必定产出完整画面。
        /// 新会话不能依赖「画面发生变化」来出图：静止桌面上 DXGI 不再交付新帧，
        /// 控制端会一直黑屏。清掉变化缓存后，下一次捕获按首帧处理。
        /// </summary>
        public void RequestFullFrame()
        {
            lock (_captureLock)
                RequestFullFrameLocked();
        }

        private void RequestFullFrameLocked()
        {
            _firstFrame = true;
            SizeChanged = true;
            _tileBaseValid = false;
            _repairScanCursor = 0;
            ClearRepairFlagsLocked();
        }

        private void ClearRepairFlagsLocked()
        {
            if (_tileNeedsLosslessRefresh == null)
                return;
            Array.Clear(_tileNeedsLosslessRefresh, 0, _tileNeedsLosslessRefresh.Length);
            Array.Clear(_tileIsQueued, 0, _tileIsQueued.Length);
        }

        /// <summary>运行时修改旧版/兼容 JPEG 质量，下一帧生效。</summary>
        public void SetJpegQuality(int quality)
        {
            var clamped = ClampQuality(quality);
            lock (_captureLock)
            {
                if (_disposed || _encoderParams == null)
                    return;
                if (_jpegQuality == clamped)
                    return;

                var replacement = new EncoderParameter(Encoder.Quality, (long)clamped);
                var previous = _encoderParams.Param[0];
                _encoderParams.Param[0] = replacement;
                _jpegQuality = clamped;
                if (!_qualityConfig.UseTileProtocol)
                    _qualityConfig.JpegQuality = clamped;
                previous.Dispose();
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
                ReleaseCaptureResourcesLocked();
            }
        }

        // 保留显示器选择与编码参数。下次有会话时重新创建设备并发送整屏。
        internal void ReleaseIdleResources()
        {
            lock (_captureLock)
            {
                ReleaseCaptureResourcesLocked();
                ReleaseTileArraysLocked();
                ReleaseWorkerBuffers();
                _gdiPixels = null;
            }
        }

        private void ReleaseCaptureResourcesLocked()
        {
            _retryCaptureAt = 0;
            _captureErrors = 0;
            PointerInDesktop = false;
            System.Threading.Volatile.Write(ref _cursorShapeSnapshot, null);
            _dxgiCapture?.Dispose();
            _dxgiCapture = null;
            _firstFrame = true;
            _nextDxgiRetryUtc = DateTime.MinValue;
            _latestPixels = null;
            _latestWidth = 0;
            _latestHeight = 0;
            ResetTileStateLocked();
        }

        private void ResetTileStateLocked()
        {
            _tileBaseValid = false;
            _repairScanCursor = 0;
            if (_tileVersions != null)
                Array.Clear(_tileVersions, 0, _tileVersions.Length);
            if (_tileLastChangedTicks != null)
                Array.Clear(_tileLastChangedTicks, 0, _tileLastChangedTicks.Length);
            ClearRepairFlagsLocked();
            if (_tileLastEncoding != null)
                Array.Clear(_tileLastEncoding, 0, _tileLastEncoding.Length);
            if (_tileChangedMask != null)
                Array.Clear(_tileChangedMask, 0, _tileChangedMask.Length);
        }

        private void ReleaseTileArraysLocked()
        {
            _tileColumns = 0;
            _tileRows = 0;
            _tilePixelWidth = 0;
            _tilePixelHeight = 0;
            _tileVersions = null;
            _tileLastChangedTicks = null;
            _tileNeedsLosslessRefresh = null;
            _tileLastEncoding = null;
            _tileIsQueued = null;
            _encodedPixels = null;
            _tileChangedMask = null;
            _tileBaseValid = false;
        }

        private void EnsureTileStateLocked(int width, int height, int tile_size)
        {
            int columns = (width + tile_size - 1) / tile_size;
            int rows = (height + tile_size - 1) / tile_size;
            if (_tileVersions != null && _tileColumns == columns && _tileRows == rows &&
                _tilePixelWidth == width && _tilePixelHeight == height)
                return;

            _tileColumns = columns;
            _tileRows = rows;
            _tilePixelWidth = width;
            _tilePixelHeight = height;
            int count = checked(columns * rows);
            _tileVersions = new uint[count];
            _tileLastChangedTicks = new long[count];
            _tileNeedsLosslessRefresh = new bool[count];
            _tileLastEncoding = new TileEncoding[count];
            _tileIsQueued = new bool[count];
            _encodedPixels = new byte[checked(width * height * 4)];
            _tileChangedMask = new bool[count];
            _tileBaseValid = false;
            _repairScanCursor = 0;
        }

        /// <summary>获取当前捕获的显示器索引</summary>
        public int GetMonitorIndex() => _monitorIndex;

        /// <summary>
        /// 公开接口保留旧行为：返回变化的 Tile 列表，首个 Tile 持有精确长度的 JPEG。
        /// 主流程使用 CaptureChangedFrame 以复用整帧输出缓冲。
        /// </summary>
        public List<TileInfo> CaptureChangedTiles()
        {
            using (var output = new MemoryStream())
            {
                var frame = CaptureChangedFrame(output);
                if (frame.Tiles.Count != 0)
                {
                    if (!frame.UsesTileProtocol)
                    {
                        frame.Tiles[0].JpegData = output.ToArray();
                    }
                    else
                    {
                        // 公开接口返回的字节数组必须独立于临时流，分块模式也复制精确切片。
                        foreach (var tile in frame.Tiles)
                        {
                            var copy = new byte[tile.JpegLength];
                            Buffer.BlockCopy(output.GetBuffer(), tile.DataOffset, copy, 0, tile.JpegLength);
                            tile.JpegData = copy;
                            tile.DataOffset = 0;
                        }
                    }
                }
                return frame.Tiles;
            }
        }

        // 旧调用签名保留给测试/兼容调用；新流程使用 CaptureChangedFrame。
        internal List<TileInfo> CaptureChangedTiles(MemoryStream output, out int width, out int height,
            out bool skippedPointerUpdate)
        {
            var frame = CaptureChangedFrame(output);
            width = frame.Width;
            height = frame.Height;
            skippedPointerUpdate = frame.SkippedPointerUpdate;
            return frame.Tiles;
        }

        /// <summary>捕获下一批变化画面。返回空列表表示静止或本次无法取得画面。</summary>
        internal CaptureFrame CaptureChangedFrame(MemoryStream output)
        {
            var result = new CaptureFrame();
            lock (_captureLock)
            {
                if (_disposed)
                    return result;
                output.SetLength(0);
                output.Position = 0;
                var config = _qualityConfig.Clone();
                result.UsesTileProtocol = config.UseTileProtocol;
                result.QualityGeneration = config.Generation;

                if (System.Diagnostics.Stopwatch.GetTimestamp() < _retryCaptureAt)
                    return result;

                // 1. 延迟初始化 DXGI
                if (_dxgiCapture == null || !_dxgiCapture.Initialized)
                {
                    DateTime now = DateTime.UtcNow;
                    if (now < _nextDxgiRetryUtc)
                        return FallbackCaptureFrame(output, config);

                    _dxgiCapture?.Dispose();
                    _dxgiCapture = new DXGICapture();
                    if (!_dxgiCapture.Initialize(_monitorIndex))
                    {
                        // DXGI 不可用时回退 GDI，并限流重试，避免每帧反复创建设备。
                        Utils.FrameDiagnostics.SetCaptureMode("GDI");
                        _dxgiCapture.Dispose();
                        _dxgiCapture = null;
                        _nextDxgiRetryUtc = now.Add(DxgiRetryDelay);
                        return FallbackCaptureFrame(output, config);
                    }

                    _nextDxgiRetryUtc = DateTime.MinValue;
                }

                // 2. 捕获帧。dirtyRect 是本帧变化区域包围盒；空表示无法判断，按整屏处理。
                // 显示器拓扑或 HDR 切换也会在 DXGI 内部重建设备，旧底图随之失效。
                if (!_dxgiCapture.HasDesktop)
                    _needsDxgiBase = true;
                bool acquired = _dxgiCapture.TryAcquireNextFrame(_firstFrame || _needsDxgiBase,
                    out byte[] pixels, out bool sizeChanged, out SharpDX.Mathematics.Interop.RawRectangle dirtyRect);
                PointerInDesktop = _dxgiCapture.PointerInDesktop;
                System.Threading.Volatile.Write(ref _cursorShapeSnapshot, _dxgiCapture.CursorShape);
                Utils.FrameDiagnostics.ReportResourcesIfDue(_dxgiCapture);
                if (!acquired)
                {
                    result.SkippedPointerUpdate = _dxgiCapture.SkippedPointerUpdate;
                    if (!_dxgiCapture.HasDesktop)
                        _needsDxgiBase = true;
                    // 普通静止超时不触发重建。真正失败后重新取整屏，避免漏掉变化区域。
                    if (_dxgiCapture.CaptureFailed)
                    {
                        _needsDxgiBase = true;
                        _firstFrame = true;
                        _tileBaseValid = false;
                        if (++_captureErrors >= MaxCaptureErrors)
                        {
                            _dxgiCapture.Dispose();
                            _dxgiCapture = null;
                            _latestPixels = null;
                            _captureErrors = 0;
                            _nextDxgiRetryUtc = DateTime.UtcNow.Add(DxgiRetryDelay);
                            Utils.FrameDiagnostics.SetCaptureMode("GDI");
                            Utils.FrameDiagnostics.RecordEvent("DXGI 连续采集失败，回退 GDI 并延时重试");
                        }
                    }
                    // GDI 补出的底图不能证明 DXGI 已恢复。新设备未出帧时继续用 GDI 比较变化。
                    return _firstFrame || _needsDxgiBase ? FallbackCaptureFrame(output, config) : result;
                }

                try
                {
                    _captureErrors = 0;
                    int width = _dxgiCapture.Width;
                    int height = _dxgiCapture.Height;
                    result.Width = width;
                    result.Height = height;
                    if (width <= 0 || height <= 0)
                        return result;

                    if (_needsDxgiBase)
                    {
                        RequestFullFrameLocked();
                        _needsDxgiBase = false;
                        _hasReportedGdiError = false;
                    }
                    bool is_full = _firstFrame || sizeChanged ||
                        dirtyRect.Right <= dirtyRect.Left || dirtyRect.Bottom <= dirtyRect.Top;

                    if (sizeChanged || _firstFrame)
                    {
                        SizeChanged = true;
                        Utils.FrameDiagnostics.RecordEvent($"被控端 DXGI 首帧 {width}x{height}，" +
                            Utils.FrameDiagnostics.DescribePixels(pixels, width, height));
                    }

                    _latestPixels = pixels;
                    _latestWidth = width;
                    _latestHeight = height;

                    if (!config.UseTileProtocol)
                    {
                        if (is_full)
                        {
                            dirtyRect = new SharpDX.Mathematics.Interop.RawRectangle
                            {
                                Right = width,
                                Bottom = height
                            };
                        }
                        EncodeJpeg(output, pixels, width, height, dirtyRect);
                        result.Tiles.Add(new TileInfo
                        {
                            X = dirtyRect.Left,
                            Y = dirtyRect.Top,
                            Width = dirtyRect.Right - dirtyRect.Left,
                            Height = dirtyRect.Bottom - dirtyRect.Top,
                            JpegData = output.GetBuffer(),
                            JpegLength = (int)output.Length,
                            DataOffset = 0,
                            Encoding = TileEncoding.Jpeg,
                        });
                        result.IsFullFrame = is_full;
                        _firstFrame = false;
                        return result;
                    }

                    EnsureTileStateLocked(width, height, config.TileSize);
                    if (_firstFrame || sizeChanged || !_tileBaseValid)
                    {
                        // 首帧、切屏和补图请求必须完整发送，不能按前一帧过滤。
                        EncodeTiledFullFrameLocked(output, pixels, width, height, config, result);
                        return result;
                    }

                    result.HasDesktopUpdate = true;
                    if (is_full)
                    {
                        // 没有脏矩形时 DXGI 读回整屏，但画面可能仅有小范围变化。
                        for (int i = 0; i < _tileChangedMask.Length; i++)
                            _tileChangedMask[i] = true;
                    }
                    else
                    {
                        MarkChangedTilesLocked(width, height, config.TileSize, dirtyRect);
                    }
                    EncodeChangedTilesLocked(output, pixels, width, height, config, result);
                    return result;
                }
                finally
                {
                    _dxgiCapture?.ReleaseFrame();
                }
            }
        }

        private void MarkChangedTilesLocked(int width, int height, int tile_size,
            SharpDX.Mathematics.Interop.RawRectangle dirty_rect)
        {
            int count = _tileColumns * _tileRows;
            Array.Clear(_tileChangedMask, 0, count);
            int region_count = _dxgiCapture.DirtyRegionCount;
            var regions = _dxgiCapture.DirtyRegions;
            if (region_count > 0)
            {
                for (int i = 0; i < region_count; i++)
                    MarkTileRectLocked(regions[i], width, height, tile_size);
                return;
            }

            // 个别驱动只返回包围盒，没有逐矩形元数据；退化为按包围盒覆盖分块。
            MarkTileRectLocked(dirty_rect, width, height, tile_size);
        }

        private void MarkTileRectLocked(SharpDX.Mathematics.Interop.RawRectangle rect, int width,
            int height, int tile_size)
        {
            int left = Math.Max(0, Math.Min(width, rect.Left));
            int top = Math.Max(0, Math.Min(height, rect.Top));
            int right = Math.Max(0, Math.Min(width, rect.Right));
            int bottom = Math.Max(0, Math.Min(height, rect.Bottom));
            if (right <= left || bottom <= top)
                return;
            int column_start = left / tile_size;
            int column_end = (right - 1) / tile_size;
            int row_start = top / tile_size;
            int row_end = (bottom - 1) / tile_size;
            for (int row = row_start; row <= row_end; row++)
            {
                int row_offset = row * _tileColumns;
                for (int column = column_start; column <= column_end; column++)
                    _tileChangedMask[row_offset + column] = true;
            }
        }

        private void EncodeTiledFullFrameLocked(MemoryStream output, byte[] pixels, int width, int height,
            CaptureQualityConfig config, CaptureFrame result)
        {
            _liveIndices.Clear();
            for (int index = 0; index < _tileVersions.Length; index++)
                _liveIndices.Add(index);
            EncodeLiveTilesLocked(output, pixels, width, config, result);
            Buffer.BlockCopy(pixels, 0, _encodedPixels, 0, _encodedPixels.Length);
            result.IsFullFrame = true;
            _tileBaseValid = true;
            _firstFrame = false;
            _repairScanCursor = 0;
        }

        private void EncodeChangedTilesLocked(MemoryStream output, byte[] pixels, int width, int height,
            CaptureQualityConfig config, CaptureFrame result)
        {
            // 在进入原生逐行比较前校验两份 BGRA 缓冲的尺寸。分块边界由当前像素网格计算。
            if (width != _tilePixelWidth || height != _tilePixelHeight || pixels.Length < _encodedPixels.Length)
                throw new InvalidDataException("分块对照图与当前画面尺寸不一致");

            _liveIndices.Clear();
            for (int index = 0; index < _tileChangedMask.Length; index++)
            {
                if (!_tileChangedMask[index])
                    continue;
                GetTileBounds(index, config.TileSize, out int x, out int y, out int tile_width, out int tile_height);
                if (HasPixelChanges(pixels, width, x, y, tile_width, tile_height))
                    _liveIndices.Add(index);
            }
            if (_liveIndices.Count == 0)
                return;

            EncodeLiveTilesLocked(output, pixels, width, config, result);
            if (_liveIndices.Count == _tileVersions.Length)
            {
                // 大范围切换窗口时一次更新整张对照图，避免逐块逐行拷贝。
                Buffer.BlockCopy(pixels, 0, _encodedPixels, 0, _encodedPixels.Length);
                return;
            }
            foreach (var tile in result.Tiles)
            {
                for (int row = tile.Y; row < tile.Y + tile.Height; row++)
                {
                    int offset = (row * width + tile.X) * 4;
                    Buffer.BlockCopy(pixels, offset, _encodedPixels, offset, tile.Width * 4);
                }
            }
        }

        private void EncodeLiveTilesLocked(MemoryStream output, byte[] pixels, int width,
            CaptureQualityConfig config, CaptureFrame result)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            var primary = GetCaptureEncoder();
            bool can_parallelize = primary != _tileEncoder && _workerCount > 1 &&
                _liveIndices.Count >= PARALLEL_THRESHOLD && PrepareWorkerBuffers();

            for (int start = 0; start < _liveIndices.Count; start += ENCODE_BATCH_SIZE)
            {
                int count = Math.Min(ENCODE_BATCH_SIZE, _liveIndices.Count - start);
                if (can_parallelize)
                    EncodeBatchInParallel(start, count, pixels, width, config);

                for (int slot = 0; slot < count; slot++)
                {
                    int index = _liveIndices[start + slot];
                    TileInfo tile;
                    if (can_parallelize)
                    {
                        tile = _batchTiles[slot];
                        _batchTiles[slot] = null;
                        int offset = (int)output.Position;
                        output.Write(tile.JpegData, tile.DataOffset, tile.JpegLength);
                        tile.DataOffset = offset;
                        tile.JpegData = output.GetBuffer();
                    }
                    else
                    {
                        tile = EncodeLiveTile(primary, output, pixels, width, config, index);
                    }
                    ObserveEncodingFallback(tile, config);
                    _tileVersions[index] = tile.TileVersion;
                    _tileLastChangedTicks[index] = now;
                    _tileIsQueued[index] = false;
                    _tileLastEncoding[index] = tile.Encoding;
                    _tileNeedsLosslessRefresh[index] = tile.IsLossy && config.Mode != ImageQualityMode.Lossless;
                    result.Tiles.Add(tile);
                }
            }
        }

        private TileInfo EncodeLiveTile(TileEncoder encoder, MemoryStream stream, byte[] pixels, int width,
            CaptureQualityConfig config, int index)
        {
            GetTileBounds(index, config.TileSize, out int x, out int y, out int tile_width, out int tile_height);
            return encoder.EncodeTile(pixels, width, x, y, tile_width, tile_height, config.Mode,
                config.JpegQuality, config.HighJpegQuality, false, _tileVersions[index] + 1, stream, out _, out _);
        }

        private void EncodeBatchInParallel(int start, int count, byte[] pixels, int width, CaptureQualityConfig config)
        {
            // 同一工作槽不并发使用。全部完成后采集线程再按原顺序提交版本和像素。
            Parallel.For(0, _workerCount, worker =>
            {
                MemoryStream stream = _workerStreams[worker];
                stream.SetLength(0);
                for (int slot = worker; slot < count; slot += _workerCount)
                {
                    int index = _liveIndices[start + slot];
                    _batchTiles[slot] = EncodeLiveTile(_encoders[worker], stream, pixels, width, config, index);
                }
            });
        }

        private TileEncoder GetCaptureEncoder()
        {
            // UI 创建的 WIC 对象跨 STA/MTA 调用会拖慢每个分块。采集线程首次使用时在 MTA 内创建。
            if (System.Threading.Thread.CurrentThread.GetApartmentState() != System.Threading.ApartmentState.MTA)
                return _tileEncoder;
            if (_encoders[0] == null)
                _encoders[0] = new TileEncoder(new ImageEncoder());
            return HasSameCapabilities(_encoders[0]) ? _encoders[0] : _tileEncoder;
        }

        private bool HasSameCapabilities(TileEncoder encoder)
        {
            return encoder.ImageEncoder.IsJpeg444Supported == _tileEncoder.ImageEncoder.IsJpeg444Supported &&
                encoder.ImageEncoder.IsWicAvailable == _tileEncoder.ImageEncoder.IsWicAvailable;
        }

        private bool PrepareWorkerBuffers()
        {
            for (int i = 0; i < _workerCount; i++)
            {
                if (_encoders[i] == null)
                    _encoders[i] = new TileEncoder(new ImageEncoder());
                // 各编码器能力必须一致，否则整帧沿用原编码器，避免不同分块使用不同色度采样。
                if (!HasSameCapabilities(_encoders[i]))
                    return false;
                if (_workerStreams[i] == null)
                    _workerStreams[i] = new MemoryStream();
            }
            return true;
        }

        private void ReleaseWorkerBuffers()
        {
            Array.Clear(_batchTiles, 0, _batchTiles.Length);
            for (int i = 0; i < _workerCount; i++)
            {
                _workerStreams[i]?.Dispose();
                _workerStreams[i] = null;
                _encoders[i]?.Dispose();
                _encoders[i] = null;
            }
        }

        private void GetTileBounds(int index, int tile_size, out int x, out int y,
            out int width, out int height)
        {
            int column = index % _tileColumns;
            int row = index / _tileColumns;
            x = column * tile_size;
            y = row * tile_size;
            width = Math.Min(tile_size, _tilePixelWidth - x);
            height = Math.Min(tile_size, _tilePixelHeight - y);
        }

        private void ObserveEncodingFallback(TileInfo tile, CaptureQualityConfig config)
        {
            // 探测通过但运行期 WIC 4:4:4 编码失败并回退 4:2:0 时，标记画质状态需要更新。
            if (tile.IsLossy && !tile.Actual444 && _tileEncoder.ImageEncoder.IsJpeg444Supported &&
                (config.Mode == ImageQualityMode.HighDefinition || tile.IsRepair) &&
                !_observedJpeg444Fallback)
            {
                _observedJpeg444Fallback = true;
                _qualityStateChanged = true;
            }
        }

        // Windows CRT 的 memcmp 对整行做精确比较。ref byte 只在这次同步调用期间固定数组位置。
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "memcmp")]
        private static extern int CompareBytes(ref byte current, ref byte previous, UIntPtr count);

        private bool HasPixelChanges(byte[] pixels, int full_width, int x, int y, int width, int height)
        {
            var row_bytes = new UIntPtr((uint)(width * 4));
            for (int row = y; row < y + height; row++)
            {
                int start = (row * full_width + x) * 4;
                if (CompareBytes(ref pixels[start], ref _encodedPixels[start], row_bytes) != 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 静止修复：从最近一次完整像素中读取已停止变化的有损分块，按预算编码。
        /// 返回的 Tile 已标记 IsQueued；发送失败或被新画面替换时由调用方 RequeueRepairs。
        /// </summary>
        internal CaptureFrame CaptureDueRepairs(MemoryStream output, int max_tiles, int max_bytes)
        {
            lock (_captureLock)
            {
                if (_disposed)
                    return new CaptureFrame();
                output.SetLength(0);
                output.Position = 0;
            }
            return CaptureDueRepairsCore(output, max_tiles, max_bytes, false);
        }

        /// <summary>
        /// 将到期修复分块追加到已有实时帧输出缓冲，修复分块随实时帧一起发送，
        /// 避免连续动画时后台修复长期得不到调度。
        /// </summary>
        internal CaptureFrame AppendDueRepairs(MemoryStream output, int max_tiles, int max_bytes)
        {
            return CaptureDueRepairsCore(output, max_tiles, max_bytes, true);
        }

        private CaptureFrame CaptureDueRepairsCore(MemoryStream output, int max_tiles, int max_bytes,
            bool append)
        {
            var result = new CaptureFrame();
            lock (_captureLock)
            {
                if (_disposed || !_qualityConfig.UseTileProtocol || !_tileBaseValid || _firstFrame ||
                    _latestPixels == null || _tileColumns <= 0 || _tileRows <= 0)
                    return result;
                var config = _qualityConfig.Clone();
                result.UsesTileProtocol = true;
                result.IsRepair = true;
                result.QualityGeneration = config.Generation;
                result.Width = _latestWidth;
                result.Height = _latestHeight;
                if (_latestWidth != _tilePixelWidth || _latestHeight != _tilePixelHeight)
                    return result;

                if (append)
                {
                    output.Position = output.Length;
                }
                else
                {
                    output.SetLength(0);
                    output.Position = 0;
                }
                long start_length = output.Length;
                int count = _tileColumns * _tileRows;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long wait_ticks = (long)Math.Max(0, config.StaticRefreshMilliseconds) *
                    System.Diagnostics.Stopwatch.Frequency / 1000;
                int start = _repairScanCursor % count;
                for (int scanned = 0; scanned < count && result.Tiles.Count < max_tiles; scanned++)
                {
                    int index = (start + scanned) % count;
                    if (!_tileNeedsLosslessRefresh[index] || _tileIsQueued[index])
                        continue;
                    if (now - _tileLastChangedTicks[index] < wait_ticks)
                        continue;
                    if (result.Tiles.Count > 0 && output.Length - start_length >= max_bytes)
                        break;

                    int x, y, width, height;
                    GetTileBounds(index, config.TileSize, out x, out y, out width, out height);
                    try
                    {
                        var tile = GetCaptureEncoder().EncodeTile(_latestPixels, _latestWidth, x, y, width, height,
                            config.Mode, config.JpegQuality, config.HighJpegQuality, true,
                            _tileVersions[index], output, out _, out _);
                        ObserveEncodingFallback(tile, config);
                        _tileIsQueued[index] = true;
                        _tileNeedsLosslessRefresh[index] = false;
                        _tileLastEncoding[index] = tile.Encoding;
                        result.Tiles.Add(tile);
                    }
                    catch (Exception ex)
                    {
                        Utils.FrameDiagnostics.RecordEvent("静止修复编码失败：" + ex.Message);
                        break;
                    }
                    _repairScanCursor = (index + 1) % count;
                }
                return result;
            }
        }

        /// <summary>修复帧被新画面替换或发送失败时，恢复同一版本分块的待修复标记。</summary>
        internal void RequeueRepairs(IList<TileInfo> tiles)
        {
            if (tiles == null || tiles.Count == 0)
                return;
            lock (_captureLock)
            {
                if (_disposed || !_qualityConfig.UseTileProtocol || _tileVersions == null ||
                    _tileColumns <= 0)
                    return;
                int tile_size = _qualityConfig.TileSize;
                foreach (var tile in tiles)
                {
                    if (tile == null || !tile.IsRepair)
                        continue;
                    int column = tile.X / tile_size;
                    int row = tile.Y / tile_size;
                    if (column < 0 || column >= _tileColumns || row < 0 || row >= _tileRows)
                        continue;
                    int index = row * _tileColumns + column;
                    // 分块版本已变化说明期间有更新画面，旧修复不能复活。
                    if (_tileVersions[index] != tile.TileVersion)
                        continue;
                    _tileIsQueued[index] = false;
                    _tileNeedsLosslessRefresh[index] = true;
                }
            }
        }

        /// <summary>
        /// 将 BGRA32 像素数据中指定区域编码为 JPEG（旧版兼容路径，GDI+ 4:2:0）。
        /// 只编码脏矩形时，JPEG 体积和编码耗时都随区域面积下降。
        /// </summary>
        private void EncodeJpeg(MemoryStream output, byte[] pixels, int width, int height,
            SharpDX.Mathematics.Interop.RawRectangle region)
        {
            int regionWidth = Math.Min(region.Right - region.Left, width - region.Left);
            int regionHeight = Math.Min(region.Bottom - region.Top, height - region.Top);
            if (regionWidth <= 0 || regionHeight <= 0)
                throw new InvalidDataException("画面区域无效");

            var encodeWatch = System.Diagnostics.Stopwatch.StartNew();
            using (var bmp = new Bitmap(regionWidth, regionHeight, PixelFormat.Format32bppArgb))
            {
                var bmpData = bmp.LockBits(new Rectangle(0, 0, regionWidth, regionHeight),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int sourceStride = width * 4;
                    int regionStride = regionWidth * 4;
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
                bmp.Save(output, _jpegEncoder, _encoderParams);
                encodeWatch.Stop();
                Utils.FrameDiagnostics.RecordEncode(encodeWatch.ElapsedMilliseconds);
            }
        }

        /// <summary>GDI 回退捕获：DXGI 不可用时整屏截图，再复用同一套分块编码流程。</summary>
        private CaptureFrame FallbackCaptureFrame(MemoryStream output, CaptureQualityConfig config)
        {
            var result = new CaptureFrame();
            result.UsesTileProtocol = config.UseTileProtocol;
            result.QualityGeneration = config.Generation;
            Utils.FrameDiagnostics.ReportResourcesIfDue(null);
            try
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long elapsed = (now - _lastGdiStart) * 1000 / System.Diagnostics.Stopwatch.Frequency;
                if (_lastGdiStart != 0 && elapsed < GdiFrameIntervalMs)
                    System.Threading.Thread.Sleep(GdiFrameIntervalMs - (int)elapsed);
                _lastGdiStart = System.Diagnostics.Stopwatch.GetTimestamp();
                var screens = System.Windows.Forms.Screen.AllScreens;
                int idx = Math.Max(0, Math.Min(_monitorIndex, screens.Length - 1));
                var bounds = screens[idx].Bounds;
                int width = bounds.Width;
                int height = bounds.Height;
                result.Width = width;
                result.Height = height;

                PointerInDesktop = false;
                System.Threading.Volatile.Write(ref _cursorShapeSnapshot, null);
                using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    using (new DesktopCursor.GdiCursorSuppressor())
                    {
                        g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size,
                            CopyPixelOperation.SourceCopy);
                    }

                    if (!config.UseTileProtocol)
                    {
                        bmp.Save(output, _jpegEncoder, _encoderParams);
                        result.Tiles.Add(new TileInfo
                        {
                            Width = width,
                            Height = height,
                            JpegData = output.GetBuffer(),
                            JpegLength = (int)output.Length,
                            DataOffset = 0,
                            Encoding = TileEncoding.Jpeg,
                        });
                        result.IsFullFrame = true;
                        if (_firstFrame || _hasReportedGdiError)
                        {
                            SizeChanged = true;
                            Utils.FrameDiagnostics.RecordEvent($"被控端 GDI 截图 {width}x{height}，JPEG {output.Length} 字节");
                        }
                        _firstFrame = false;
                        _hasReportedGdiError = false;
                        return result;
                    }

                    // GDI 已由 GdiFrameIntervalMs 限速，无变化时无需再等一次空闲间隔。
                    result.HasDesktopUpdate = true;
                    CopyBitmapToBgra(bmp, width, height);
                    _latestPixels = _gdiPixels;
                    _latestWidth = width;
                    _latestHeight = height;
                    EnsureTileStateLocked(width, height, config.TileSize);
                    bool base_valid_before = _tileBaseValid;
                    bool full = _firstFrame || !base_valid_before;
                    bool should_report = _firstFrame || _hasReportedGdiError;
                    if (full)
                    {
                        EncodeTiledFullFrameLocked(output, _gdiPixels, width, height, config, result);
                    }
                    else
                    {
                        // GDI 没有脏矩形，复用与 DXGI 相同的逐块像素比较。
                        for (int i = 0; i < _tileChangedMask.Length; i++)
                            _tileChangedMask[i] = true;
                        EncodeChangedTilesLocked(output, _gdiPixels, width, height, config, result);
                    }
                    if (should_report)
                    {
                        SizeChanged = true;
                        Utils.FrameDiagnostics.RecordEvent($"被控端 GDI 分块截图 {width}x{height}，" +
                            $"本次 {result.Tiles.Count} 块，共 {output.Length} 字节");
                    }
                    _firstFrame = false;
                    _hasReportedGdiError = false;
                }
            }
            catch (Exception ex)
            {
                HandleCaptureFailureLocked(result, ex);
            }
            return result;
        }

        private void HandleCaptureFailureLocked(CaptureFrame result, Exception error)
        {
            if (!_hasReportedGdiError)
                Utils.FrameDiagnostics.RecordEvent($"被控端截图失败，等待桌面恢复：{error.Message}");
            _hasReportedGdiError = true;
            // 丢弃半帧、旧指针和补图。保留 DXGI 的重试间隔，避免桌面不可用时反复创建设备。
            var retry_dxgi = _nextDxgiRetryUtc;
            ReleaseCaptureResourcesLocked();
            _nextDxgiRetryUtc = retry_dxgi;
            _retryCaptureAt = System.Diagnostics.Stopwatch.GetTimestamp() +
                CaptureRetryMilliseconds * System.Diagnostics.Stopwatch.Frequency / 1000;
            result.Tiles.Clear();
            result.Width = 0;
            result.Height = 0;
            result.IsFullFrame = false;
            result.HasDesktopUpdate = false;
            result.CaptureUnavailable = true;
        }

        private void CopyBitmapToBgra(Bitmap bitmap, int width, int height)
        {
            int stride = width * 4;
            int length = checked(stride * height);
            if (_gdiPixels == null || _gdiPixels.Length != length)
                _gdiPixels = new byte[length];
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (data.Stride == stride)
                {
                    Marshal.Copy(data.Scan0, _gdiPixels, 0, length);
                    return;
                }
                for (int row = 0; row < height; row++)
                {
                    IntPtr source = IntPtr.Add(data.Scan0, row * data.Stride);
                    Marshal.Copy(source, _gdiPixels, row * stride, stride);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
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
                if (_disposed)
                    return;
                _disposed = true;
                _dxgiCapture?.Dispose();
                _dxgiCapture = null;
                ReleaseWorkerBuffers();
                _tileEncoder.Dispose();
                _encoderParams?.Dispose();
                _encoderParams = null;
                _latestPixels = null;
                _gdiPixels = null;
                ReleaseTileArraysLocked();
            }
        }
    }
}
