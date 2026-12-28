using System;

namespace LocalRemoteDesktop.Models
{
    /// <summary>画质模式。数值写入协议，不能随意调整顺序。</summary>
    public enum ImageQualityMode : byte
    {
        /// <summary>流畅模式：JPEG 4:2:0，质量默认 80，静止后补高清图。</summary>
        Smooth = 0,

        /// <summary>高清模式（默认）：文字/细线优先无损，动态区域 JPEG 4:4:4，静止后无损修复。</summary>
        HighDefinition = 1,

        /// <summary>原画模式：全部区域无损编码，不使用有损压缩。</summary>
        Lossless = 2,
    }

    /// <summary>TileBatch 中每个分块使用的编码方式。数值写入协议。</summary>
    public enum TileEncoding : byte
    {
        /// <summary>纯色填充，数据为 3 字节 BGR。</summary>
        SolidColor = 0,

        /// <summary>无损 BGR24，数据按行紧密排列，从上到下。</summary>
        RawBgr24 = 1,

        /// <summary>无损 PNG，数据为完整 PNG 文件。</summary>
        Png = 2,

        /// <summary>有损 JPEG，色度采样由当前会话画质决定（4:4:4 或 4:2:0）。</summary>
        Jpeg = 3,
    }

    /// <summary>被控端实际生效的画质信息，用于控制端显示和诊断。</summary>
    public sealed class QualityStateInfo
    {
        public const byte Chroma420 = 0;
        public const byte Chroma444 = 1;
        public const byte ChromaLossless = 2;

        public const byte EncoderGdiFallback = 0;
        public const byte EncoderWic = 1;
        public const byte EncoderLossless = 2;

        public const byte FeatureSolid = 1 << 0;
        public const byte FeatureRaw = 1 << 1;
        public const byte FeaturePng = 1 << 2;
        public const byte FeatureStaticRepair = 1 << 3;
        public const byte FeatureTileProtocol = 1 << 4;
        public const byte FeaturesAll = FeatureSolid | FeatureRaw | FeaturePng | FeatureStaticRepair | FeatureTileProtocol;

        /// <summary>运行期编码器回退等提示性更新：控制端只需刷新画质显示，不要求重发完整底图。</summary>
        public const byte UpdateNoFullRefresh = 1 << 0;

        public ImageQualityMode Mode { get; set; }
        public int JpegQuality { get; set; }
        public byte Chroma { get; set; }
        public byte EncoderType { get; set; }
        public byte Flags { get; set; } = FeaturesAll;
        public byte UpdateFlags { get; set; }
        public int TileSize { get; set; } = 128;
        public int StaticRefreshMilliseconds { get; set; } = 300;
        public int TargetFps { get; set; } = 60;
        public string Description { get; set; } = string.Empty;
    }

    /// <summary>采集线程使用的画质快照，所有字段都在捕获开始时读取。</summary>
    internal sealed class CaptureQualityConfig
    {
        public bool UseTileProtocol { get; set; }
        public ImageQualityMode Mode { get; set; } = ImageQualityMode.Smooth;
        public int JpegQuality { get; set; } = 85;
        public int HighJpegQuality { get; set; } = 95;
        public int StaticRefreshMilliseconds { get; set; } = 300;
        public int TileSize { get; set; } = 128;
        public int TargetFps { get; set; } = 60;
        public int Generation { get; set; }

        public CaptureQualityConfig Clone()
        {
            return (CaptureQualityConfig)MemberwiseClone();
        }
    }
}
