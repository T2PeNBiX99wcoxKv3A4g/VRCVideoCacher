using Serilog;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.Services;

public static class ThumbnailManager
{
    private static readonly ILogger Log = Program.Logger.ForContext(typeof(ThumbnailManager));
    public static readonly string CacheDir = Path.Join(Program.DataPath, "MetadataCache");
    public static readonly string ThumbnailCacheDir = Path.Join(CacheDir, "thumbnails");

    // Real thumbnails are 20-200 KB; anything past this is not one.
    private const long MaxThumbnailBytes = 8L * 1024 * 1024;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    static ThumbnailManager()
    {
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(ThumbnailCacheDir);
    }

    public static string GetThumbnailPath(string videoId) => Path.Join(ThumbnailCacheDir, $"{videoId}.jpg");

    public static string? GetThumbnail(string videoId)
    {
        if (string.IsNullOrEmpty(videoId))
            return null;

        var localPath = GetThumbnailPath(videoId);
        return File.Exists(localPath) ? localPath : null;
    }

    public static async Task<string?> TrySaveThumbnail(string videoId, string url, CancellationToken ct = default)
    {
        var thumbnailPath = GetThumbnailPath(videoId);
        if (File.Exists(thumbnailPath))
            return null;

        // A half-written JPEG would otherwise be treated as a valid cache entry forever.
        var tempPath = $"{thumbnailPath}.part";

        try
        {
            using var response = await HttpUtil.HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            bool complete;
            await using (var data = await response.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                complete = await SafeCopy.TryCopyAsync(data, fileStream, MaxThumbnailBytes, ct);

            // The URL comes from a remote API, so neither its length nor its content is trustworthy: refuse
            // anything oversized or that is not actually an image before it becomes a cache entry.
            if (!complete || !LooksLikeImage(tempPath))
            {
                Log.Debug("Discarding thumbnail for {VideoId}: unusable response", videoId);
                return null;
            }

            File.Move(tempPath, thumbnailPath, true);
            return thumbnailPath;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to download thumbnail for {VideoId}", videoId);
            return null;
        }
        finally
        {
            if (File.Exists(tempPath))
                Try.Run(() => File.Delete(tempPath));
        }
    }

    /// <summary>True when the file starts with a JPEG, PNG or WebP signature.</summary>
    private static bool LooksLikeImage(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(path);
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);

        if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return true;
        if (read >= PngSignature.Length && header[..PngSignature.Length].SequenceEqual(PngSignature))
            return true;
        return read >= 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8);
    }
}