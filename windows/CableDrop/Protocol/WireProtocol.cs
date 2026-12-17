using System.IO;
using System.Buffers.Binary;
using System.Text;

namespace CableDrop.Protocol;

public static class WireProtocol
{
    public const uint Magic = 0x43445250; // ASCII "CDRP"
    public const ushort Version = 1;
    public const ushort UsbPort = 23456;
    public const int HeaderSize = 9;
    public const int DefaultChunkSize = 2 * 1024 * 1024; // 2 MB
    public const int MaxChunkSize = 4 * 1024 * 1024;     // 4 MB
    public const int SocketBufferSize = 4 * 1024 * 1024; // 4 MB
    public const uint MaxPayloadLength = MaxChunkSize + 64;

    public static readonly byte[] ZeroSha256 = new byte[32];
}

public enum FrameType : byte
{
    Hello = 0x01,
    BatchStart = 0x02,
    BatchAck = 0x03,
    FileOffer = 0x04,
    FileAccept = 0x05,
    FileStart = 0x06,
    FileChunk = 0x07,
    FileEnd = 0x08,
    FileAck = 0x09,
    BatchEnd = 0x0A,
    Cancel = 0x0B,
    Ping = 0x0C,
    Pong = 0x0D
}

public enum PlatformType : byte
{
    iOS = 0x01,
    Windows = 0x02
}

public enum BatchAckStatus : byte
{
    Accepted = 0x00,
    Busy = 0x01
}

public enum FileDecision : byte
{
    Accept = 0x00,
    Skip = 0x01,
    Reject = 0x02
}

public enum FileAckStatus : byte
{
    Ok = 0x00,
    HashMismatch = 0x01,
    IoError = 0x02
}

public enum BatchEndStatus : byte
{
    Completed = 0x00,
    Cancelled = 0x01
}

public sealed class WireProtocolException : Exception
{
    public WireProtocolException(string message) : base(message) { }
}

public sealed class RemoteCancelledException : Exception
{
    public string Reason { get; }

    public RemoteCancelledException(string reason)
        : base(string.IsNullOrWhiteSpace(reason) ? "Transfer cancelled by peer." : $"Peer cancelled: {reason}")
    {
        Reason = reason;
    }
}

public readonly struct WireFrame
{
    public FrameType Type { get; }
    public byte[] Payload { get; }

    public WireFrame(FrameType type, byte[] payload)
    {
        Type = type;
        Payload = payload;
    }

    public static void WriteHeader(Span<byte> header, FrameType type, uint payloadLength)
    {
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], WireProtocol.Magic);
        header[4] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(5, 4), payloadLength);
    }

    public static (FrameType Type, uint PayloadLength) DecodeHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < WireProtocol.HeaderSize)
        {
            throw new WireProtocolException("Truncated frame header.");
        }

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        if (magic != WireProtocol.Magic)
        {
            throw new WireProtocolException($"Invalid frame magic: 0x{magic:X8}");
        }

        byte rawType = header[4];
        if (!Enum.IsDefined(typeof(FrameType), rawType))
        {
            throw new WireProtocolException($"Unknown frame type: 0x{rawType:X2}");
        }

        uint payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(5, 4));
        if (payloadLength > WireProtocol.MaxPayloadLength)
        {
            throw new WireProtocolException($"Payload length exceeds limit: {payloadLength}");
        }

        return ((FrameType)rawType, payloadLength);
    }
}

public sealed class BinaryPayloadWriter
{
    private readonly MemoryStream _stream;

    public BinaryPayloadWriter(int capacity = 64)
    {
        _stream = new MemoryStream(capacity);
    }

    public void WriteUInt8(byte value) => _stream.WriteByte(value);

    public void WriteUInt16(ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        _stream.Write(buf);
    }

    public void WriteUInt32(uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        _stream.Write(buf);
    }

    public void WriteUInt64(ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buf, value);
        _stream.Write(buf);
    }

    public void WriteInt64(long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        _stream.Write(buf);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

    public void WriteStringUInt16(string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        int len = Math.Min(utf8.Length, ushort.MaxValue);
        WriteUInt16((ushort)len);
        _stream.Write(utf8, 0, len);
    }

    public byte[] ToArray() => _stream.ToArray();
}

