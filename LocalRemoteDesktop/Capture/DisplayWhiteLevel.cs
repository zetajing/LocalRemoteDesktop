using System;
using System.Runtime.InteropServices;

namespace LocalRemoteDesktop.Capture
{
    /// <summary>按 DXGI 输出名称查询 Windows 中对应显示器的 SDR 白色亮度。</summary>
    internal static class DisplayWhiteLevel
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

        internal static double GetWhiteScale(string deviceName)
        {
            int result = GetDisplayConfigBufferSizes(ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
            if (result != 0)
                return UseReferenceWhite(result);

            var paths = new DisplayPath[pathCount];
            var modes = new DisplayMode[modeCount];
            result = QueryDisplayConfig(ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result != 0)
                return UseReferenceWhite(result);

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

            return UseReferenceWhite(result);
        }

        private static double UseReferenceWhite(int result)
        {
            Utils.FrameDiagnostics.RecordCaptureMode($"未取得 SDR 白色亮度，使用 scRGB 参考白，Win32={result}");
            return 1.0;
        }
    }
}
