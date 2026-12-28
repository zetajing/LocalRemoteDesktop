using System;
using System.Collections.Generic;

namespace LocalRemoteDesktop.Models
{
    /// <summary>TileBatch 头部解析结果。</summary>
    internal sealed class TileBatchHeader
    {
        public byte Version { get; set; }
        public byte Flags { get; set; }
        public int TileSize { get; set; }
        public uint FrameSequence { get; set; }
        public int TileCount { get; set; }

        public bool IsFullFrameStart => (Flags & TileBatchProtocol.FlagFullFrameStart) != 0;
        public bool IsFullFramePart => (Flags & TileBatchProtocol.FlagFullFramePart) != 0;
        public bool IsRepair => (Flags & TileBatchProtocol.FlagRepair) != 0;
    }

    /// <summary>单个分块记录，DataOffset 相对 TileBatch payload 起点。</summary>
    internal struct TileRecordInfo
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public TileEncoding Encoding;
        public byte Flags;
        public uint Version;
        public int DataOffset;
        public int DataLength;
    }

    /// <summary>
    /// 分块批次二进制格式：
    /// 头部 16 字节：[1B 版本=1][1B 标志][2B 分块尺寸][4B 帧序号][2B 分块数][6B 保留]
    /// 每条记录 18 字节头 + 数据：[2B X][2B Y][2B W][2B H][1B 编码][1B 标志][4B 版本][4B 数据长度][数据]
    /// 所有整数均为小端。
    /// </summary>
    internal static class TileBatchProtocol
    {
        internal const byte Version = 1;
        internal const int HeaderSize = 16;
        internal const int RecordHeaderSize = 18;
        internal const int MaxTilesPerBatch = 16;
        internal const int MaxBatchPayloadBytes = 256 * 1024;
        internal const int MaxTilesPerFrame = 2048;

        internal const byte FlagFullFrameStart = 1 << 0;
        internal const byte FlagFullFramePart = 1 << 1;
        internal const byte FlagRepair = 1 << 2;
        internal const byte FlagLastBatch = 1 << 3;

        internal static void WriteHeader(byte[] buffer, int offset, byte flags, int tileSize,
            uint frameSequence, int tileCount)
        {
            buffer[offset] = Version;
            buffer[offset + 1] = flags;
            WriteUInt16(buffer, offset + 2, tileSize);
            WriteUInt32(buffer, offset + 4, frameSequence);
            WriteUInt16(buffer, offset + 8, tileCount);
            WriteUInt32(buffer, offset + 10, 0u);
            WriteUInt16(buffer, offset + 14, 0);
        }

        internal static void WriteRecordHeader(byte[] buffer, int offset, TileRecordInfo record)
        {
            WriteUInt16(buffer, offset, record.X);
            WriteUInt16(buffer, offset + 2, record.Y);
            WriteUInt16(buffer, offset + 4, record.Width);
            WriteUInt16(buffer, offset + 6, record.Height);
            buffer[offset + 8] = (byte)record.Encoding;
            buffer[offset + 9] = record.Flags;
            WriteUInt32(buffer, offset + 10, record.Version);
            WriteUInt32(buffer, offset + 14, (uint)record.DataLength);
        }

        internal static bool TryParseHeader(byte[] payload, int payloadOffset, int payloadLength,
            out TileBatchHeader header, out int recordOffset, out string error)
        {
            header = null;
            recordOffset = 0;
            error = null;
            if (payload == null || payloadOffset < 0 || payloadLength < HeaderSize ||
                payloadOffset > payload.Length - payloadLength)
            {
                error = "分块批次头不完整";
                return false;
            }

            byte version = payload[payloadOffset];
            if (version != Version)
            {
                error = "分块批次版本不支持";
                return false;
            }

            int tile_size = ReadUInt16(payload, payloadOffset + 2);
            int tile_count = ReadUInt16(payload, payloadOffset + 8);
            if (tile_size < 16 || tile_size > 512 || tile_count <= 0 || tile_count > MaxTilesPerFrame)
            {
                error = "分块批次参数无效";
                return false;
            }

            header = new TileBatchHeader
            {
                Version = version,
                Flags = payload[payloadOffset + 1],
                TileSize = tile_size,
                FrameSequence = ReadUInt32(payload, payloadOffset + 4),
                TileCount = tile_count,
            };
            recordOffset = payloadOffset + HeaderSize;
            return true;
        }

        internal static bool TryParseRecords(byte[] payload, int payloadOffset, int payloadLength,
            TileBatchHeader header, List<TileRecordInfo> records, out string error)
        {
            error = null;
            if (header == null)
            {
                error = "缺少分块批次头";
                return false;
            }

            int end = payloadOffset + payloadLength;
            int cursor = payloadOffset + HeaderSize;
            for (int i = 0; i < header.TileCount; i++)
            {
                if (cursor > end - RecordHeaderSize)
                {
                    error = "分块记录头不完整";
                    return false;
                }

                uint raw_data_length = ReadUInt32(payload, cursor + 14);
                if (raw_data_length > MaxBatchPayloadBytes)
                {
                    error = "分块数据长度超出单批限制";
                    return false;
                }
                var record = new TileRecordInfo
                {
                    X = ReadUInt16(payload, cursor),
                    Y = ReadUInt16(payload, cursor + 2),
                    Width = ReadUInt16(payload, cursor + 4),
                    Height = ReadUInt16(payload, cursor + 6),
                    Encoding = (TileEncoding)payload[cursor + 8],
                    Flags = payload[cursor + 9],
                    Version = ReadUInt32(payload, cursor + 10),
                    DataLength = (int)raw_data_length,
                };
                cursor += RecordHeaderSize;

                if (record.Width <= 0 || record.Height <= 0 ||
                    record.Encoding > TileEncoding.Jpeg ||
                    record.DataLength < 0 || record.DataLength > end - cursor)
                {
                    error = "分块记录尺寸或数据长度无效";
                    return false;
                }

                record.DataOffset = cursor;
                records.Add(record);
                cursor += record.DataLength;
            }

            if (cursor != end)
            {
                error = "分块批次包含多余数据";
                return false;
            }

            return true;
        }

        internal static int ReadUInt16(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8);
        }

        internal static uint ReadUInt32(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset] | (buffer[offset + 1] << 8) |
                (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24));
        }

        internal static void WriteUInt16(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        internal static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }
    }
}
