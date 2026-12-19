using System.Buffers.Binary;
using System.Text;

namespace DeviceSync.Protocol;

public sealed class ProtocolFrameWriter
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public ProtocolFrameWriter(Stream stream)
    {
        _stream = stream;
    }

    public async Task WriteAsync(ProtocolMessage message, CancellationToken cancellationToken = default)
    {
        var payload = Encoding.UTF8.GetBytes(ProtocolSerializer.Serialize(message));
        if (payload.Length <= 0 || payload.Length > ProtocolConstants.MaxJsonMessageSize)
        {
            throw new ProtocolException("Frame payload exceeds the maximum JSON message size.");
        }

        var chunk = message.BinaryChunk;
        if (chunk is not null && (message.Type != ProtocolMessageTypes.FileChunk ||
            chunk.Length is < 1 or > 65536 || payload.Length > 16384))
            throw new ProtocolException("Invalid binary chunk.");
        var header = new byte[payload.Length + (chunk is null ? 4 : 8)];
        payload.CopyTo(header, 4);
        if (chunk is not null)
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4 + payload.Length), chunk.Length);
        BinaryPrimitives.WriteInt32BigEndian(header, chunk is null ? payload.Length : 0x44000000 | payload.Length);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            if (chunk is not null)
            {
                await _stream.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            }
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
