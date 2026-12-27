using System;
using System.Runtime.InteropServices;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Device = SharpDX.Direct3D11.Device;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>在采集线程的独立 D3D11 设备上把线性 scRGB 转为 JPEG 所需的 BGRA8。</summary>
    internal sealed class HdrGpuConverter : IDisposable
    {
        // 视口限制更新范围，SV_Position 保留绝对像素坐标，避免局部更新引起缩放或插值。
        private const string Shader = @"
Texture2D<float4> desktop : register(t0);
cbuffer White : register(b0) { float inverseWhite; float3 padding; };

float4 Vertex(uint id : SV_VertexID) : SV_Position
{
    float2 corner = float2((id << 1) & 2, id & 2);
    return float4(corner.x * 2 - 1, 1 - corner.y * 2, 0, 1);
}

float ToSrgb(float value)
{
    float level = saturate(value * inverseWhite);
    return level <= 0.0031308 ? 12.92 * level : 1.055 * pow(level, 1.0 / 2.4) - 0.055;
}

float4 Pixel(float4 position : SV_Position) : SV_Target
{
    float3 rgb = desktop.Load(int3(position.xy, 0)).rgb;
    return float4(ToSrgb(rgb.r), ToSrgb(rgb.g), ToSrgb(rgb.b), 1);
}";

        // 只编译一次。缺少系统编译器或编译失败时 Lazy 保留异常，后续会话不再编译。
        private static readonly Lazy<byte[]> VertexCode = new Lazy<byte[]>(() => Compile("Vertex", "vs_4_0"));
        private static readonly Lazy<byte[]> PixelCode = new Lazy<byte[]>(() => Compile("Pixel", "ps_4_0"));
        private readonly DeviceContext _context;
        private VertexShader _vertex;
        private PixelShader _pixel;
        private Buffer _white;
        private Texture2D _input;
        private ShaderResourceView _source;
        private Texture2D _output;
        private RenderTargetView _target;
        private double _scale;

        // 只加载 Windows 系统目录中的编译器，未安装时由调用方切换到 CPU。
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern int D3DCompile(string source, UIntPtr size, IntPtr name, IntPtr defines,
            IntPtr include, string entry, string profile, uint flags, uint flags2, out IntPtr code, out IntPtr error);

        private static byte[] Compile(string entry, string profile)
        {
            int result = D3DCompile(Shader, (UIntPtr)Shader.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                entry, profile, 0, 0, out IntPtr code, out IntPtr error);
            using (var errors = error == IntPtr.Zero ? null : new Blob(error))
            using (var compiled = code == IntPtr.Zero ? null : new Blob(code))
            {
                if (result < 0 || compiled == null)
                {
                    string message = errors == null ? result.ToString("X8") : Marshal.PtrToStringAnsi(errors.BufferPointer);
                    throw new InvalidOperationException("HDR 着色器编译失败：" + message);
                }
                var bytes = new byte[(int)compiled.BufferSize];
                Marshal.Copy(compiled.BufferPointer, bytes, 0, bytes.Length);
                return bytes;
            }
        }

        internal HdrGpuConverter(Device device, DeviceContext context, int width, int height)
        {
            _context = context;
            try
            {
                _vertex = new VertexShader(device, VertexCode.Value);
                _pixel = new PixelShader(device, PixelCode.Value);
                _white = new Buffer(device, 16, ResourceUsage.Default, BindFlags.ConstantBuffer, CpuAccessFlags.None,
                    ResourceOptionFlags.None, 0);

                // 桌面复制纹理不保证可绑定为着色器输入。保留独立纹理也允许静止时重算白点。
                var desc = new Texture2DDescription
                {
                    Width = width,
                    Height = height,
                    ArraySize = 1,
                    MipLevels = 1,
                    SampleDescription = new SampleDescription(1, 0),
                    Format = Format.R16G16B16A16_Float,
                    BindFlags = BindFlags.ShaderResource
                };
                _input = new Texture2D(device, desc);
                _source = new ShaderResourceView(device, _input);
                desc.Format = Format.B8G8R8A8_UNorm;
                desc.BindFlags = BindFlags.RenderTarget;
                _output = new Texture2D(device, desc);
                _target = new RenderTargetView(device, _output);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // source 为 null 仅用于静止桌面白点变化，复用上次完整的 FP16 内容。
        internal Texture2D Convert(Texture2D source, RawRectangle area, double scale)
        {
            if (source != null)
            {
                var box = new ResourceRegion(area.Left, area.Top, 0, area.Right, area.Bottom, 1);
                _context.CopySubresourceRegion(source, 0, box, _input, 0, area.Left, area.Top, 0);
            }
            if (_scale != scale)
            {
                var values = new RawVector4((float)(1.0 / scale), 0, 0, 0);
                _context.UpdateSubresource(ref values, _white);
                _scale = scale;
            }

            _context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _context.Rasterizer.SetViewport(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
            _context.VertexShader.Set(_vertex);
            _context.PixelShader.Set(_pixel);
            _context.PixelShader.SetConstantBuffer(0, _white);
            try
            {
                _context.PixelShader.SetShaderResource(0, _source);
                _context.OutputMerger.SetRenderTargets(_target);
                _context.Draw(3, 0);
            }
            finally
            {
                _context.PixelShader.SetShaderResource(0, null);
                _context.OutputMerger.ResetTargets();
            }
            return _output;
        }

        public void Dispose()
        {
            _context.ClearState();
            _target?.Dispose();
            _output?.Dispose();
            _source?.Dispose();
            _input?.Dispose();
            _white?.Dispose();
            _pixel?.Dispose();
            _vertex?.Dispose();
        }
    }
}
