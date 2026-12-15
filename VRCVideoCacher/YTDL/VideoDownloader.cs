using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Jeek.Avalonia.Localization;
using JetBrains.Annotations;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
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

            OnDownloadStarted?.Invoke(queueItem);

            // Real progress is reported into this activity: yt-dlp's own "[download] x%" output for
            // subprocess downloads, and a ProgressStream for the plain-HTTP ones.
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

            OnDownloadCompleted?.Invoke(queueItem, success);
            OnQueueChanged?.Invoke();
            _currentDownload = null;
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
                        OnQueueChanged?.Invoke();
                    }

                    return;
                }

                existingNode = existingNode.Next;
            }

            if (highPriority)
                _downloadQueue.AddFirst(videoInfo);
            else
                _downloadQueue.AddLast(videoInfo);

            OnQueueChanged?.Invoke();
            _queueSignal.Release();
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

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(timeout, cts.Token));
            if (completedTask == tcs.Task)
            {
                await cts.CancelAsync();
                return await tcs.Task;
            }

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
            OnQueueChanged?.Invoke();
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

    /// <summary>Streams a yt-dlp process' stdout+stderr, reporting download progress and returning the
    /// captured error output (progress lines excluded). Must be awaited before reading <c>ExitCode</c>.</summary>
    private static async Task<string> PumpYtdlpAsync(Process process, YtdlProgress progress)
    {
        var error = new StringBuilder();

        async Task PumpAsync(StreamReader reader, bool capture)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (capture && !line.StartsWith("[download]", StringComparison.Ordinal))
                    error.AppendLine(line);
                progress.Feed(line);
            }
        }

        await Task.WhenAll(PumpAsync(process.StandardOutput, false), PumpAsync(process.StandardError, true));
        return error.ToString().Trim();
    }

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
                ? await DownloadYouTubeSabrAsync(url, tempDownloadPath, videoInfo.DownloadFormat == DownloadFormat.MKV,
                    config.YouTubeMaxResolution, activity, safeVideoId)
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
            Log.Error("File already exists, canceling...");
            return false;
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

        var downloader = new DirectMediaDownloader(HttpUtil.DownloadClient, YtdlManager.Instance.FfmpegPath);
        var result = await downloader.DownloadAsync(sources, outputPath,
            DownloadOptions.FromConfig(format, useYouTubeLimits: true), new InlineProgress(activity));
        if (result.Success)
            return true;

        Log.Error("Failed to download YouTube Video: {VideoId} {Error}", videoId, result.Error);
        return false;
    }

    private async Task<bool> DownloadYouTubeSabrAsync(string url, string outputPath, bool isMkv,
        int maxHeight, StatusActivity activity, string videoId)
    {
        var height = isMkv ? maxHeight : Math.Clamp(maxHeight, 360, 1080);
        var source = await SabrExtractor.ExtractAsync(url, height, YtdlManager.Instance.YtdlPath, null, Log);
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
                ct => SabrExtractor.ExtractAsync(url, height, YtdlManager.Instance.YtdlPath, null, Log, ct));
            await sabr.DownloadAsync(audioStream, videoStream, 0, segment =>
            {
                if (sabr.DurationMs > 0)
                    activity.Report((double)segment.StartMs / sabr.DurationMs);
            });
        }

        var muxer = new SabrSegmentMuxer(YtdlManager.Instance.FfmpegPath, Log);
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
        using var process = new Process();
        process.StartInfo = new()
        {
            FileName = YtdlManager.Instance.YtdlPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // SECURITY: never interpolate the URL raw — see ProcessArgs. (This line was the reported RCE.)
        if (!ProcessArgs.TryUrlArg(url, out var urlArg))
        {
            Log.Error("Refusing to download VRDancing video with unsafe URL: {URL}", url);
            return false;
        }
        process.StartInfo.Arguments = $"-q --ignore-config -o \"{tempDownloadMp4Path}\" --remux-video mp4 {urlArg}";
        Log.Information("Downloading VRDancing Video: {Args}", process.StartInfo.Arguments);
        process.Start();
        var progress = new YtdlProgress(activity);
        var error = await ChildProcessTracker.Instance.Tracking(process, async result =>
        {
            if (result == ChildProcessTracker.TrackResult.Terminating) return "";
            var output = await PumpYtdlpAsync(process, progress);
            await process.WaitForExitAsync();
            return output;
        });

        if (process.ExitCode != 0)
        {
            Log.Error("Failed to download VRDancing Video: {ExitCode} {Url} {Error}", process.ExitCode, url, error);
            return false;
        }

        await Task.Delay(100);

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
            Log.Error("Failed to download VRDancing Video: {Url}", url);
            return false;
        }

        CacheManager.Instance.AddToCache(fileName);
        Log.Information("VRDancing Video Downloaded: {Url}", $"{ConfigManager.Instance.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private async Task<bool> DownloadVideoWithId(VideoInfo videoInfo, StatusActivity activity)
    {
        using var tempDir = new TempDir();
        var tempDownloadMp4Path = Path.Join(tempDir.FullName, TempDownloadMp4Name);

        Log.Information("Downloading Video: {Url}", videoInfo.VideoUrl);
        var url = videoInfo.VideoUrl;
        var response = await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            Log.Information("Redirected to: {Url}", response.Headers.Location);
            url = response.Headers.Location?.ToString();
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
            response.TryDispose();
            return false;
        }

        bool withinLimit;
        await using (var stream = new ProgressStream(
                         await response.Content.ReadAsStreamAsync(),
                         response.Content.Headers.ContentLength,
                         activity.Report,
                         TimeSpan.FromSeconds(60)))
        await using (var fileStream =
                     new FileStream(tempDownloadMp4Path, FileMode.Create, FileAccess.Write, FileShare.None))
            withinLimit = await SafeCopy.TryCopyAsync(stream, fileStream, maxBytes);
        response.TryDispose();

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

        await Task.Delay(10);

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
        // SECURITY: never interpolate the URL raw — a '"' in it would close the quoting and append
        // yt-dlp options of its own (e.g. --exec, i.e. code execution). See ProcessArgs.
        if (!ProcessArgs.TryUrlArg(url, out var urlArg))
        {
            Log.Error("Refusing to download Generic Video with unsafe URL: {Url}", url);
            return false;
        }

        using var process = new Process();
        process.StartInfo = new()
        {
            FileName = YtdlManager.Instance.YtdlPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            Arguments = $"-q -o \"{tempDownloadMp4Path}\" --remux-video mp4 {urlArg}"
        };

        Log.Information("Downloading Generic Video: {Args}", process.StartInfo.Arguments);
        process.Start();
        var progress = new YtdlProgress(activity);
        var error = await ChildProcessTracker.Instance.Tracking(process, async result =>
        {
            if (result == ChildProcessTracker.TrackResult.Terminating) return "";
            var output = await PumpYtdlpAsync(process, progress);
            await process.WaitForExitAsync();
            return output;
        });

        if (process.ExitCode != 0)
        {
            Log.Error("Failed to download Generic Video: {ExitCode} {Url} {Error}", process.ExitCode, url, error);
            return false;
        }

        await Task.Delay(100);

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
            Log.Error("Failed to download Generic Video: {Url}", url);
            return false;
        }

        CacheManager.Instance.AddToCache(fileName);
        Log.Information("Generic Video Downloaded: {Url}", $"{ConfigManager.Instance.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }

    private async Task<bool> DownloadNicoVideo(VideoInfo videoInfo, StatusActivity activity)
    {
        using var tempDir = new TempDir();
        var tempDownloadPath = Path.Join(tempDir.FullName, TempDownloadMp4Name);

        var url = videoInfo.VideoUrl;
        // SECURITY: never interpolate the URL raw — see ProcessArgs.
        if (!ProcessArgs.TryUrlArg(url, out var urlArg))
        {
            Log.Error("Refusing to download NicoNico video with unsafe URL: {Url}", url);
            return false;
        }

        using var process = new Process();
        process.StartInfo = new()
        {
            FileName = YtdlManager.Instance.YtdlPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // NicoVideo playback only supports MP4.
            Arguments = $"-q -o \"{tempDownloadPath}\" --remux-video mp4 {urlArg}"
        };

        Log.Information("Downloading NicoNico Video: {Args}", process.StartInfo.Arguments);
        process.Start();
        var progress = new YtdlProgress(activity);
        var error = await ChildProcessTracker.Instance.Tracking(process, async result =>
        {
            if (result == ChildProcessTracker.TrackResult.Terminating) return "";
            var output = await PumpYtdlpAsync(process, progress);
            await process.WaitForExitAsync();
            return output;
        });

        if (process.ExitCode != 0)
        {
            Log.Error("Failed to download NicoNico Video: {ExitCode} {Url} {Error}", process.ExitCode, url, error);
            return false;
        }

        await Task.Delay(100);

        var fileName = $"{videoInfo.VideoId}.{videoInfo.DownloadFormat.ToString().ToLower()}";
        var filePath = Path.Join(CacheManager.Instance.CachePath, fileName);
        if (File.Exists(filePath))
        {
            Log.Error("File already exists, canceling...");
            Try.Run(() =>
            {
                if (File.Exists(tempDownloadPath))
                    File.Delete(tempDownloadPath);
            }).OnFailure(ex => Log.Error(ex, "Failed to delete temp file: {Ex}", ex.ToString()));
            return false;
        }

        if (File.Exists(tempDownloadPath))
            File.Move(tempDownloadPath, filePath);
        else
        {
            Log.Error("Failed to download NicoNico Video: {Url}", url);
            return false;
        }

        CacheManager.Instance.AddToCache(fileName);
        Log.Information("NicoNico Video Downloaded: {Url}", $"{ConfigManager.Instance.Config.YtdlpWebServerUrl}/{fileName}");
        return true;
    }
}