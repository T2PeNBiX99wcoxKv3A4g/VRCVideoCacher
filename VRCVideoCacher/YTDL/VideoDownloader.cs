using System.Collections.Concurrent;
using System.Net;
using Jeek.Avalonia.Localization;
using JetBrains.Annotations;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.Native;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Services.YouTube;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL;

[Singleton]
public partial class VideoDownloader
{
    private const string TempDownloadMp4Name = "_tempVideo.mp4";
    private const string TempDownloadMkvName = "_tempVideo.mkv";

    private readonly LinkedList<VideoInfo> _downloadQueue = new();
    private readonly Lock _queueLock = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly ConcurrentDictionary<string, List<TaskCompletionSource<bool>>> _waiters = new();

    // Current download tracking
    private VideoInfo? _currentDownload;
    private volatile StatusActivity? _currentActivity;

    private VideoDownloader()
    {
        Task.Run(DownloadThread);
    }

    // Events for UI
    public static event Action<VideoInfo>? OnDownloadStarted;
    public static event Action<VideoInfo, bool>? OnDownloadCompleted;
    public static event Action? OnQueueChanged;

    private static string GetDownloadKey(VideoInfo info) => $"{info.VideoId}_{info.DownloadFormat}";

    private async Task DownloadThread()
    {
        while (!ChildProcessTracker.Instance.Terminating)
        {
            await _queueSignal.WaitAsync();
            if (ChildProcessTracker.Instance.Terminating) break;

            VideoInfo? queueItem;
            lock (_queueLock)
            {
                if (_downloadQueue.Count == 0)
                {
                    _currentDownload = null;
                    continue;
                }

                queueItem = _downloadQueue.First?.Value;
                if (queueItem == null)
                    continue;

                _downloadQueue.RemoveFirst();
                _currentDownload = queueItem;
            }

            Raise(OnDownloadStarted, queueItem, nameof(OnDownloadStarted));

            // Real progress is reported into this activity by the download pipelines.
            using var activity = StatusService.Begin(StatusCategory.Downloading,
                string.Format(Localizer.Get("StatusDownloading"), queueItem.VideoId));
            _currentActivity = activity;

            var success = await Try.Run(async () => queueItem.UrlType switch
            {
                UrlType.YouTube => await DownloadYouTubeVideo(queueItem, activity),
                UrlType.PyPyDance => await DownloadVideoWithId(queueItem, activity),
                UrlType.VRDancing => await DownloadVRDancingVideoWithId(queueItem, activity),
                UrlType.NicoVideo => await DownloadNicoVideo(queueItem, activity),
                UrlType.Other => await DownloadGenericVideo(queueItem, activity),
                _ => throw new ArgumentOutOfRangeException()
            }).GetOrElse(ex =>
            {
                Log.Error(ex, "Exception during download: {Ex}", ex.ToString());
                return Task.FromResult(false);
            });

            _currentActivity = null;

            var key = GetDownloadKey(queueItem);
            if (_waiters.TryRemove(key, out var tcsList))
                lock (tcsList)
                    foreach (var tcs in tcsList)
                        tcs.TrySetResult(success);

            _currentDownload = null;
            Raise(OnDownloadCompleted, queueItem, success, nameof(OnDownloadCompleted));
            Raise(OnQueueChanged, nameof(OnQueueChanged));
        }
    }

    [PublicAPI]
    public void QueueDownload(VideoInfo videoInfo, bool highPriority = false)
    {
        lock (_queueLock)
        {
            if (_currentDownload != null &&
                _currentDownload.VideoId == videoInfo.VideoId &&
                _currentDownload.DownloadFormat == videoInfo.DownloadFormat)
                return;

            var existingNode = _downloadQueue.First;
            while (existingNode != null)
            {
                if (existingNode.Value.VideoId == videoInfo.VideoId &&
                    existingNode.Value.DownloadFormat == videoInfo.DownloadFormat)
                {
                    if (highPriority && existingNode != _downloadQueue.First)
                    {
                        _downloadQueue.Remove(existingNode);
                        _downloadQueue.AddFirst(videoInfo);
                        Raise(OnQueueChanged, nameof(OnQueueChanged));
                    }

                    return;
                }

                existingNode = existingNode.Next;
            }

            if (highPriority)
                _downloadQueue.AddFirst(videoInfo);
            else
                _downloadQueue.AddLast(videoInfo);

            Raise(OnQueueChanged, nameof(OnQueueChanged));
            _queueSignal.Release();
        }
    }