public ref struct BinaryPayloadReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _offset;

    public BinaryPayloadReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _offset = 0;
    }

    public byte ReadUInt8()
    {
        EnsureAvailable(1);
        return _data[_offset++];
    }

    public ushort ReadUInt16()
    {
        EnsureAvailable(2);
        ushort val = BinaryPrimitives.ReadUInt16BigEndian(_data.Slice(_offset, 2));
        _offset += 2;
        return val;
    }

    public uint ReadUInt32()
    {
        EnsureAvailable(4);
        uint val = BinaryPrimitives.ReadUInt32BigEndian(_data.Slice(_offset, 4));
        _offset += 4;
        return val;
    }

    public ulong ReadUInt64()
    {
        EnsureAvailable(8);
        ulong val = BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(_offset, 8));
        _offset += 8;
        return val;
    }

    public long ReadInt64()
    {
        EnsureAvailable(8);
        long val = BinaryPrimitives.ReadInt64BigEndian(_data.Slice(_offset, 8));
        _offset += 8;
        return val;
    }

    public byte[] ReadBytes(int count)
    {
        EnsureAvailable(count);
        byte[] result = _data.Slice(_offset, count).ToArray();
        _offset += count;
        return result;
    }

    public ReadOnlySpan<byte> ReadRemainingSpan()
    {
        var span = _data[_offset..];
        _offset = _data.Length;
        return span;
    }

    public string ReadStringUInt16()
    {
        ushort length = ReadUInt16();
        EnsureAvailable(length);
        string result = Encoding.UTF8.GetString(_data.Slice(_offset, length));
        _offset += length;
        return result;
    }

    private void EnsureAvailable(int count)
    {
        if (count < 0 || _offset + count > _data.Length)
        {
            throw new WireProtocolException("Truncated binary payload.");
        }
    }
}

public sealed record HelloPayload(ushort Version, PlatformType Platform, string DeviceName)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(5 + Encoding.UTF8.GetByteCount(DeviceName));
        writer.WriteUInt16(Version);
        writer.WriteUInt8((byte)Platform);
        writer.WriteStringUInt16(DeviceName);
        return new WireFrame(FrameType.Hello, writer.ToArray());
    }

    public static HelloPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        ushort version = reader.ReadUInt16();
        byte rawPlatform = reader.ReadUInt8();
        PlatformType platform = Enum.IsDefined(typeof(PlatformType), rawPlatform)
            ? (PlatformType)rawPlatform
            : PlatformType.iOS;
        string name = reader.ReadStringUInt16();
        return new HelloPayload(version, platform, name);
    }
}

public sealed record BatchStartPayload(byte[] BatchId, uint FileCount, ulong TotalBytes)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(28);
        writer.WriteBytes(BatchId.AsSpan(0, 16));
        writer.WriteUInt32(FileCount);
        writer.WriteUInt64(TotalBytes);
        return new WireFrame(FrameType.BatchStart, writer.ToArray());
    }

    public static BatchStartPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        return new BatchStartPayload(
            reader.ReadBytes(16),
            reader.ReadUInt32(),
            reader.ReadUInt64()
        );
    }
}

public sealed record BatchAckPayload(byte[] BatchId, BatchAckStatus Status)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(17);
        writer.WriteBytes(BatchId.AsSpan(0, 16));
        writer.WriteUInt8((byte)Status);
        return new WireFrame(FrameType.BatchAck, writer.ToArray());
    }

    public static BatchAckPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        byte[] id = reader.ReadBytes(16);
        byte rawStatus = reader.ReadUInt8();
        if (!Enum.IsDefined(typeof(BatchAckStatus), rawStatus))
        {
            throw new WireProtocolException($"Invalid BATCH_ACK status: {rawStatus}");
        }
        return new BatchAckPayload(id, (BatchAckStatus)rawStatus);
    }
}

public sealed record FileOfferPayload(
    uint FileIndex,
    ulong FileSize,
    long ModifiedUnixMs,
    bool IsDirectory,
    string RelativePath)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(23 + Encoding.UTF8.GetByteCount(RelativePath));
        writer.WriteUInt32(FileIndex);
        writer.WriteUInt64(FileSize);
        writer.WriteInt64(ModifiedUnixMs);
        writer.WriteUInt8(IsDirectory ? (byte)1 : (byte)0);
        writer.WriteStringUInt16(RelativePath);
        return new WireFrame(FrameType.FileOffer, writer.ToArray());
    }

    public static FileOfferPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        return new FileOfferPayload(
            reader.ReadUInt32(),
            reader.ReadUInt64(),
            reader.ReadInt64(),
            reader.ReadUInt8() != 0,
            reader.ReadStringUInt16()
        );
    }
}

