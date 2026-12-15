using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using VRCVideoCacher.Database.Models;
using VRCVideoCacher.Models;
using VRCVideoCacher.Utils;
using VRCVideoCacher.ViewModels;

namespace VRCVideoCacher.Database;

public static class DatabaseManager
{
    public static event Action? OnPlayHistoryAdded;
    public static event Action? OnPlayHistoryChanged;
    public static event Action? OnVideoInfoCacheUpdated;

    private static readonly PooledDbContextFactory<Database> ContextFactory;
    private static readonly SemaphoreSlim DbWriteLock = new(1, 1);

    static DatabaseManager()
    {
        Directory.CreateDirectory(Database.CacheDir);

        var builder = new DbContextOptionsBuilder<Database>()
            .UseSqlite($"Data Source={Database.DbPath}");
#if DEBUG
        builder.EnableSensitiveDataLogging();
#endif
        var options = builder.Options;

        ContextFactory = new(options);

        using var db = ContextFactory.CreateDbContext();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }

    public static async Task AddPlayHistoryAsync(VideoInfo videoInfo, CancellationToken cancellationToken = default)
    {
        var history = new History
        {
            Timestamp = DateTime.UtcNow,
            Url = videoInfo.VideoUrl,
            Id = videoInfo.VideoId,
            Type = videoInfo.UrlType
        };

        await WriteAsync(async db =>
        {
            db.PlayHistory.Add(history);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        OnPlayHistoryAdded?.Invoke();
    }

    /// <summary>
    /// Removes a video from history entirely — every play record for it. Identified by video Id when it
    /// has one; otherwise (an entry with no parseable Id) by exact Url, so unrelated Id-less entries are
    /// left alone rather than all deleted together.
    /// </summary>
    public static async Task DeletePlayHistoryForVideoAsync(string? id, string url,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(async db =>
        {
            if (!string.IsNullOrEmpty(id))
                await db.PlayHistory.Where(h => h.Id == id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            else
                await db.PlayHistory.Where(h => h.Url == url).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        OnPlayHistoryChanged?.Invoke();
    }

    /// <summary>Deletes every play record.</summary>
    public static async Task ClearPlayHistoryAsync(CancellationToken cancellationToken = default)
    {
        await WriteAsync(db => db.PlayHistory.ExecuteDeleteAsync(cancellationToken), cancellationToken);

        OnPlayHistoryChanged?.Invoke();
    }

    public static async Task AddVideoInfoCacheAsync(VideoInfoCache videoInfoCache,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(videoInfoCache.Id)) return;

        await WriteAsync(async db =>
        {
            var existingCache = await db.VideoInfoCache.FindAsync([videoInfoCache.Id], cancellationToken)
                .ConfigureAwait(false);
            if (existingCache != null)
            {
                var changed = false;
                if (string.IsNullOrEmpty(existingCache.Title) &&
                    !string.IsNullOrEmpty(videoInfoCache.Title))
                {
                    existingCache.Title = videoInfoCache.Title;
                    changed = true;
                }

                if (string.IsNullOrEmpty(existingCache.Author) &&
                    !string.IsNullOrEmpty(videoInfoCache.Author))
                {
                    existingCache.Author = videoInfoCache.Author;
                    changed = true;
                }

                if (existingCache.Duration == null &&
                    videoInfoCache.Duration != null)
                {
                    existingCache.Duration = videoInfoCache.Duration;
                    changed = true;
                }

                if (!changed)
                    return;
            }
            else
                db.VideoInfoCache.Add(videoInfoCache);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        OnVideoInfoCacheUpdated?.Invoke();
    }

    /// <summary>Runs one write against a fresh context while holding the single-writer lock.</summary>
    private static async Task WriteAsync(Func<Database, Task> write, CancellationToken cancellationToken)
    {
        await DbWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await ContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await write(db).ConfigureAwait(false);
        }
        finally
        {
            DbWriteLock.Release();
        }
    }

    public static async Task<List<History>> GetPlayHistoryAsync(int limit = 50,
        CancellationToken cancellationToken = default)
    {
        await using var db = await ContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.PlayHistory
            .AsNoTracking()
            .OrderByDescending(h => h.Timestamp)
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<List<HistoryItemViewModel>> GetVideoHistoryAsCacheAsync(int limit = 50,
        bool distinctOnly = false, CancellationToken cancellationToken = default)
    {
        await using var db = await ContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        List<History> histories;

        if (distinctOnly)
            histories = await db.PlayHistory
                .FromSqlRaw($@"
                SELECT ph.* FROM {nameof(Database.PlayHistory)} ph
                INNER JOIN (
                    SELECT {nameof(History.Id)}, MAX({nameof(History.Timestamp)}) as MaxTimestamp
                    FROM {nameof(Database.PlayHistory)}
                    GROUP BY {nameof(History.Id)}
                ) latest ON ph.{nameof(History.Id)} = latest.{nameof(History.Id)} AND ph.{nameof(History.Timestamp)} = latest.MaxTimestamp
                ORDER BY ph.{nameof(History.Timestamp)} DESC
                LIMIT {{0}}", limit)
                .AsNoTracking()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        else
            histories = await db.PlayHistory
                .AsNoTracking()
                .OrderByDescending(h => h.Timestamp)
                .Take(limit)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Fetch matching VideoInfoCache entries
        var ids = histories.Select(h => h.Id).OfType<string>().Distinct().ToList();
        var cacheDict = ids.Count == 0
            ? new Dictionary<string, VideoInfoCache>()
            : await db.VideoInfoCache
                .AsNoTracking()
                .Where(v => ids.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, cancellationToken).ConfigureAwait(false);

        // Project to ViewModel in-memory
        return
        [
            .. histories.Select(h =>
            {
                cacheDict.TryGetValue(h.Id ?? string.Empty, out var meta);
                return new HistoryItemViewModel(h, meta);
            })
        ];
    }

    public static async Task<VideoInfoCache?> GetVideoInfoCacheAsync(string videoId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(videoId))
            return null;

        await using var db = await ContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.VideoInfoCache
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == videoId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Batch lookup of cached metadata rows, chunked to stay under SQLite's parameter limit.</summary>
    public static async Task<Dictionary<string, VideoInfoCache>> GetVideoInfoCachesAsync(
        IEnumerable<string> videoIds, CancellationToken cancellationToken = default)
    {
        var ids = videoIds.Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
        if (ids.Count == 0)
            return [];

        const int chunkSize = 500;
        var result = new Dictionary<string, VideoInfoCache>(ids.Count);
        await using var db = await ContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        for (var offset = 0; offset < ids.Count; offset += chunkSize)
        {
            var chunk = ids.GetRange(offset, Math.Min(chunkSize, ids.Count - offset));
            var rows = await db.VideoInfoCache
                .AsNoTracking()
                .Where(v => chunk.Contains(v.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
                result[row.Id] = row;
        }

        return result;
    }
}