    private void Raise(Action? handler, string name)
    {
        try
        {
            handler?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Download queue handler {Handler} failed", name);
        }
    }

    private void Raise<T>(Action<T>? handler, T value, string name)
    {
        try
        {
            handler?.Invoke(value);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Download queue handler {Handler} failed", name);
        }
    }

    private void Raise<T1, T2>(Action<T1, T2>? handler, T1 value1, T2 value2, string name)
    {
        try
        {
            handler?.Invoke(value1, value2);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Download queue handler {Handler} failed", name);
        }
    }

    [PublicAPI]
    public async Task<bool> DownloadAndWaitAsync(VideoInfo videoInfo, TimeSpan timeout, bool highPriority = true)
    {
        var ext = videoInfo.DownloadFormat.ToString().ToLower();
        var fileName = $"{videoInfo.VideoId}.{ext}";
        var filePath = Path.Join(CacheManager.Instance.CachePath, fileName);
        if (File.Exists(filePath))
            return true;

        if (videoInfo.DownloadFormat != DownloadFormat.MP4)
        {
            // Any container can be served to AVPro: an MP4 cache copy (SABR convergence writes one)
            // satisfies this download too.
            var mp4Path = Path.Join(CacheManager.Instance.CachePath, $"{videoInfo.VideoId}.mp4");
            if (File.Exists(mp4Path))
                return true;
        }

        var key = GetDownloadKey(videoInfo);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var list = _waiters.GetOrAdd(key, _ => []);
        lock (list)
            list.Add(tcs);

        QueueDownload(videoInfo, highPriority);

        if (File.Exists(filePath))
        {
            if (_waiters.TryGetValue(key, out var existingList))
                lock (existingList)
                    existingList.Remove(tcs);

            return true;
        }

        try
        {
            return await tcs.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            Log.Warning("DownloadAndWaitAsync timed out for {VideoId}", videoInfo.VideoId);
            return false;
        }
        finally
        {
            if (_waiters.TryGetValue(key, out var existingList))
                lock (existingList)
                    existingList.Remove(tcs);
        }
    }

    [PublicAPI]
    public void ClearQueue()
    {
        lock (_queueLock)
        {
            _downloadQueue.Clear();
            Raise(OnQueueChanged, nameof(OnQueueChanged));
        }
    }

    // Public accessors for UI
    [PublicAPI]
    public IReadOnlyList<VideoInfo> GetQueueSnapshot()
    {
        lock (_queueLock)
            return [.. _downloadQueue];
    }

    [PublicAPI]
    public int GetQueueCount()
    {
        lock (_queueLock)
            return _downloadQueue.Count;
    }

    [PublicAPI]
    public VideoInfo? GetCurrentDownload() => _currentDownload;

    /// <summary>Completion fraction (0..1) of the download in progress, or null when unknown/idle.</summary>
    [PublicAPI]
    public double? GetCurrentDownloadProgress() => _currentActivity?.Progress;

