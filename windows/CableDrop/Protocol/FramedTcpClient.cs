using System.Buffers.Binary;
using System.Net.Sockets;

namespace CableDrop.Protocol;

public sealed class FramedTcpClient : IDisposable
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _readHeaderBuffer = new byte[WireProtocol.HeaderSize];
    private readonly byte[] _chunkPrefixBuffer = new byte[WireProtocol.HeaderSize + 12];
    private int _disposed;

    public FramedTcpClient(Socket socket)
    {
        _socket = socket;
        _socket.NoDelay = true;
        _socket.SendBufferSize = WireProtocol.SocketBufferSize;
        _socket.ReceiveBufferSize = WireProtocol.SocketBufferSize;
        _stream = new NetworkStream(_socket, ownsSocket: true);
    }

    public async Task SendFrameAsync(WireFrame frame, CancellationToken ct)
    {
        byte[] header = new byte[WireProtocol.HeaderSize];
        WireFrame.WriteHeader(header, frame.Type, (uint)frame.Payload.Length);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, ct).ConfigureAwait(false);
            if (frame.Payload.Length > 0)
            {
                await _stream.WriteAsync(frame.Payload, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Streams a FILE_CHUNK directly from a reusable disk read buffer without extra payload allocations.
    /// </summary>
    public async Task SendFileChunkAsync(uint fileIndex, ulong offset, ReadOnlyMemory<byte> chunkData, CancellationToken ct)
    {
        uint payloadLength = checked((uint)(12 + chunkData.Length));

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WireFrame.WriteHeader(_chunkPrefixBuffer.AsSpan(0, WireProtocol.HeaderSize), FrameType.FileChunk, payloadLength);
            BinaryPrimitives.WriteUInt32BigEndian(_chunkPrefixBuffer.AsSpan(WireProtocol.HeaderSize, 4), fileIndex);
            BinaryPrimitives.WriteUInt64BigEndian(_chunkPrefixBuffer.AsSpan(WireProtocol.HeaderSize + 4, 8), offset);

            await _stream.WriteAsync(_chunkPrefixBuffer, ct).ConfigureAwait(false);
            if (!chunkData.IsEmpty)
            {
                await _stream.WriteAsync(chunkData, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WireFrame> ReadFrameAsync(CancellationToken ct)
    {
        await _stream.ReadExactlyAsync(_readHeaderBuffer, ct).ConfigureAwait(false);
        var (frameType, payloadLength) = WireFrame.DecodeHeader(_readHeaderBuffer);

        if (payloadLength == 0)
        {
            return new WireFrame(frameType, Array.Empty<byte>());
        }

        byte[] payload = new byte[payloadLength];
        await _stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new WireFrame(frameType, payload);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
    }
}