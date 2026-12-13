using System.Buffers;

namespace VRCVideoCacher.Utils;

/// <summary>
/// Copies a remote response to disk with a hard byte ceiling.
///
/// HttpUtil enables <c>AutomaticDecompression</c>, so the decoded size of a response is unbounded no matter
/// what Content-Length said; and the cache size limit only runs once a file is finished. A hostile or broken
/// server could therefore fill the disk (or wedge the single download worker) before anything notices.
///
/// Kept free of Program/ConfigManager so yt-dlp-stub can compile it (see yt-dlp-stub.csproj).
/// </summary>
public static class SafeCopy
{
    private const int BufferSize = 81920;

    /// <summary>
    /// Copies <paramref name="source"/> into <paramref name="destination"/>, stopping as soon as more than
    /// <paramref name="maxBytes"/> have been read. Returns false when the ceiling was hit (the partial
    /// content is already written); a non-positive <paramref name="maxBytes"/> means no limit.
    /// </summary>
    public static async Task<bool> TryCopyAsync(Stream source, Stream destination, long maxBytes,
        CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ct)) > 0)
            {
                total += read;
                if (maxBytes > 0 && total > maxBytes)
                    return false;

                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Converts a gigabyte setting to bytes; a non-positive value means "no limit".</summary>
    public static long ToBytes(float gigabytes) =>
        gigabytes <= 0f ? 0 : (long)(gigabytes * 1024f * 1024f * 1024f);
}