public sealed record FileAcceptPayload(
    uint FileIndex,
    FileDecision Decision,
    ulong ResumeOffset,
    byte[] PartialSha256)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(45);
        writer.WriteUInt32(FileIndex);
        writer.WriteUInt8((byte)Decision);
        writer.WriteUInt64(ResumeOffset);
        writer.WriteBytes(PartialSha256.Length == 32 ? PartialSha256 : WireProtocol.ZeroSha256);
        return new WireFrame(FrameType.FileAccept, writer.ToArray());
    }

    public static FileAcceptPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        uint index = reader.ReadUInt32();
        byte rawDecision = reader.ReadUInt8();
        if (!Enum.IsDefined(typeof(FileDecision), rawDecision))
        {
            throw new WireProtocolException($"Invalid FILE_ACCEPT decision: {rawDecision}");
        }
        ulong resumeOffset = reader.ReadUInt64();
        byte[] hash = reader.ReadBytes(32);
        return new FileAcceptPayload(index, (FileDecision)rawDecision, resumeOffset, hash);
    }
}

public sealed record FileStartPayload(uint FileIndex, ulong StartOffset)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(12);
        writer.WriteUInt32(FileIndex);
        writer.WriteUInt64(StartOffset);
        return new WireFrame(FrameType.FileStart, writer.ToArray());
    }

    public static FileStartPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        return new FileStartPayload(reader.ReadUInt32(), reader.ReadUInt64());
    }
}

public sealed record FileEndPayload(uint FileIndex, byte[] Sha256)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(36);
        writer.WriteUInt32(FileIndex);
        writer.WriteBytes(Sha256.AsSpan(0, 32));
        return new WireFrame(FrameType.FileEnd, writer.ToArray());
    }

    public static FileEndPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        return new FileEndPayload(reader.ReadUInt32(), reader.ReadBytes(32));
    }
}

public sealed record FileAckPayload(uint FileIndex, FileAckStatus Status)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(5);
        writer.WriteUInt32(FileIndex);
        writer.WriteUInt8((byte)Status);
        return new WireFrame(FrameType.FileAck, writer.ToArray());
    }

    public static FileAckPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        uint index = reader.ReadUInt32();
        byte rawStatus = reader.ReadUInt8();
        if (!Enum.IsDefined(typeof(FileAckStatus), rawStatus))
        {
            throw new WireProtocolException($"Invalid FILE_ACK status: {rawStatus}");
        }
        return new FileAckPayload(index, (FileAckStatus)rawStatus);
    }
}

public sealed record BatchEndPayload(byte[] BatchId, BatchEndStatus Status)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(17);
        writer.WriteBytes(BatchId.AsSpan(0, 16));
        writer.WriteUInt8((byte)Status);
        return new WireFrame(FrameType.BatchEnd, writer.ToArray());
    }

    public static BatchEndPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        byte[] id = reader.ReadBytes(16);
        byte rawStatus = reader.ReadUInt8();
        if (!Enum.IsDefined(typeof(BatchEndStatus), rawStatus))
        {
            throw new WireProtocolException($"Invalid BATCH_END status: {rawStatus}");
        }
        return new BatchEndPayload(id, (BatchEndStatus)rawStatus);
    }
}

public sealed record CancelPayload(string Reason)
{
    public WireFrame ToFrame()
    {
        var writer = new BinaryPayloadWriter(2 + Encoding.UTF8.GetByteCount(Reason));
        writer.WriteStringUInt16(Reason);
        return new WireFrame(FrameType.Cancel, writer.ToArray());
    }

    public static CancelPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        return new CancelPayload(reader.ReadStringUInt16());
    }
}

public sealed record PingPongPayload(long TimestampMs)
{
    public WireFrame ToFrame(FrameType type)
    {
        var writer = new BinaryPayloadWriter(8);
        writer.WriteInt64(TimestampMs);
        return new WireFrame(type, writer.ToArray());
    }

    public static PingPongPayload Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new BinaryPayloadReader(payload);
        return new PingPongPayload(reader.ReadInt64());
    }
}
