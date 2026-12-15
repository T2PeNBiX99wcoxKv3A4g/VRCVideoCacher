using System.Collections.Concurrent;
using JetBrains.Annotations;
using VRCVideoCacher.Database;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher;

public enum CacheChangeType
{
    Added,
    Removed,
    Cleared
}
[Singleton]
public partial class CacheManager
{
    private readonly ConcurrentDictionary<string, VideoCache> _cachedAssets = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private bool _building;
    [PublicAPI] public readonly string CachePath;

    private CacheManager()
    {
        if (string.IsNullOrEmpty(ConfigManager.Instance.Config.CachedAssetPath))
            CachePath = Program.DefaultCachePath;
        else if (Path.IsPathRooted(ConfigManager.Instance.Config.CachedAssetPath))
            CachePath = ConfigManager.Instance.Config.CachedAssetPath;
        else
            CachePath = Path.Join(Program.CurrentProcessPath, ConfigManager.Instance.Config.CachedAssetPath);

        Log.Debug("Using cache path {CachePath}", CachePath);
        BuildCache();
        _ = TryFlushCache();
    }

    // Events for UI
    public static event Action<string, CacheChangeType>? OnCacheChanged;

    private void BuildCache()
    {
        _cachedAssets.Clear();
        Directory.CreateDirectory(CachePath);
        _building = true;
        try
        {
            foreach (var path in Directory.EnumerateFiles(CachePath))
                AddToCache(Path.GetFileName(path));
        }
        finally
        {
            _building = false;
        }
    }

    [PublicAPI]
    public async Task TryFlushCache()
    {
        if (ConfigManager.Instance.Config.CacheMaxSizeInGb <= 0f)
            return;

        // Every AddToCache and config save can request a flush. Serialise them so a burst cannot
        // run several database reads and eviction passes at the same time.
        await _flushGate.WaitAsync();
        try
        {
            var maxCacheSize = (long)(ConfigManager.Instance.Config.CacheMaxSizeInGb * 1024f * 1024f * 1024f);
            var cacheSize = GetCacheSize();
            if (cacheSize < maxCacheSize)
                return;

            var recentPlayHistory = await DatabaseManager.GetPlayHistoryAsync();
            var recentIds = recentPlayHistory.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var oldestFiles = _cachedAssets.OrderBy(x => x.Value.LastModified).ToList();
            foreach (var oldestFile in oldestFiles)
            {
                if (cacheSize < maxCacheSize) break;
                var filePath = Path.Join(CachePath, oldestFile.Value.FileName);
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    cacheSize -= oldestFile.Value.Size;

                    // delete thumbnail if not in recent history
                    var videoId = Path.GetFileNameWithoutExtension(oldestFile.Value.FileName);
                    if (!recentIds.Contains(videoId))
                    {
                        var thumbnailPath = ThumbnailManager.GetThumbnailPath(videoId);
                        if (File.Exists(thumbnailPath))
                            File.Delete(thumbnailPath);
                    }
                }

                _cachedAssets.TryRemove(oldestFile.Key, out _);
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    [PublicAPI]
    public void AddToCache(string fileName)
    {
        var filePath = Path.Join(CachePath, fileName);
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            return;

        var length = fileInfo.Length;
        var lastModified = fileInfo.LastWriteTimeUtc;
        var videoCache = new VideoCache
        {
            FileName = fileName,
            Size = length,
            LastModified = lastModified
        };

        var existingCache = _cachedAssets.GetOrAdd(videoCache.FileName, videoCache);
        existingCache.Size = length;
        existingCache.LastModified = lastModified;

        OnCacheChanged?.Invoke(fileName, CacheChangeType.Added);
        if (!_building)
            _ = TryFlushCache();
    }

    private long GetCacheSize()
    {
        long size = 0;
        foreach (var cache in _cachedAssets)
            size += cache.Value.Size;
        return size;
    }

    // Public accessors for UI
    [PublicAPI]
    public IReadOnlyDictionary<string, VideoCache> GetCachedAssets()
        => _cachedAssets.ToDictionary(k => k.Key, v => v.Value);

    [PublicAPI]
    public VideoCache? GetCachedAsset(string fileName)
        => _cachedAssets.TryGetValue(fileName, out var asset) ? asset : null;

    [PublicAPI]
    public long GetTotalCacheSize() => GetCacheSize();

    [PublicAPI]
    public int GetCachedVideoCount() => _cachedAssets.Count;

    [PublicAPI]
    public void DeleteCacheItem(string fileName)
    {
        var filePath = Path.Join(CachePath, fileName);
        if (!File.Exists(filePath))
            return;

        File.Delete(filePath);
        _cachedAssets.TryRemove(fileName, out _);
        OnCacheChanged?.Invoke(fileName, CacheChangeType.Removed);
        Log.Information("Deleted cached video: {FileName}", fileName);
    }

    [PublicAPI]
    public async Task ClearCache()
    {
        var recentPlayHistory = await DatabaseManager.GetPlayHistoryAsync();
        var recentIds = recentPlayHistory.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var files = _cachedAssets.Keys.ToList();
        foreach (var fileName in files)
        {
            var filePath = Path.Join(CachePath, fileName);
            if (!File.Exists(filePath))
                continue;

            Try.Run(() =>
            {
                File.Delete(filePath);

                // delete thumbnail if not in recent history
                var videoId = Path.GetFileNameWithoutExtension(fileName);
                if (recentIds.Contains(videoId)) return;
                var thumbnailPath = ThumbnailManager.GetThumbnailPath(videoId);
                if (File.Exists(thumbnailPath))
                    File.Delete(thumbnailPath);
            }).OnFailure(ex => Log.Error(ex, "Failed to delete {FileName}: {Error}", fileName, ex.ToString()));
        }

        _cachedAssets.Clear();
        OnCacheChanged?.Invoke(string.Empty, CacheChangeType.Cleared);
        Log.Information("Cache cleared");
    }
}