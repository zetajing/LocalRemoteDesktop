using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using STATSTG = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>
    /// 屏幕图像编码器：优先使用 Windows Imaging Component（WIC）编码 JPEG（支持 4:4:4 / 4:2:0 与质量调节）
    /// 和 PNG（无损）；WIC 不可用或编码失败时，JPEG 自动回退到 GDI+（固定 4:2:0），PNG 返回 false。
    /// </summary>
    /// <remarks>
    /// 线程约定：WIC 工厂、内部输出缓冲和 GDI+ 编码参数都会复用，实例不是线程安全的。
    /// 主程序只在同一个采集线程串行调用；Dispose 必须在采集线程停止后执行，不能与编码并发。
    /// 输出流约定：output 必须可写且可定位（通常为 MemoryStream）。每次编码会先清空 output（Length=0、Position=0）；
    /// 成功后 output 从位置 0 开始仅包含本次编码的完整数据，Length 等于实际字节数，Position 位于末尾；
    /// 失败时 output 被清空（Length=0、Position=0），不会残留 WIC 或 GDI+ 的半截数据。
    /// </remarks>
    public sealed class ImageEncoder : IDisposable
    {
        private const int MIN_QUALITY = 1;
        private const int MAX_QUALITY = 100;
        private const int DEFAULT_QUALITY = 85;
        private const int WIC_DPI = 96; // 写入 JPEG/PNG 头部的分辨率元数据，不影响像素
        private const int WIC_PROBE_SIZE = 16; // 启动时探测 4:4:4 的合成图边长（像素）
        private const int WIC_PROBE_QUALITY = 80;
        private const int WIC_OUTPUT_INITIAL_CAPACITY = 256 * 1024; // WIC 输出缓冲初始容量（字节），按需自动增长
        private const int GDI_OUTPUT_INITIAL_CAPACITY = 64 * 1024;
        // WICBitmapEncoderNoCache；内存 IStream 必须用 2，用 CacheInMemory(0) 会返回 WINCODEC_ERR_UNSUPPORTEDOPERATION。
        private const uint WIC_ENCODER_NO_CACHE = 2;
        private const ushort PROPBAG2_TYPE_DATA = 1;
        private const ushort VT_UI1 = 17; // JpegYCrCbSubsampling 只接受 VT_UI1（实测 VT_I4 报错并静默回退 4:2:0）
        private const ushort VT_R4 = 4; // ImageQuality 为 0.0-1.0 的单精度浮点数
        private const byte WIC_SUBSAMPLING_420 = 1; // WICJpegYCrCbSubsampling420
        private const byte WIC_SUBSAMPLING_444 = 3; // WIC 4:4:4（JpegYCrCbSubsampling=3）
        private const uint CLSCTX_INPROC_SERVER = 1;
        private const int STGTY_STREAM = 2;
        private const int STREAM_SEEK_BEGIN = 0;
        private const int STREAM_SEEK_CURRENT = 1;
        private const int STREAM_SEEK_END = 2;
        private const int STGM_READWRITE = 2;

        private static readonly Guid CLSID_WICImagingFactory = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
        private static readonly Guid IID_IWICImagingFactory = new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
        private static readonly Guid GUID_ContainerFormatJpeg = new Guid("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
        private static readonly Guid GUID_ContainerFormatPng = new Guid("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
        private static readonly Guid GUID_WICPixelFormat32bppBGRA = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90f");
        private static readonly Guid GUID_WICPixelFormat24bppBGR = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90c");

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid,
            out IntPtr instance);

        private IWICImagingFactory _wic_factory;
        private readonly MemoryStream _wic_output;
        private readonly WicStreamAdapter _wic_stream;
        private readonly MemoryStream _gdi_output;
        private readonly ImageCodecInfo _jpeg_encoder;
        private readonly EncoderParameters _encoder_params;
        private byte[] _region_scratch = new byte[0]; // 复用非整宽区域的 BGRA 拷贝缓冲，避免每帧分配
        private Bitmap _gdi_bitmap;
        private int _gdi_bitmap_width;
        private int _gdi_bitmap_height;
        private int _gdi_quality;
        private bool _is_wic_available;
        private bool _is_jpeg_444_supported;
        private string _description;
        private string _last_error = string.Empty;
        private bool _disposed;

        /// <summary>WIC 工厂是否创建成功且探测编码通过</summary>
        public bool IsWicAvailable { get { return _is_wic_available; } }

        /// <summary>本机 WIC JPEG 编码器是否真正支持 4:4:4（已通过实际编码并解析 SOF0 采样因子确认）</summary>
        public bool IsJpeg444Supported { get { return _is_jpeg_444_supported; } }

        /// <summary>当前编码能力描述，用于界面或日志显示</summary>
        public string Description { get { return _description; } }

        /// <summary>最近一次编码失败或从 WIC 回退到 GDI+ 的原因；完全正常成功时为空字符串</summary>
        public string LastError { get { return _last_error; } }

        /// <summary>
        /// 创建编码器并探测 WIC 能力。构造时会实际编码一张 16x16 小图解析 SOF0，确认 4:4:4 是否生效。
        /// </summary>
        public ImageEncoder()
        {
            _wic_output = new MemoryStream(WIC_OUTPUT_INITIAL_CAPACITY);
            _wic_stream = new WicStreamAdapter(_wic_output);
            _gdi_output = new MemoryStream(GDI_OUTPUT_INITIAL_CAPACITY);
            _jpeg_encoder = Array.Find(ImageCodecInfo.GetImageEncoders(),
                codec => codec.FormatID == ImageFormat.Jpeg.Guid);
            _encoder_params = new EncoderParameters(1);
            _encoder_params.Param[0] = new EncoderParameter(Encoder.Quality, (long)DEFAULT_QUALITY);
            _gdi_quality = DEFAULT_QUALITY;

            InitializeWic();
            _description = BuildDescription();
        }

        /// <summary>
        /// 将整屏 BGRA32 像素缓冲区中 (x, y, width, height) 区域编码为 JPEG。
        /// requested444=true 时优先使用 WIC 4:4:4；实际采样通过 actual444 返回（解析输出 SOF0 得到）。
        /// WIC 不可用、WIC 不支持 4:4:4 或编码失败时自动回退 GDI+（固定 4:2:0），output 只保留最终有效数据。
        /// </summary>
        /// <param name="bgraPixels">整屏 BGRA32 像素（每像素 B,G,R,A 4 字节），行跨度为 fullWidth*4 字节。</param>
        /// <param name="fullWidth">整屏宽度（像素）；区域各行不要求连续，但必须按此跨度排列。</param>
        /// <param name="x">区域左上角 X（像素），不能小于 0。</param>
        /// <param name="y">区域左上角 Y（像素），不能小于 0。</param>
        /// <param name="width">区域宽度（像素），必须大于 0 且横向不超出 fullWidth。</param>
        /// <param name="height">区域高度（像素），必须大于 0 且所有行都落在 bgraPixels 内。</param>
        /// <param name="quality">JPEG 质量 1-100，超出范围自动限制到 1-100。</param>
        /// <param name="requested444">true=优先 4:4:4（高清模式）；false=4:2:0（流畅模式）。</param>
        /// <param name="output">输出流，必须可写且可定位（通常为 MemoryStream）；每次调用会清空并重写，成功后 Position 位于末尾。</param>
        /// <param name="actual444">返回本次输出 JPEG 的真实采样：true=4:4:4，false=4:2:0。</param>
        /// <returns>true=编码成功；false=WIC 与 GDI+ 均失败，output 已清空，原因见 LastError。</returns>
        /// <exception cref="ArgumentNullException">bgraPixels 或 output 为 null。</exception>
        /// <exception cref="ArgumentOutOfRangeException">fullWidth 或区域尺寸/坐标无效，或区域超出像素缓冲区。</exception>
        /// <exception cref="ArgumentException">output 不可写或不可定位。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放。</exception>
        public bool EncodeJpeg(byte[] bgraPixels, int fullWidth, int x, int y, int width, int height,
            int quality, bool requested444, Stream output, out bool actual444)
        {
            return EncodeJpegCore(bgraPixels, fullWidth, x, y, width, height, quality, requested444,
                output, true, out actual444);
        }

        /// <summary>
        /// 将紧密排列的 BGR24 像素（top-down，stride=width*3）编码为 PNG（无损）。
        /// 成功返回 true 并写入 output；失败返回 false（调用方回退 RawBgr24），output 已清空，原因见 LastError。
        /// </summary>
        /// <param name="bgr24">紧密排列的 BGR24 像素（每像素 B,G,R 3 字节），长度至少 width*height*3。</param>
        /// <param name="width">图像宽度（像素），必须大于 0。</param>
        /// <param name="height">图像高度（像素），必须大于 0。</param>
        /// <param name="output">输出流，必须可写且可定位（通常为 MemoryStream）；每次调用会清空并重写，成功后 Position 位于末尾。</param>
        /// <returns>true=编码成功；false=WIC 不可用或编码失败，output 已清空。</returns>
        /// <exception cref="ArgumentNullException">bgr24 或 output 为 null。</exception>
        /// <exception cref="ArgumentOutOfRangeException">width 或 height 不大于 0。</exception>
        /// <exception cref="ArgumentException">bgr24 长度不足，或 output 不可写/不可定位。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放。</exception>
        public bool EncodePng(byte[] bgr24, int width, int height, Stream output)
        {
            return EncodePngCore(bgr24, width, height, output, true);
        }

        /// <summary>
        /// JPEG 编码核心流程。allow_wic 仅用于测试回退路径（反射调用传 false 强制走 GDI+），公开 API 始终传 true。
        /// </summary>
        internal bool EncodeJpegCore(byte[] bgraPixels, int fullWidth, int x, int y, int width, int height,
            int quality, bool requested444, Stream output, bool allow_wic, out bool actual444)
        {
            actual444 = false;
            ValidateJpegArguments(bgraPixels, fullWidth, x, y, width, height, output);
            ThrowIfDisposed();
            ClearOutput(output);
            _last_error = string.Empty;
            int clamped_quality = Math.Max(MIN_QUALITY, Math.Min(MAX_QUALITY, quality));

            if (allow_wic && _is_wic_available)
            {
                bool wic_444;
                string wic_error;
                bool use_444 = requested444 && _is_jpeg_444_supported;
                if (TryEncodeJpegWithWic(bgraPixels, fullWidth, x, y, width, height, clamped_quality,
                    use_444, out wic_444, out wic_error))
                {
                    if (WriteEncodedToOutputSafe(output, _wic_output))
                    {
                        actual444 = wic_444;
                        return true;
                    }
                    actual444 = false;
                    return false;
                }
                _last_error = "WIC JPEG 编码失败，已回退 GDI+：" + wic_error;
            }

            bool gdi_444;
            string gdi_error;
            if (TryEncodeJpegWithGdiPlus(bgraPixels, fullWidth, x, y, width, height, clamped_quality,
                out gdi_444, out gdi_error))
            {
                if (WriteEncodedToOutputSafe(output, _gdi_output))
                {
                    actual444 = gdi_444;
                    return true;
                }
                actual444 = false;
                return false;
            }
            if (_last_error.Length == 0)
                _last_error = "GDI+ JPEG 编码失败：" + gdi_error;
            else
                _last_error = _last_error + "；GDI+ JPEG 编码失败：" + gdi_error;
            TryClearOutput(output);
            actual444 = false;
            return false;
        }

        /// <summary>
        /// PNG 编码核心流程。allow_wic 仅用于测试失败路径（反射调用传 false），公开 API 始终传 true。
        /// </summary>
        internal bool EncodePngCore(byte[] bgr24, int width, int height, Stream output, bool allow_wic)
        {
            ValidatePngArguments(bgr24, width, height, output);
            ThrowIfDisposed();
            ClearOutput(output);
            _last_error = string.Empty;
            if (!allow_wic)
            {
                _last_error = "已禁用 WIC，无法编码 PNG";
                return false;
            }
            if (!_is_wic_available)
            {
                _last_error = "WIC 不可用，无法编码 PNG";
                return false;
            }

            string error;
            if (!TryEncodePngWithWic(bgr24, width, height, out error))
            {
                _last_error = error;
                TryClearOutput(output);
                return false;
            }
            return WriteEncodedToOutputSafe(output, _wic_output);
        }

        private void InitializeWic()
        {
            IntPtr factory_pointer = IntPtr.Zero;
            try
            {
                Guid clsid = CLSID_WICImagingFactory;
                Guid iid = IID_IWICImagingFactory;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid,
                    out factory_pointer);
                if (hr != 0)
                {
                    _last_error = FormatWicError("创建 WIC 工厂", hr);
                    _is_wic_available = false;
                    _is_jpeg_444_supported = false;
                    return;
                }
                _wic_factory = (IWICImagingFactory)Marshal.GetObjectForIUnknown(factory_pointer);
                _is_wic_available = true;

                // 必须实际编码小图并解析 SOF0：WIC 对不支持的属性可能返回 S_OK 却静默按 4:2:0 输出。
                bool probe_444;
                string probe_error;
                bool probe_ok = TryEncodeJpegWithWic(BuildProbePixels(WIC_PROBE_SIZE), WIC_PROBE_SIZE,
                    0, 0, WIC_PROBE_SIZE, WIC_PROBE_SIZE, WIC_PROBE_QUALITY, true, out probe_444, out probe_error);
                if (!probe_ok)
                {
                    _last_error = "WIC JPEG 探测编码失败：" + probe_error;
                    _is_wic_available = false;
                    _is_jpeg_444_supported = false;
                    Marshal.ReleaseComObject(_wic_factory);
                    _wic_factory = null;
                    return;
                }
                _is_jpeg_444_supported = probe_444;
            }
            catch (Exception ex)
            {
                _last_error = "WIC 初始化异常：" + ex.Message;
                _is_wic_available = false;
                _is_jpeg_444_supported = false;
                if (_wic_factory != null)
                {
                    Marshal.ReleaseComObject(_wic_factory);
                    _wic_factory = null;
                }
            }
            finally
            {
                if (factory_pointer != IntPtr.Zero)
                    Marshal.Release(factory_pointer);
            }
        }

        private string BuildDescription()
        {
            if (!_is_wic_available)
            {
                if (string.IsNullOrEmpty(_last_error))
                    return "GDI+ JPEG 4:2:0 回退（WIC 不可用）";
                return "GDI+ JPEG 4:2:0 回退（WIC 不可用：" + _last_error + "）";
            }
            if (_is_jpeg_444_supported)
                return "WIC JPEG 4:4:4/4:2:0 + PNG（失败时回退 GDI+ 4:2:0）";
            return "WIC JPEG 4:2:0 + PNG（WIC 不支持 4:4:4，失败时回退 GDI+ 4:2:0）";
        }

        private static byte[] BuildProbePixels(int size)
        {
            byte[] pixels = new byte[size * size * 4];
            int max_index = Math.Max(1, size - 1);
            for (int row = 0; row < size; row++)
            {
                for (int col = 0; col < size; col++)
                {
                    int offset = (row * size + col) * 4;
                    pixels[offset] = (byte)(col * 255 / max_index);
                    pixels[offset + 1] = (byte)(row * 255 / max_index);
                    pixels[offset + 2] = (byte)(255 - col * 255 / max_index);
                    pixels[offset + 3] = 255;
                }
            }
            return pixels;
        }

        private bool TryEncodeJpegWithWic(byte[] bgra_pixels, int full_width, int x, int y, int width,
            int height, int quality, bool requested_444, out bool actual_444, out string error)
        {
            actual_444 = false;
            error = string.Empty;
            if (_wic_factory == null)
            {
                error = "WIC 工厂未初始化";
                return false;
            }

            _wic_output.SetLength(0);
            _wic_output.Position = 0;

            GCHandle pixel_pin = new GCHandle();
            bool has_pin = false;
            IWICBitmap bitmap = null;
            IWICBitmapEncoder encoder = null;
            IWICBitmapFrameEncode frame = null;
            IPropertyBag2 options = null;
            try
            {
                IntPtr pixels_pointer;
                uint stride;
                uint buffer_size = (uint)(width * height * 4);
                if (x == 0 && width == full_width)
                {
                    // 整宽区域在原整屏缓冲区中行连续，直接固定源数组并偏移到起始行，省一次整屏拷贝。
                    pixel_pin = GCHandle.Alloc(bgra_pixels, GCHandleType.Pinned);
                    has_pin = true;
                    pixels_pointer = IntPtr.Add(pixel_pin.AddrOfPinnedObject(), y * full_width * 4);
                    stride = (uint)(full_width * 4);
                }
                else
                {
                    // 非整宽区域（脏矩形）逐行截取到复用缓冲，形成紧密排列的 BGRA。
                    EnsureRegionScratch(width * height * 4);
                    int region_stride = width * 4;
                    for (int row = 0; row < height; row++)
                    {
                        int source_offset = ((y + row) * full_width + x) * 4;
                        Buffer.BlockCopy(bgra_pixels, source_offset, _region_scratch,
                            row * region_stride, region_stride);
                    }
                    pixel_pin = GCHandle.Alloc(_region_scratch, GCHandleType.Pinned);
                    has_pin = true;
                    pixels_pointer = pixel_pin.AddrOfPinnedObject();
                    stride = (uint)region_stride;
                }

                Guid pixel_format = GUID_WICPixelFormat32bppBGRA;
                int hr = _wic_factory.CreateBitmapFromMemory((uint)width, (uint)height, ref pixel_format,
                    stride, buffer_size, pixels_pointer, out bitmap);
                if (hr != 0)
                {
                    error = FormatWicError("CreateBitmapFromMemory", hr);
                    return false;
                }

                Guid container_format = GUID_ContainerFormatJpeg;
                hr = _wic_factory.CreateEncoder(ref container_format, IntPtr.Zero, out encoder);
                if (hr != 0)
                {
                    error = FormatWicError("CreateEncoder(JPEG)", hr);
                    return false;
                }

                // 内存 IStream 必须使用 NoCache(2)，用 CacheInMemory(0) 会返回 WINCODEC_ERR_UNSUPPORTEDOPERATION。
                hr = encoder.Initialize(_wic_stream, WIC_ENCODER_NO_CACHE);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapEncoder.Initialize", hr);
                    return false;
                }

                hr = encoder.CreateNewFrame(out frame, out options);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapEncoder.CreateNewFrame", hr);
                    return false;
                }
                if (options == null)
                {
                    error = "WIC JPEG 编码器未返回参数包";
                    return false;
                }

                // ImageQuality 用 VT_R4（0.0-1.0）；JpegYCrCbSubsampling 必须用 VT_UI1（1=4:2:0，3=4:4:4）。
                float wic_quality = quality / 100f;
                hr = WriteEncoderOption(options, "ImageQuality", VT_R4, wic_quality);
                if (hr != 0)
                {
                    error = FormatWicError("设置 ImageQuality", hr);
                    return false;
                }
                byte subsampling = requested_444 ? WIC_SUBSAMPLING_444 : WIC_SUBSAMPLING_420;
                hr = WriteEncoderOption(options, "JpegYCrCbSubsampling", VT_UI1, subsampling);
                if (hr != 0)
                {
                    error = FormatWicError("设置 JpegYCrCbSubsampling", hr);
                    return false;
                }

                hr = frame.Initialize(options);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.Initialize", hr);
                    return false;
                }
                hr = frame.SetSize((uint)width, (uint)height);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.SetSize", hr);
                    return false;
                }
                hr = frame.SetResolution(WIC_DPI, WIC_DPI);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.SetResolution", hr);
                    return false;
                }

                Guid source_format = GUID_WICPixelFormat32bppBGRA;
                hr = frame.SetPixelFormat(ref source_format);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.SetPixelFormat", hr);
                    return false;
                }

                hr = frame.WriteSource(bitmap, IntPtr.Zero);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.WriteSource", hr);
                    return false;
                }
                hr = frame.Commit();
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.Commit", hr);
                    return false;
                }
                hr = encoder.Commit();
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapEncoder.Commit", hr);
                    return false;
                }

                int length = (int)_wic_output.Length;
                if (length <= 0)
                {
                    error = "WIC JPEG 未写出数据";
                    return false;
                }
                // 以实际输出的 SOF0 采样因子为准，避免 WIC 静默降级时误报 4:4:4。
                actual_444 = IsJpeg444(_wic_output.GetBuffer(), length);
                return true;
            }
            catch (Exception ex)
            {
                error = "WIC JPEG 编码异常：" + ex.Message;
                return false;
            }
            finally
            {
                if (options != null)
                    Marshal.ReleaseComObject(options);
                if (frame != null)
                    Marshal.ReleaseComObject(frame);
                if (encoder != null)
                    Marshal.ReleaseComObject(encoder);
                if (bitmap != null)
                    Marshal.ReleaseComObject(bitmap);
                if (has_pin)
                    pixel_pin.Free();
            }
        }

        private bool TryEncodePngWithWic(byte[] bgr24, int width, int height, out string error)
        {
            error = string.Empty;
            if (_wic_factory == null)
            {
                error = "WIC 工厂未初始化";
                return false;
            }

            _wic_output.SetLength(0);
            _wic_output.Position = 0;

            GCHandle pixel_pin = new GCHandle();
            bool has_pin = false;
            IWICBitmap bitmap = null;
            IWICBitmapEncoder encoder = null;
            IWICBitmapFrameEncode frame = null;
            IPropertyBag2 options = null;
            try
            {
                pixel_pin = GCHandle.Alloc(bgr24, GCHandleType.Pinned);
                has_pin = true;
                Guid pixel_format = GUID_WICPixelFormat24bppBGR;
                int stride = width * 3;
                int buffer_size = width * height * 3;
                int hr = _wic_factory.CreateBitmapFromMemory((uint)width, (uint)height, ref pixel_format,
                    (uint)stride, (uint)buffer_size, pixel_pin.AddrOfPinnedObject(), out bitmap);
                if (hr != 0)
                {
                    error = FormatWicError("CreateBitmapFromMemory", hr);
                    return false;
                }

                Guid container_format = GUID_ContainerFormatPng;
                hr = _wic_factory.CreateEncoder(ref container_format, IntPtr.Zero, out encoder);
                if (hr != 0)
                {
                    error = FormatWicError("CreateEncoder(PNG)", hr);
                    return false;
                }

                hr = encoder.Initialize(_wic_stream, WIC_ENCODER_NO_CACHE);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapEncoder.Initialize", hr);
                    return false;
                }

                hr = encoder.CreateNewFrame(out frame, out options);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapEncoder.CreateNewFrame", hr);
                    return false;
                }
                hr = frame.Initialize(options); // PNG 不需要额外参数，options 可为 null
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.Initialize", hr);
                    return false;
                }
                hr = frame.SetSize((uint)width, (uint)height);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.SetSize", hr);
                    return false;
                }
                hr = frame.SetResolution(WIC_DPI, WIC_DPI);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.SetResolution", hr);
                    return false;
                }

                Guid source_format = GUID_WICPixelFormat24bppBGR;
                hr = frame.SetPixelFormat(ref source_format);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.SetPixelFormat", hr);
                    return false;
                }
                hr = frame.WriteSource(bitmap, IntPtr.Zero);
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.WriteSource", hr);
                    return false;
                }
                hr = frame.Commit();
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapFrameEncode.Commit", hr);
                    return false;
                }
                hr = encoder.Commit();
                if (hr != 0)
                {
                    error = FormatWicError("IWICBitmapEncoder.Commit", hr);
                    return false;
                }

                int length = (int)_wic_output.Length;
                if (length <= 0)
                {
                    error = "WIC PNG 未写出数据";
                    return false;
                }
                if (!HasPngSignature(_wic_output.GetBuffer(), length))
                {
                    error = "WIC PNG 输出头无效";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "WIC PNG 编码异常：" + ex.Message;
                return false;
            }
            finally
            {
                if (options != null)
                    Marshal.ReleaseComObject(options);
                if (frame != null)
                    Marshal.ReleaseComObject(frame);
                if (encoder != null)
                    Marshal.ReleaseComObject(encoder);
                if (bitmap != null)
                    Marshal.ReleaseComObject(bitmap);
                if (has_pin)
                    pixel_pin.Free();
            }
        }

        private bool TryEncodeJpegWithGdiPlus(byte[] bgra_pixels, int full_width, int x, int y, int width,
            int height, int quality, out bool actual_444, out string error)
        {
            actual_444 = false;
            error = string.Empty;
            if (_jpeg_encoder == null)
            {
                error = "系统未找到 GDI+ JPEG 编码器";
                return false;
            }
            try
            {
                _gdi_output.SetLength(0);
                _gdi_output.Position = 0;
                Bitmap bitmap = GetGdiBitmap(width, height);
                BitmapData bitmap_data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int region_stride = width * 4;
                    for (int row = 0; row < height; row++)
                    {
                        int source_offset = ((y + row) * full_width + x) * 4;
                        Marshal.Copy(bgra_pixels, source_offset,
                            IntPtr.Add(bitmap_data.Scan0, row * bitmap_data.Stride), region_stride);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(bitmap_data);
                }

                UpdateGdiQuality(quality);
                bitmap.Save(_gdi_output, _jpeg_encoder, _encoder_params);
                int length = (int)_gdi_output.Length;
                if (length <= 0)
                {
                    error = "GDI+ JPEG 未写出数据";
                    return false;
                }
                actual_444 = IsJpeg444(_gdi_output.GetBuffer(), length);
                return true;
            }
            catch (Exception ex)
            {
                error = "GDI+ JPEG 编码异常：" + ex.Message;
                return false;
            }
        }

        private Bitmap GetGdiBitmap(int width, int height)
        {
            if (_gdi_bitmap != null && _gdi_bitmap_width == width && _gdi_bitmap_height == height)
                return _gdi_bitmap;
            if (_gdi_bitmap != null)
            {
                _gdi_bitmap.Dispose();
                _gdi_bitmap = null;
            }
            _gdi_bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            _gdi_bitmap_width = width;
            _gdi_bitmap_height = height;
            return _gdi_bitmap;
        }

        private void UpdateGdiQuality(int quality)
        {
            if (_gdi_quality == quality)
                return;
            EncoderParameter parameter = new EncoderParameter(Encoder.Quality, (long)quality);
            EncoderParameter previous = _encoder_params.Param[0];
            _encoder_params.Param[0] = parameter;
            _gdi_quality = quality;
            if (previous != null)
                previous.Dispose();
        }

        private void EnsureRegionScratch(int required_size)
        {
            if (_region_scratch.Length >= required_size)
                return;
            _region_scratch = new byte[required_size];
        }

        private bool WriteEncodedToOutputSafe(Stream output, MemoryStream encoded)
        {
            try
            {
                output.SetLength(0);
                output.Position = 0;
                output.Write(encoded.GetBuffer(), 0, (int)encoded.Length);
                return true;
            }
            catch (Exception ex)
            {
                _last_error = "写入输出流失败：" + ex.Message;
                TryClearOutput(output);
                return false;
            }
        }

        private void TryClearOutput(Stream output)
        {
            try
            {
                output.SetLength(0);
                output.Position = 0;
            }
            catch (Exception ex)
            {
                // 输出流已不可用，保留原始错误并追加清理失败原因，避免掩盖根因。
                _last_error = _last_error + "；清空输出流失败：" + ex.Message;
            }
        }

        private static void ClearOutput(Stream output)
        {
            output.SetLength(0);
            output.Position = 0;
        }

        private static void ValidateJpegArguments(byte[] bgra_pixels, int full_width, int x, int y,
            int width, int height, Stream output)
        {
            if (bgra_pixels == null)
                throw new ArgumentNullException("bgraPixels");
            if (output == null)
                throw new ArgumentNullException("output");
            if (!output.CanWrite || !output.CanSeek)
                throw new ArgumentException("output 必须可写且可定位（例如 MemoryStream）。", "output");
            if (full_width <= 0)
                throw new ArgumentOutOfRangeException("fullWidth", "整屏宽度必须大于 0。");
            if (full_width > int.MaxValue / 4)
                throw new ArgumentOutOfRangeException("fullWidth", "整屏宽度过大，行跨度超出 32 位范围。");
            if (x < 0)
                throw new ArgumentOutOfRangeException("x", "区域 X 不能小于 0。");
            if (y < 0)
                throw new ArgumentOutOfRangeException("y", "区域 Y 不能小于 0。");
            if (width <= 0)
                throw new ArgumentOutOfRangeException("width", "区域宽度必须大于 0。");
            if (height <= 0)
                throw new ArgumentOutOfRangeException("height", "区域高度必须大于 0。");
            if ((long)x + width > full_width)
                throw new ArgumentOutOfRangeException("width", "区域横向超出整屏宽度。");
            long last_row = (long)y + height - 1;
            long last_byte = (last_row * full_width + x + width) * 4;
            if (last_byte > bgra_pixels.Length)
                throw new ArgumentOutOfRangeException("height", "区域纵向超出像素缓冲区长度。");
        }

        private static void ValidatePngArguments(byte[] bgr24, int width, int height, Stream output)
        {
            if (bgr24 == null)
                throw new ArgumentNullException("bgr24");
            if (output == null)
                throw new ArgumentNullException("output");
            if (!output.CanWrite || !output.CanSeek)
                throw new ArgumentException("output 必须可写且可定位（例如 MemoryStream）。", "output");
            if (width <= 0)
                throw new ArgumentOutOfRangeException("width", "宽度必须大于 0。");
            if (height <= 0)
                throw new ArgumentOutOfRangeException("height", "高度必须大于 0。");
            if ((long)width * height * 3 > bgr24.Length)
                throw new ArgumentException("BGR24 缓冲区长度不足，需至少 width*height*3 字节。", "bgr24");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException("ImageEncoder");
        }

        private static string FormatWicError(string action, int hr)
        {
            return action + " 失败 (HRESULT=0x" + hr.ToString("X8") + ")";
        }

        private static bool HasPngSignature(byte[] data, int length)
        {
            if (length < 8)
                return false;
            return data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;
        }

        /// <summary>
        /// 解析 JPEG 的 SOF0/SOF1/SOF2 段，判断 3 个分量是否都采用 1x1 采样（4:4:4）。
        /// 只做格式判断，不依赖解码器，也不假设 SOF 一定紧跟文件头。
        /// </summary>
        private static bool IsJpeg444(byte[] data, int length)
        {
            if (length < 4 || data[0] != 0xFF || data[1] != 0xD8)
                return false;
            int position = 2;
            while (position + 1 < length)
            {
                if (data[position] != 0xFF)
                {
                    position++;
                    continue;
                }
                while (position < length && data[position] == 0xFF)
                    position++;
                if (position >= length)
                    break;
                byte marker = data[position++];
                // SOI、EOI、TEM、RST0-RST7 没有长度字段。
                if (marker == 0xD8 || marker == 0xD9 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                    continue;
                if (marker == 0xDA)
                    break; // 到 SOS 仍未找到 SOF
                if (position + 1 >= length)
                    break;
                int segment_length = (data[position] << 8) | data[position + 1];
                if (segment_length < 2 || position + segment_length > length)
                    break;
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
                {
                    if (segment_length < 8)
                        return false;
                    int component_count = data[position + 7];
                    if (component_count != 3)
                        return false;
                    int component_offset = position + 8;
                    if (component_offset + component_count * 3 > position + segment_length)
                        return false;
                    for (int i = 0; i < component_count; i++)
                    {
                        byte sampling = data[component_offset + i * 3 + 1];
                        if (sampling != 0x11)
                            return false;
                    }
                    return true;
                }
                position += segment_length;
            }
            return false;
        }

        private static int WriteEncoderOption(IPropertyBag2 options, string name, ushort vt, object value)
        {
            PROPBAG2 property = new PROPBAG2();
            property.dwType = PROPBAG2_TYPE_DATA;
            property.vt = vt;
            property.pstrName = name;
            IntPtr variant = IntPtr.Zero;
            try
            {
                variant = AllocateVariant(vt, value);
                return options.Write(1, ref property, variant);
            }
            finally
            {
                if (variant != IntPtr.Zero)
                    Marshal.FreeHGlobal(variant);
            }
        }

        private static IntPtr AllocateVariant(ushort vt, object value)
        {
            // VARIANT 在 x64 为 24 字节、x86 为 16 字节，数据区固定从偏移 8 开始。
            int variant_size = IntPtr.Size == 8 ? 24 : 16;
            IntPtr variant = Marshal.AllocHGlobal(variant_size);
            for (int i = 0; i < variant_size; i++)
                Marshal.WriteByte(variant, i, 0);
            Marshal.WriteInt16(variant, 0, (short)vt);
            if (vt == VT_R4)
            {
                int bits = BitConverter.ToInt32(BitConverter.GetBytes(Convert.ToSingle(value)), 0);
                Marshal.WriteInt32(variant, 8, bits);
            }
            else if (vt == VT_UI1)
            {
                Marshal.WriteByte(variant, 8, Convert.ToByte(value));
            }
            else
            {
                Marshal.FreeHGlobal(variant);
                throw new NotSupportedException("不支持的 VARIANT 类型：" + vt);
            }
            return variant;
        }

        /// <summary>释放 WIC 工厂、GDI+ 位图/参数和内部缓冲。释放后不能再次编码。</summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_gdi_bitmap != null)
            {
                _gdi_bitmap.Dispose();
                _gdi_bitmap = null;
            }
            _encoder_params.Dispose();
            _wic_output.Dispose();
            _gdi_output.Dispose();
            if (_wic_factory != null)
            {
                Marshal.ReleaseComObject(_wic_factory);
                _wic_factory = null;
            }
        }

        // 以下 COM 接口只声明本类实际用到的 vtable 槽位，顺序必须与 wincodec.h / ocidl.h 完全一致。

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROPBAG2
        {
            public uint dwType;
            public ushort vt;
            public ushort cfType;
            public uint dwHint;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pstrName;
            public Guid clsid;
        }

        [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICImagingFactory
        {
            [PreserveSig]
            int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFilename,
                IntPtr pguidVendor, uint dwDesiredAccess, uint metadataOptions, out IntPtr decoder);

            [PreserveSig]
            int CreateDecoderFromStream(IntPtr stream, IntPtr pguidVendor, uint metadataOptions,
                out IntPtr decoder);

            [PreserveSig]
            int CreateDecoderFromFileHandle(IntPtr fileHandle, IntPtr pguidVendor, uint metadataOptions,
                out IntPtr decoder);

            [PreserveSig]
            int CreateComponentInfo(ref Guid clsidComponent, out IntPtr info);

            [PreserveSig]
            int CreateDecoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IntPtr decoder);

            [PreserveSig]
            int CreateEncoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IWICBitmapEncoder encoder);

            [PreserveSig]
            int CreatePalette(out IntPtr palette);

            [PreserveSig]
            int CreateFormatConverter(out IntPtr converter);

            [PreserveSig]
            int CreateBitmapScaler(out IntPtr scaler);

            [PreserveSig]
            int CreateBitmapClipper(out IntPtr clipper);

            [PreserveSig]
            int CreateBitmapFlipRotator(out IntPtr flipRotator);

            [PreserveSig]
            int CreateStream(out IntPtr stream);

            [PreserveSig]
            int CreateColorContext(out IntPtr colorContext);

            [PreserveSig]
            int CreateColorTransformer(out IntPtr colorTransformer);

            [PreserveSig]
            int CreateBitmap(uint width, uint height, ref Guid pixelFormat, uint option, out IntPtr bitmap);

            [PreserveSig]
            int CreateBitmapFromSource(IntPtr bitmapSource, uint option, out IntPtr bitmap);

            [PreserveSig]
            int CreateBitmapFromSourceRect(IntPtr bitmapSource, uint x, uint y, uint width, uint height,
                out IntPtr bitmap);

            [PreserveSig]
            int CreateBitmapFromMemory(uint width, uint height, ref Guid pixelFormat, uint stride,
                uint bufferSize, IntPtr buffer, out IWICBitmap bitmap);
        }

        [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapSource
        {
            [PreserveSig]
            int GetSize(out uint width, out uint height);

            [PreserveSig]
            int GetPixelFormat(out Guid pixelFormat);

            [PreserveSig]
            int GetResolution(out double dpiX, out double dpiY);

            [PreserveSig]
            int CopyPalette(IntPtr palette);

            [PreserveSig]
            int CopyPixels(IntPtr rectangle, uint stride, uint bufferSize, IntPtr buffer);
        }

        [ComImport, Guid("00000121-a8f2-4877-ba0a-fd2b6645fb94"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmap : IWICBitmapSource
        {
            [PreserveSig]
            int Lock(IntPtr rectangle, uint flags, out IntPtr bitmapLock);

            [PreserveSig]
            int SetPalette(IntPtr palette);

            [PreserveSig]
            int SetResolution(double dpiX, double dpiY);
        }

        [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapEncoder
        {
            [PreserveSig]
            int Initialize([MarshalAs(UnmanagedType.Interface)] IStream stream, uint cacheOption);

            [PreserveSig]
            int GetContainerFormat(out Guid containerFormat);

            [PreserveSig]
            int GetEncoderInfo(out IntPtr encoderInfo);

            [PreserveSig]
            int SetColorContexts(uint count, IntPtr colorContexts);

            [PreserveSig]
            int SetPalette(IntPtr palette);

            [PreserveSig]
            int SetThumbnail(IntPtr thumbnail);

            [PreserveSig]
            int SetPreview(IntPtr preview);

            [PreserveSig]
            int CreateNewFrame(out IWICBitmapFrameEncode frame, out IPropertyBag2 encoderOptions);

            [PreserveSig]
            int Commit();

            [PreserveSig]
            int GetMetadataQueryWriter(out IntPtr metadataQueryWriter);
        }

        [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapFrameEncode
        {
            [PreserveSig]
            int Initialize(IPropertyBag2 encoderOptions);

            [PreserveSig]
            int SetSize(uint width, uint height);

            [PreserveSig]
            int SetResolution(double dpiX, double dpiY);

            [PreserveSig]
            int SetPixelFormat(ref Guid pixelFormat);

            [PreserveSig]
            int SetColorContexts(uint count, IntPtr colorContexts);

            [PreserveSig]
            int SetPalette(IntPtr palette);

            [PreserveSig]
            int SetThumbnail(IntPtr thumbnail);

            [PreserveSig]
            int WritePixels(uint lineCount, uint stride, uint bufferSize, IntPtr pixels);

            [PreserveSig]
            int WriteSource(IWICBitmapSource bitmapSource, IntPtr rectangle);

            [PreserveSig]
            int Commit();

            [PreserveSig]
            int GetMetadataQueryWriter(out IntPtr metadataQueryWriter);
        }

        [ComImport, Guid("22F55882-280B-11d0-A8A9-00A0C90C2004"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyBag2
        {
            [PreserveSig]
            int Read(uint count, IntPtr properties, IntPtr errorLog, IntPtr values, IntPtr errors);

            [PreserveSig]
            int Write(uint count, ref PROPBAG2 properties, IntPtr values);

            [PreserveSig]
            int CountProperties(out uint count);

            [PreserveSig]
            int GetPropertyInfo(uint index, uint count, IntPtr properties, out uint fetched);

            [PreserveSig]
            int LoadObject([MarshalAs(UnmanagedType.LPWStr)] string name, uint hint, IntPtr obj,
                IntPtr errorLog);
        }

        /// <summary>
        /// 把 WIC 编码器的 IStream 写入转发到托管 MemoryStream，避免固定大小内存缓冲溢出时 WIC 静默返回 0 字节。
        /// WIC 实测只调用 Write；其余 IStream 方法按 COM 约定补齐，保证接口完整。
        /// </summary>
        [ComVisible(true)]
        private sealed class WicStreamAdapter : IStream
        {
            private readonly Stream _stream;

            public WicStreamAdapter(Stream stream)
            {
                _stream = stream;
            }

            public void Read(byte[] pv, int cb, IntPtr pcbRead)
            {
                int bytes_read = cb > 0 ? _stream.Read(pv, 0, cb) : 0;
                if (pcbRead != IntPtr.Zero)
                    Marshal.WriteInt32(pcbRead, bytes_read);
            }

            public void Write(byte[] pv, int cb, IntPtr pcbWritten)
            {
                if (cb > 0)
                    _stream.Write(pv, 0, cb);
                if (pcbWritten != IntPtr.Zero)
                    Marshal.WriteInt32(pcbWritten, cb);
            }

            public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
            {
                SeekOrigin origin;
                if (dwOrigin == STREAM_SEEK_BEGIN)
                    origin = SeekOrigin.Begin;
                else if (dwOrigin == STREAM_SEEK_CURRENT)
                    origin = SeekOrigin.Current;
                else if (dwOrigin == STREAM_SEEK_END)
                    origin = SeekOrigin.End;
                else
                    throw new ArgumentOutOfRangeException("dwOrigin");
                long position = _stream.Seek(dlibMove, origin);
                if (plibNewPosition != IntPtr.Zero)
                    Marshal.WriteInt64(plibNewPosition, position);
            }

            public void SetSize(long libNewSize)
            {
                _stream.SetLength(libNewSize);
            }

            public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
            {
                throw new NotSupportedException("WicStreamAdapter 不支持 CopyTo");
            }

            public void Commit(int grfCommitFlags)
            {
                _stream.Flush();
            }

            public void Revert()
            {
                throw new NotSupportedException("WicStreamAdapter 不支持 Revert");
            }

            public void LockRegion(long libOffset, long cb, int dwLockType)
            {
                // WIC 不使用区域锁，按 IStream 约定直接返回成功。
            }

            public void UnlockRegion(long libOffset, long cb, int dwLockType)
            {
                // WIC 不使用区域锁，按 IStream 约定直接返回成功。
            }

            public void Stat(out STATSTG pstatstg, int grfStatFlag)
            {
                pstatstg = new STATSTG();
                pstatstg.type = STGTY_STREAM;
                pstatstg.cbSize = _stream.Length;
                pstatstg.grfMode = STGM_READWRITE;
                pstatstg.grfLocksSupported = 0;
                pstatstg.clsid = Guid.Empty;
                pstatstg.grfStateBits = 0;
                pstatstg.pwcsName = null;
            }

            public void Clone(out IStream ppstm)
            {
                throw new NotSupportedException("WicStreamAdapter 不支持 Clone");
            }
        }
    }
}