    private async Task<bool> DownloadYouTubeVideo(VideoInfo videoInfo, StatusActivity activity)
    {
        var url = videoInfo.VideoUrl;

        // Don't run extraction against a video we already know is gone — both to spare the download the
        // two YouTube hits below (id lookup + download) and to avoid the failure spam that gets us bot-checked.
        if (UnavailableVideoCache.IsUnavailable(videoInfo.VideoId))
        {
            Log.Information("Skipping download of known-unavailable YouTube video {VideoId}", videoInfo.VideoId);
            return false;
        }

        var videoId = await Try.Run<string?>(async () => await VideoId.Instance.TryGetYouTubeVideoId(url)).GetOrElse(ex =>
        {
            Log.Error(ex, "Not downloading YouTube video: {Url} {Ex}", url, ex.ToString());
            return Task.FromResult<string?>(null);
        });

        if (videoId is not { } safeVideoId || !ProcessArgs.IsSafeId(safeVideoId))
        {
            Log.Warning("Invalid YouTube URL: {Url}", url);
            return false;
        }

        Log.Information("Downloading YouTube Video: {VideoId} ({Format})", safeVideoId,
            videoInfo.DownloadFormat);
        using var tempDir = new TempDir();
        var extension = videoInfo.DownloadFormat.ToString().ToLowerInvariant();
        var tempDownloadPath = Path.Join(tempDir.FullName, $"_tempVideo.{extension}");

        try
        {
            var client = await YouTubeClient.CreateDefaultAsync(
                !SabrExtractor.AccountIsPremium && BgUtilPotProvider.IsReady,
                Program.IsCookiesEnabledAndValid());
            var media = await client.GetMediaAsync(url);
            var config = ConfigManager.Instance.Config;
            var dub = ProcessArgs.IsSafeToken(config.YtdlpDubLanguage) ? config.YtdlpDubLanguage : null;
            var (videoSelector, audioSelector) = YouTubeFormatSelector.BuildDownloadSelectors(
                videoInfo.DownloadFormat == DownloadFormat.MKV, config.YouTubeMaxResolution,
                config.YtdlpAllowAV1, config.AllowVP9, dub);
            var video = YouTubeFormatSelector.Select(media.Formats, videoSelector);
            var audio = YouTubeFormatSelector.Select(media.Formats, audioSelector);

            var success = video?.Protocol == "sabr" || audio?.Protocol == "sabr"
                ? await DownloadYouTubeSabrWithFallbackAsync(url, tempDownloadPath, videoInfo.DownloadFormat,
                    activity, safeVideoId)
                : await DownloadYouTubeDirectAsync(media, video, audio, tempDownloadPath, videoInfo.DownloadFormat,
                    activity, safeVideoId);
            if (!success)
                return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (UnavailableVideoCache.IsUnavailabilityError(ex.Message))
                UnavailableVideoCache.Mark(safeVideoId);
            Log.Error(ex, "Failed to download YouTube Video: {Url} {Error}", url, ex.Message);
            if (ex.Message.Contains("Sign in to confirm you’re not a bot") || ex.Message.Contains("not a bot"))
                Log.Error(
                    "Fix this error by following these instructions: https://github.com/clienthax/VRCVideoCacherBrowserExtension");
            return false;
        }

        var fileName = $"{safeVideoId}.{extension}";
        var filePath = Path.Join(CacheManager.Instance.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Information("YouTube Video {VideoId} was already cached while downloading; keeping the existing file",
                safeVideoId);
            TryDeleteTempFile(tempDownloadPath);
            return true;
        }

        if (!File.Exists(tempDownloadPath))
        {
            Log.Error("Failed to download YouTube Video: {Url}", url);
            return false;
        }

        File.Move(tempDownloadPath, filePath);
        CacheManager.Instance.AddToCache(fileName);
        Log.Information("YouTube Video Downloaded: {Url}", $"{ConfigManager.Instance.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private async Task<bool> DownloadYouTubeDirectAsync(YouTubeMedia media, YouTubeFormat? video,
        YouTubeFormat? audio, string outputPath, DownloadFormat format, StatusActivity activity, string videoId)
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] =
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
            ["Referer"] = "https://www.youtube.com/"
        };

        MediaSource Source(string url)
        {
            var uri = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed : null;
            Func<CancellationToken, Task<string?>>? cookieProvider = null;
            if (uri is not null && Program.IsCookiesEnabledAndValid())
                cookieProvider = ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    var header = Program.Cookies.GetCookieHeader(uri);
                    return Task.FromResult<string?>(string.IsNullOrEmpty(header) ? null : header);
                };
            return new(url, headers, cookieProvider);
        }

        var sources = new List<MediaSource>();
        if (video?.Url is { Length: > 0 } videoUrl && video.Protocol != "sabr")
        {
            sources.Add(Source(videoUrl));
            if (!video.IsCombined)
            {
                if (audio?.Url is { Length: > 0 } audioUrl && audio.Protocol != "sabr")
                    sources.Add(Source(audioUrl));
                else
                    sources.Clear();
            }
        }

        if (sources.Count == 0 && !string.IsNullOrEmpty(media.HlsManifestUrl))
            sources.Add(Source(media.HlsManifestUrl));
        if (sources.Count == 0)
        {
            Log.Error("Failed to download YouTube Video: no downloadable format for {VideoId}", videoId);
            return false;
        }

        Log.Information("Downloading YouTube Video directly: {VideoId} ({Sources} source(s))", videoId,
            sources.Count);
        var downloader = new DirectMediaDownloader(HttpUtil.DownloadClient, ToolManager.Instance.FfmpegPath);
        var result = await downloader.DownloadAsync(sources, outputPath,
            DownloadOptions.FromConfig(format, useYouTubeLimits: true), new InlineProgress(activity));
        if (result.Success)
            return true;

        Log.Error("Failed to download YouTube Video: {VideoId} {Error}", videoId, result.Error);
        return false;
    }

    private async Task<bool> DownloadYouTubeSabrWithFallbackAsync(string url, string outputPath,
        DownloadFormat format, StatusActivity activity, string videoId)
    {
        try
        {
            return await DownloadYouTubeSabrAsync(url, outputPath, format == DownloadFormat.MKV,
                ConfigManager.Instance.Config.YouTubeMaxResolution, activity, videoId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "SABR download failed for {VideoId}; falling back to a non-SABR download", videoId);
        }

        // Re-extract with profiles that never expose SABR formats: authenticated sessions use
        // TVHTML5 (cookies + signatureTimestamp), anonymous/expired sessions fall back to Android VR.
        var client = await YouTubeClient.CreateDefaultAsync(usePotProvider: false,
            useCookies: Program.IsCookiesEnabledAndValid(),
            primary: YouTubeClientProfile.TvDowngraded, fallback: YouTubeClientProfile.AndroidVr);
        var media = await client.GetMediaAsync(url);
        var config = ConfigManager.Instance.Config;
        var dub = ProcessArgs.IsSafeToken(config.YtdlpDubLanguage) ? config.YtdlpDubLanguage : null;
        var (videoSelector, audioSelector) = YouTubeFormatSelector.BuildDownloadSelectors(
            format == DownloadFormat.MKV, config.YouTubeMaxResolution, config.YtdlpAllowAV1, config.AllowVP9, dub);
        var video = YouTubeFormatSelector.Select(media.Formats, videoSelector);
        var audio = YouTubeFormatSelector.Select(media.Formats, audioSelector);
        if (video?.Protocol == "sabr" || audio?.Protocol == "sabr")
        {
            Log.Error("Non-SABR fallback for {VideoId} returned SABR formats", videoId);
            return false;
        }

        return await DownloadYouTubeDirectAsync(media, video, audio, outputPath, format, activity, videoId);
    }

    private async Task<bool> DownloadYouTubeSabrAsync(string url, string outputPath, bool isMkv,
        int maxHeight, StatusActivity activity, string videoId)
    {
        Log.Information("Downloading YouTube Video over SABR: {VideoId}", videoId);
        var height = isMkv ? maxHeight : Math.Clamp(maxHeight, 360, 1080);
        var source = await SabrExtractor.ExtractAsync(url, height, Log);
        if (source.IsLive)
        {
            Log.Warning("Refusing to cache live YouTube video {VideoId}", videoId);
            return false;
        }

        var videoPath = outputPath + ".v.tmp";
        var audioPath = outputPath + ".a.tmp";
        using var http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        await using (var videoStream = File.Create(videoPath))
        await using (var audioStream = File.Create(audioPath))
        {
            var sabr = new SabrClient(http, source, Log,
                ct => SabrExtractor.ExtractAsync(url, height, Log, ct));
            await sabr.DownloadAsync(audioStream, videoStream, 0, segment =>
            {
                if (sabr.DurationMs > 0)
                    activity.Report((double)segment.StartMs / sabr.DurationMs);
            });
        }

        var muxer = new SabrSegmentMuxer(ToolManager.Instance.FfmpegPath, Log);
        await muxer.MuxCompleteAsync(videoPath, audioPath, outputPath, container: isMkv ? "mkv" : "mp4");
        return true;
    }

    private sealed class InlineProgress(StatusActivity activity) : IProgress<double>
    {
        public void Report(double value) => activity.Report(value);
    }

    private async Task<bool> DownloadVRDancingVideoWithId(VideoInfo videoInfo, StatusActivity activity)
    {
        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);
        var url = videoInfo.VideoUrl;
        if (!ProcessArgs.TryCanonicalizeUrl(url, out _))
        {
            Log.Error("Refusing to download VRDancing video with unsafe URL: {URL}", url);
            return false;
        }

        Log.Information("Downloading VRDancing Video: {Url}", url);
        if (!await DownloadNativeAsync(videoInfo, tempDownloadMp4Path, activity, "VRDancing Video"))
            return false;

        return FinalizeCachedVideo(videoInfo, tempDownloadMp4Path, "VRDancing Video", "VRDancing Video Downloaded");
    }

    private async Task<bool> DownloadVideoWithId(VideoInfo videoInfo, StatusActivity activity)
    {
        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);

        Log.Information("Downloading Video: {Url}", videoInfo.VideoUrl);
        var url = videoInfo.VideoUrl;
        var response = await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        try
        {
            if (response.StatusCode == HttpStatusCode.Redirect)
            {
                Log.Information("Redirected to: {Url}", response.Headers.Location);
                url = response.Headers.Location?.ToString();
                response.Dispose();
                response = await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            }

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("Failed to download video: {Url}", url);
                return false;
            }

            var maxBytes = SafeCopy.ToBytes(ConfigManager.Instance.Config.MaxDownloadSizeInGb);
            if (maxBytes > 0 && response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            {
                Log.Warning("Refusing to download {Url}: {Size} bytes is over the {Limit} GB download limit", url,
                    contentLength, ConfigManager.Instance.Config.MaxDownloadSizeInGb);
                return false;
            }

            bool withinLimit;
            await using (var stream = new ProgressStream(
                             await response.Content.ReadAsStreamAsync(),
                             response.Content.Headers.ContentLength,
                             activity.Report,
                             TimeSpan.FromSeconds(60)))
            await using (var fileStream = new FileStream(tempDownloadMp4Path, new FileStreamOptions
                         {
                             Mode = FileMode.Create,
                             Access = FileAccess.Write,
                             Share = FileShare.None,
                             BufferSize = 81920,
                             Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                         }))
                withinLimit = await SafeCopy.TryCopyAsync(stream, fileStream, maxBytes);

            if (!withinLimit)
            {
                // The body grew past the ceiling while streaming (Content-Length missing, or decompressed size).
                Log.Warning("Aborted download of {Url}: over the {Limit} GB download limit", url,
                    ConfigManager.Instance.Config.MaxDownloadSizeInGb);
                Try.Run(() =>
                {
                    if (File.Exists(tempDownloadMp4Path))
                        File.Delete(tempDownloadMp4Path);
                }).OnFailure(ex => Log.Error(ex, "Failed to delete temp file: {Ex}", ex.ToString()));
                return false;
            }
        }
        finally
        {
            response.Dispose();
        }

        var fileName = $"{videoInfo.VideoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.Instance.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Error("File already exists, canceling...");
            Try.Run(() =>
            {
                if (File.Exists(tempDownloadMp4Path))
                    File.Delete(tempDownloadMp4Path);
            }).OnFailure(ex => Log.Error(ex, "Failed to delete temp file: {Ex}", ex.ToString()));
            return false;
        }

        if (File.Exists(tempDownloadMp4Path))
            File.Move(tempDownloadMp4Path, filePath);
        else
        {
            Log.Error("Failed to download Video: {Url}", url);
            return false;
        }

        CacheManager.Instance.AddToCache(fileName);
        Log.Information("Video Downloaded: {Url}", $"{ConfigManager.Instance.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private async Task<bool> DownloadGenericVideo(VideoInfo videoInfo, StatusActivity activity)
    {
        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);
        var url = videoInfo.VideoUrl;
        if (!ProcessArgs.TryCanonicalizeUrl(url, out _))
        {
            Log.Error("Refusing to download Generic Video with unsafe URL: {Url}", url);
            return false;
        }

        Log.Information("Downloading Generic Video: {Url}", url);
        if (!await DownloadNativeAsync(videoInfo, tempDownloadMp4Path, activity, "Generic Video"))
            return false;

        return FinalizeCachedVideo(videoInfo, tempDownloadMp4Path, "Generic Video", "Generic Video Downloaded");
    }

    private async Task<bool> DownloadNicoVideo(VideoInfo videoInfo, StatusActivity activity)
    {
        using var tempDir = new TempDir();
        var tempDownloadPath = Path.Join(tempDir.FullName, TempDownloadMp4Name);
        var url = videoInfo.VideoUrl;
        if (!ProcessArgs.TryCanonicalizeUrl(url, out _))
        {
            Log.Error("Refusing to download NicoNico video with unsafe URL: {Url}", url);
            return false;
        }

        // NicoVideo playback only supports MP4.
        Log.Information("Downloading NicoNico Video: {Url}", url);
        if (!await DownloadNativeAsync(videoInfo, tempDownloadPath, activity, "NicoNico Video"))
            return false;

        return FinalizeCachedVideo(videoInfo, tempDownloadPath, "NicoNico Video", "NicoNico Video Downloaded");
    }

    private async Task<bool> DownloadNativeAsync(VideoInfo videoInfo, string outputPath, StatusActivity activity,
        string label)
    {
        var resolver = new NativeMediaResolver(cookies: Program.Cookies);
        var media = await resolver.ResolveAsync(videoInfo);
        if (media == null || media.Sources.Count == 0)
        {
            Log.Error("Failed to download {Label}: {Url} (no media resolved)", label, videoInfo.VideoUrl);
            return false;
        }

        var downloader = new DirectMediaDownloader(HttpUtil.DownloadClient, ToolManager.Instance.FfmpegPath);
        var options = DownloadOptions.FromConfig(videoInfo.DownloadFormat) with
        {
            Remux = true
        };
        var result = await downloader.DownloadAsync(media.Sources, outputPath, options, new InlineProgress(activity));
        if (result.Success && File.Exists(outputPath))
            return true;

        Log.Error("Failed to download {Label}: {Url} {Error}", label, videoInfo.VideoUrl,
            result.Error ?? "no output file");
        return false;
    }

    private bool FinalizeCachedVideo(VideoInfo videoInfo, string tempPath, string label, string successLabel)
    {
        var fileName = $"{videoInfo.VideoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.Instance.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Error("File already exists, canceling...");
            TryDeleteTempFile(tempPath);
            return false;
        }

        if (!File.Exists(tempPath))
        {
            Log.Error("Failed to download {Label}: {Url}", label, videoInfo.VideoUrl);
            return false;
        }

        File.Move(tempPath, filePath);
        CacheManager.Instance.AddToCache(fileName);
        Log.Information("{Label}: {Url}", successLabel,
            $"{ConfigManager.Instance.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private void TryDeleteTempFile(string path)
    {
        Try.Run(() =>
        {
            if (File.Exists(path))
                File.Delete(path);
        }).OnFailure(ex => Log.Error(ex, "Failed to delete temp file: {Ex}", ex.ToString()));
    }
}