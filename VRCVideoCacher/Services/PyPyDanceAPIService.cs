using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using VRCVideoCacher.Database;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.Services;

internal class PyPyDanceBundle
{
    [JsonPropertyName("songs")] public List<PyPyDanceSong>? Songs { get; set; }
}

public class PyPyDanceSong
{
    [JsonPropertyName("i")] public int? Id { get; set; }

    [JsonPropertyName("n")] public string? Name { get; set; }

    [JsonPropertyName("s")] public int? StartTime { get; set; }

    [JsonPropertyName("e")] public int? EndTime { get; set; }
}

[JsonSerializable(typeof(PyPyDanceBundle))]
internal partial class PyPyDanceBundleContext : JsonSerializerContext
{
}
[Singleton]
public partial class PyPyDanceApiService
{
    private const string PyPyDanceApiUrl = "https://api.pypy.dance/bundle";
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
    private DateTime _lastFetch = DateTime.MinValue;
    private volatile Dictionary<int, PyPyDanceSong> _songs = [];

    private readonly HttpClient _httpClient = new()
    {
        DefaultRequestHeaders =
        {
            {
                "User-Agent", $"VRCVideoCacher {Program.Version}"
            }
        },
        Timeout = TimeSpan.FromSeconds(10)
    };

    private async Task<PyPyDanceSong?> GetVideoInfo(int? videoId)
    {
        if (videoId is 0 or null) return null;

        return await Try.Run(async () =>
        {
            var songs = _songs;
            if ((DateTime.UtcNow - _lastFetch).TotalMinutes > 60)
            {
                await _fetchGate.WaitAsync();
                try
                {
                    if ((DateTime.UtcNow - _lastFetch).TotalMinutes > 60)
                    {
                        try
                        {
                            await FetchBundle();
                        }
                        finally
                        {
                            _lastFetch = DateTime.UtcNow;
                        }
                    }
                    songs = _songs;
                }
                finally
                {
                    _fetchGate.Release();
                }
            }

            return songs.GetValueOrDefault((int)videoId);
        }).GetOrElse(_ => Task.FromResult<PyPyDanceSong?>(null));
    }

    private async Task FetchBundle()
    {
        var req = await _httpClient.GetStringAsync(PyPyDanceApiUrl);
        var bundle = JsonSerializer.Deserialize(req, PyPyDanceBundleContext.Default.PyPyDanceBundle);
        if (bundle?.Songs == null) return;
        var songs = new Dictionary<int, PyPyDanceSong>();
        foreach (var song in bundle.Songs)
            if (song.Id is { } id)
                songs.TryAdd(id, song);
        _songs = songs;
    }

    [PublicAPI]
    public async Task DownloadMetadata(int idInt, string videoId)
    {
        await Try.Run(async () =>
        {
            var thumbnailUrl = $"https://api.pypy.dance/thumb?id={idInt}";
            await ThumbnailManager.TrySaveThumbnail(videoId, thumbnailUrl);

            var songInfo = await GetVideoInfo(idInt);
            int? duration = null;
            if (songInfo?.EndTime != null)
                duration = songInfo.EndTime;
            if (songInfo?.StartTime != null && duration != null)
                duration -= songInfo.StartTime;

            await DatabaseManager.AddVideoInfoCacheAsync(new()
            {
                Id = videoId,
                Title = songInfo?.Name,
                Author = null,
                Duration = duration,
                Type = UrlType.PyPyDance
            });
        }).OnFailure(ex =>
        {
            Log.Error(ex, "Failed to download video metadata: {Ex}", ex.ToString());
            return Unit.TaskValue;
        });
    }
}