using System.Buffers;
using System.Runtime.CompilerServices;

namespace VRCVideoCacher.Services.Sabr;

internal enum UmpPartId
{
    MediaHeader = 20,
    Media = 21,
    MediaEnd = 22,

    /// <summary>Live only. Carries the broadcast head and the seekable (DVR) window.</summary>
    LiveMetadata = 31,
    FormatInitializationMetadata = 42,
    SabrRedirect = 43,
    SabrError = 44,
    SabrSeek = 45,
    ReloadPlayerResponse = 46,
    NextRequestPolicy = 35,
    SabrContextUpdate = 57,
    StreamProtectionStatus = 58,
    SabrContextSendingPolicy = 59
}

internal readonly record struct UmpPart(int PartId, byte[] Payload);

/// <summary>
/// Reads a UMP (Ultra Media Protocol) stream: a flat sequence of (varint part_type, varint size,
/// payload) with no framing beyond that. The varint is NOT protobuf's — the byte count is encoded in
/// the high bits of the first byte, and the payload is little-endian.
/// </summary>
internal static class UmpReader
{
    private const int BufferSize = 64 * 1024;

    public static async IAsyncEnumerable<UmpPart> ReadPartsAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var owned = stream;
        await using var reader = new BufferedReader(owned, BufferSize);
        while (true)
        {
            var partId = await ReadVarintAsync(reader, ct);
            if (partId < 0)
                yield break; // clean end of response

            var size = await ReadVarintAsync(reader, ct);
            if (size < 0)
                throw new EndOfStreamException("UMP stream ended while reading a part size");

            var payload = new byte[size];
            await reader.ReadExactlyAsync(payload, ct);
            yield return new((int)partId, payload);
        }
    }

    /// <summary>Returns -1 at end of stream, which is the only legal place for the stream to end.</summary>
    private static async ValueTask<long> ReadVarintAsync(BufferedReader reader, CancellationToken ct)
    {
        var first = await reader.ReadByteAsync(ct);
        if (first < 0)
            return -1;

        var size = VarintSize((byte)first);
        long result = 0;
        var shift = 0;

        if (size != 5)
        {
            // The unused low bits of the first byte carry the low bits of the value.
            shift = 8 - size;
            result = first & (1 << shift) - 1;
        }

        for (var i = 1; i < size; i++)
        {
            var next = await reader.ReadByteAsync(ct);
            if (next < 0)
                return -1;
            result |= (long)next << shift;
            shift += 8;
        }

        return result;
    }

    private static int VarintSize(byte first) =>
        first < 128 ? 1 : first < 192 ? 2 : first < 224 ? 3 : first < 240 ? 4 : 5;

    /// <summary>
    /// MEDIA and MEDIA_END payloads are prefixed with a plain protobuf varint header_id that
    /// correlates them with the MEDIA_HEADER that described the segment.
    /// </summary>
    public static (uint HeaderId, ReadOnlyMemory<byte> Data) SplitMediaPayload(byte[] payload)
    {
        ulong headerId = 0;
        var shift = 0;
        var index = 0;
        while (true)
        {
            if (index >= payload.Length)
                throw new InvalidDataException("Truncated protobuf varint");
            var b = payload[index++];
            headerId |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                break;
            shift += 7;
            if (shift > 63)
                throw new InvalidDataException("Protobuf varint too long");
        }

        return ((uint)headerId, payload.AsMemory(index));
    }

    private sealed class BufferedReader(Stream stream, int capacity) : IAsyncDisposable
    {
        private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(capacity);
        private int _position;
        private int _length;

        public async ValueTask<int> ReadByteAsync(CancellationToken ct)
        {
            if (_position >= _length)
            {
                _length = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
                _position = 0;
                if (_length == 0)
                    return -1;
            }

            return _buffer[_position++];
        }

        public async ValueTask ReadExactlyAsync(Memory<byte> destination, CancellationToken ct)
        {
            var offset = 0;
            while (offset < destination.Length)
            {
                var available = _length - _position;
                if (available > 0)
                {
                    var take = Math.Min(available, destination.Length - offset);
                    _buffer.AsMemory(_position, take).CopyTo(destination[offset..]);
                    _position += take;
                    offset += take;
                    continue;
                }

                if (destination.Length - offset >= _buffer.Length)
                {
                    var read = await stream.ReadAsync(destination[offset..], ct);
                    if (read == 0)
                        throw new EndOfStreamException("UMP stream ended inside a part payload");
                    offset += read;
                    continue;
                }

                _length = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
                _position = 0;
                if (_length == 0)
                    throw new EndOfStreamException("UMP stream ended inside a part payload");
            }
        }

        public ValueTask DisposeAsync()
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            return ValueTask.CompletedTask;
        }
    }
}
