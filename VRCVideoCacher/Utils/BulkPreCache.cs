using JetBrains.Annotations;
using Newtonsoft.Json;

namespace VRCVideoCacher.Utils;

[Singleton]
public partial class BulkPreCache
{
    // FileName and Url are required
    // LastModified and Size are optional
    // e.g. JSON response
    // [{"fileName":"--QOnlGckhs.mp4","url":"https:\/\/example.com\/--QOnlGckhs.mp4","lastModified":1631653260,"size":124029113},...]
    // ReSharper disable once ClassNeverInstantiated.Local
    private class DownloadInfo(string fileName, string url, double lastModified, long size)
    {
        public string FileName { get; set; } = fileName;
        public string Url { get; set; } = url;
        public double LastModified { get; set; } = lastModified;
        public long Size { get; set; } = size;

        public DateTime LastModifiedDate => DateTime.UnixEpoch.AddSeconds(
            // A hostile or broken list must not be able to throw out of DateTime.
            double.IsFinite(LastModified) ? Math.Clamp(LastModified, 0, 4102444800) : 0);

        public string FilePath => Path.Join(CacheManager.Instance.CachePath, FileName);
    }

    [PublicAPI]
    public async Task DownloadFileList()
    {
        try
        {
            foreach (var url in ConfigManager.Instance.Config.PreCacheUrls)
            {
                using var response = await HttpUtil.DownloadClient.GetAsync(url);
                if (!response.IsSuccessStatusCode)
                {
                    Log.Information("Failed to download {Url}: {ResponseStatusCode}", url, response.StatusCode);
                    return;
                }

                var content = await response.Content.ReadAsStringAsync();
                var files = JsonConvert.DeserializeObject<List<DownloadInfo>>(content);
                if (files == null || files.Count == 0)
                {
                    Log.Information("No files to download for {Url}", url);
                    return;
                }

                await DownloadVideos(files);
                Log.Information("All {Count} files for {Url} are up to date.", files.Count, url);
            }
        }
        catch (Exception ex)
        {
            // This runs on the startup path and the list is remote: a bad body must not stop the app.
            Log.Error(ex, "Failed to process the pre-cache file list");
        }
    }

    private async Task DownloadVideos(List<DownloadInfo> files)
    {
        var fileCount = files.Count;
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            if (string.IsNullOrEmpty(file.FileName) || !IsSafeFileName(file.FileName))
            {
                // SECURITY: the list is remote JSON — never let a name escape the cache folder.
                if (!string.IsNullOrEmpty(file.FileName))
                    Log.Warning("Skipping pre-cache entry with an unsafe file name: {FileName}", file.FileName);
                continue;
            }

            try
            {
                if (File.Exists(file.FilePath))
                {
                    var fileInfo = new FileInfo(file.FilePath);
                    var lastWriteTime = File.GetLastWriteTimeUtc(file.FilePath);
                    if (file.LastModified > 0 && file.LastModifiedDate != lastWriteTime ||
                        file.Size > 0 && file.Size != fileInfo.Length)
                    {
                        var percentage = Math.Round((double)index / fileCount * 100, 2);
                        Log.Information("Progress: {Percentage}%", percentage);
                        Log.Information("Updating {FileName}", file.FileName);
                        await DownloadFile(file);
                    }
                }
                else
                {
                    var percentage = Math.Round((double)index / fileCount * 100, 2);
                    Log.Information("Progress: {Percentage}%", percentage);
                    Log.Information("Downloading {FileName}", file.FileName);
                    await DownloadFile(file);
                }
            }
            catch (HttpRequestException ex)
            {
                Log.Error(ex, "Error downloading {FileName}: {ExMessage}", file.FileName, ex.ToString());
            }
        }
    }

    private async Task DownloadFile(DownloadInfo fileInfo)
    {
        using var response = await HttpUtil.DownloadClient.GetAsync(fileInfo.Url);
        if (!response.IsSuccessStatusCode)
        {
            Log.Information("Failed to download {Url}: {ResponseStatusCode}", fileInfo.Url, response.StatusCode);
            return;
        }

        var maxBytes = SafeCopy.ToBytes(ConfigManager.Instance.Config.MaxDownloadSizeInGb);
        if (maxBytes > 0 && response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            Log.Warning("Refusing to download {FileName}: {Size} bytes is over the {Limit} GB download limit",
                fileInfo.FileName, contentLength, ConfigManager.Instance.Config.MaxDownloadSizeInGb);
            return;
        }

        bool withinLimit;
        await using (var fileStream = new FileStream(fileInfo.FilePath, FileMode.Create, FileAccess.Write))
        await using (var body = await response.Content.ReadAsStreamAsync())
            withinLimit = await SafeCopy.TryCopyAsync(body, fileStream, maxBytes);

        if (!withinLimit)
        {
            Log.Warning("Aborted download of {FileName}: over the {Limit} GB download limit", fileInfo.FileName,
                ConfigManager.Instance.Config.MaxDownloadSizeInGb);
            Try.Run(() => File.Delete(fileInfo.FilePath));
            return;
        }

        if (fileInfo.LastModified > 0)
        {
            await Task.Delay(10);
            File.SetLastWriteTimeUtc(fileInfo.FilePath, fileInfo.LastModifiedDate);
            File.SetCreationTimeUtc(fileInfo.FilePath, fileInfo.LastModifiedDate);
            File.SetLastAccessTimeUtc(fileInfo.FilePath, fileInfo.LastModifiedDate);
        }
    }

    /// <summary>
    /// True when <paramref name="fileName"/> is a bare file name that resolves inside the cache folder.
    /// </summary>
    private static bool IsSafeFileName(string fileName)
    {
        if (Path.GetFileName(fileName) != fileName)
            return false;

        var root = Path.GetFullPath(CacheManager.Instance.CachePath);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(Path.Join(root, fileName)));
        return !Path.IsPathRooted(relative)
               && relative != "."
               && relative != ".."
               && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }
}