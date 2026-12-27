using System;
using System.Runtime.InteropServices;
using SharpDX.DXGI;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>按 DXGI 输出名称查询 Windows 中对应显示器的 SDR 白色亮度。</summary>
    internal sealed class DisplayWhiteLevel : IDisposable
    {
        private const uint ONLY_ACTIVE_PATHS = 2;
        private const uint GET_SOURCE_NAME = 1;
        private const uint GET_SDR_WHITE_LEVEL = 11;

        // Windows SDK 的 DISPLAYCONFIG_PATH_INFO，仅读取 sourceInfo 和 targetInfo 的 LUID 与 ID。
        [StructLayout(LayoutKind.Explicit, Size = 72)]
        private struct DisplayPath
        {
            [FieldOffset(0)] public long SourceAdapter;
            [FieldOffset(8)] public uint SourceId;
            [FieldOffset(20)] public long TargetAdapter;
            [FieldOffset(28)] public uint TargetId;
        }

        // QueryDisplayConfig 要求同时提供 DISPLAYCONFIG_MODE_INFO 数组，此处不读取模式内容。
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct DisplayMode { }

        // Win32 LUID 由两个 32 位字段组成，按 4 字节对齐。
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
        private struct SourceName
        {
            public uint Type;
            public uint Size;
            public long Adapter;
            public uint Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct WhiteLevel
        {
            public uint Type;
            public uint Size;
            public long Adapter;
            public uint Id;
            public uint Level;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
            ref uint modeCount, [Out] DisplayMode[] modes, IntPtr topology);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref SourceName source);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref WhiteLevel target);

        private Factory1 _factory;
        private Output6 _output;
        private long _nextCheck;
        private double? _lastHdrScale;
        private bool _reportedFailure;
        internal bool TopologyChanged { get; private set; }
        internal bool? IsHdr { get; private set; }
        internal double Scale { get; private set; } = 1.0;
        internal string Mode => !IsHdr.HasValue ? "未知" : IsHdr.Value ? "HDR" : "SDR/WCG";

        // 显示器描述是快照。系统切换高级颜色时旧工厂可能失效，必须重新按设备名匹配。
        internal bool Refresh(string deviceName)
        {
            TopologyChanged = false;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now < _nextCheck)
                return false;
            _nextCheck = now + System.Diagnostics.Stopwatch.Frequency;

            bool? hdr = null;
            try
            {
                TopologyChanged = _factory != null && !_factory.IsCurrent;
                if (_factory == null || TopologyChanged)
                    FindOutput(deviceName);
                if (_output != null)
                {
                    var space = _output.Description1.ColorSpace;
                    hdr = space == ColorSpaceType.RgbFullG2084NoneP2020 ||
                        space == ColorSpaceType.RgbStudioG2084NoneP2020;
                }
            }
            catch (SharpDX.SharpDXException ex)
            {
                Dispose();
                System.Diagnostics.Debug.WriteLine("读取显示器颜色空间失败：" + ex.Message);
            }

            // 老系统没有 Output6 时保留原先按白点转换的兼容路径。
            bool needsWhite = (hdr ?? IsHdr) != false;
            double? scale = needsWhite ? QueryWhiteScale(deviceName) : null;
            bool changed = Update(hdr, scale);
            bool failed = !hdr.HasValue || (needsWhite && !scale.HasValue);
            if (failed && !_reportedFailure)
                Utils.FrameDiagnostics.RecordEvent($"显示状态读取不完整，{deviceName} {Mode}，使用白点 {Scale * 80:F1} 尼特");
            _reportedFailure = failed;
            return changed;
        }

        internal bool Update(bool? hdr, double? scale)
        {
            bool? mode = hdr ?? IsHdr;
            // WCG 桌面也可能是 FP16，此时 1.0 已经是 SDR 白色。
            if (mode != false && scale > 0)
                _lastHdrScale = scale;
            double next = mode == false ? 1.0 : (_lastHdrScale ?? 1.0);
            bool changed = IsHdr != mode || Scale != next;
            IsHdr = mode;
            Scale = next;
            return changed;
        }

        private void FindOutput(string deviceName)
        {
            Dispose();
            _factory = new Factory1();
            for (int i = 0; i < _factory.GetAdapterCount1(); i++)
            {
                using (var adapter = _factory.GetAdapter1(i))
                {
                    for (int j = 0; j < adapter.GetOutputCount(); j++)
                    {
                        using (var output = adapter.GetOutput(j))
                        {
                            if (!string.Equals(output.Description.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                                continue;
                            _output = output.QueryInterfaceOrNull<Output6>();
                            return;
                        }
                    }
                }
            }
            // 热插拔期间未找到此显示器，下一轮重新匹配。
            Dispose();
        }

        public void Dispose()
        {
            _output?.Dispose();
            _output = null;
            _factory?.Dispose();
            _factory = null;
        }

        private static double? QueryWhiteScale(string deviceName)
        {
            int result = GetDisplayConfigBufferSizes(ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
            if (result != 0)
                return null;

            var paths = new DisplayPath[pathCount];
            var modes = new DisplayMode[modeCount];
            result = QueryDisplayConfig(ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result != 0)
                return null;

            for (int i = 0; i < pathCount; i++)
            {
                var source = new SourceName
                {
                    Type = GET_SOURCE_NAME,
                    Size = (uint)Marshal.SizeOf<SourceName>(),
                    Adapter = paths[i].SourceAdapter,
                    Id = paths[i].SourceId
                };
                result = DisplayConfigGetDeviceInfo(ref source);
                if (result != 0 || !string.Equals(deviceName, source.DeviceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var target = new WhiteLevel
                {
                    Type = GET_SDR_WHITE_LEVEL,
                    Size = (uint)Marshal.SizeOf<WhiteLevel>(),
                    Adapter = paths[i].TargetAdapter,
                    Id = paths[i].TargetId
                };
                result = DisplayConfigGetDeviceInfo(ref target);
                // 系统返回值 1000 对应 scRGB 1.0，即 80 尼特。
                if (result == 0 && target.Level > 0)
                    return target.Level / 1000.0;

                break;
            }

            return null;
        }
    }
}
