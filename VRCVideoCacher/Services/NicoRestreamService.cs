using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using EmbedIO;
using JetBrains.Annotations;
using Serilog;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services.Native;
using VRCVideoCacher.Services.Nico;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services;

public static partial class NicoRestreamService
{
    private static readonly ILogger Log = Program.Logger.ForContext(typeof(NicoRestreamService));

    private static readonly ConcurrentDictionary<string, INicoSession> Sessions = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<INicoSession?>>> Starting = new();
    private static readonly ConcurrentDictionary<string, (TempDir TempDir, string FilePath)> TempFiles = new();
    private static readonly ConcurrentDictionary<string, Task<string?>> TempDownloadsInFlight = new();

    private static readonly HttpClient HttpClient = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        UseCookies = false,
        AllowAutoRedirect = true
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    static NicoRestreamService()
    {
        Directory.CreateDirectory(HlsRootPath);
        CleanOrphanedSessions();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupAll();
        Task.Run(ReaperLoop);
    }

    public static string HlsRootPath { get; } = Path.Join(Program.DataPath, "nico_hls");

    private static void CleanOrphanedSessions()
    {
        Try.Run(() =>
        {
            foreach (var dir in Directory.EnumerateDirectories(HlsRootPath))
                Try.Run(() => Directory.Delete(dir, true));
        });
    }

    private static void CleanupAll()
    {
        foreach (var session in Sessions.Values)
            session.TryDispose();
        Sessions.Clear();

        foreach (var (_, (tempDir, _)) in TempFiles)
            tempDir.TryDispose();
        TempFiles.Clear();
    }

    private static async Task ReaperLoop()
    {
        while (!ChildProcessTracker.Instance.Terminating)
        {
            if (ChildProcessTracker.Instance.Terminating) break;
            await Task.Delay(TimeSpan.FromSeconds(30));
            var now = DateTime.UtcNow;
            foreach (var (id, session) in Sessions)
            {
                var maxIdle = session is NicoLiveSession ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(15);
                if (now - session.LastAccess > maxIdle)
                    if (Sessions.TryRemove(id, out var removed))
                        removed.TryDispose();
            }
        }
    }

    [PublicAPI]
    public static async Task<string?> GetRestreamUrlAsync(VideoInfo videoInfo)
    {
        var videoId = videoInfo.VideoId;
        var session = await EnsureSessionAsync(videoId);
        return session?.PlaybackUrl;
    }

    public static async Task EnsureAsync(string videoId, string fileName)
    {
        if (Sessions.TryGetValue(videoId, out var session))
        {
            await session.EnsureAsync(fileName);
            return;
        }

        var started = await EnsureSessionAsync(videoId);
        if (started != null)
            await started.EnsureAsync(fileName);
    }

    private static async Task<INicoSession?> EnsureSessionAsync(string videoId)
    {
        if (Sessions.TryGetValue(videoId, out var existing))
        {
            existing.Touch();
            return existing;
        }

        var lazy = Starting.GetOrAdd(videoId, id => new(async () =>
        {
            try
            {
                var muxer = new NicoSegmentMuxer(ToolManager.Instance.FfmpegPath, Log);
                if (NicoVideoApiService.Instance.IsValidLiveId(id))
                {
                    var liveRes = await NicoVideoApiService.Instance.FetchLiveResult(id);
                    if (liveRes == null || string.IsNullOrEmpty(liveRes.WebSocketUrl))
                        return null;

                    var liveSession =
                        await NicoLiveSession.StartAsync(id, liveRes, HlsRootPath, HttpClient, muxer, Log);
                    if (liveSession != null)
                        Sessions[id] = liveSession;
                    return liveSession;
                }
                else
                {
                    var res = await NicoVideoApiService.Instance.FetchVideoResult(id);
                    if (res == null || string.IsNullOrEmpty(res.StreamUrl))
                        return null;

                    var session =
                        await NicoHlsSession.StartAsync(id, res.StreamUrl, res.Cookies, HlsRootPath, HttpClient, muxer,
                            Log);

                    Sessions[id] = session;
                    return session;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to start NicoNico session for {VideoId}", id);
                return null;
            }
            finally
            {
                Starting.TryRemove(id, out _);
            }
        }, LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazy.Value;
    }

    [PublicAPI]
    public static async Task<string?> DownloadTempVideoAsync(VideoInfo videoInfo, TimeSpan timeout)
    {
        var videoId = videoInfo.VideoId;
        // ReSharper disable once InvertIf
        if (TempFiles.TryGetValue(videoId, out var existing) && File.Exists(existing.FilePath))
        {
            var baseUrl = ConfigManager.Instance.Config.YtdlpWebServerUrl.TrimEnd('/');
            var fileExt = Path.GetExtension(existing.FilePath).TrimStart('.');
            return $"{baseUrl}/nico/temp/{videoId}.{fileExt}";
        }

        return await TempDownloadsInFlight.GetOrAdd(videoId, key => Task.Run<string?>(async () =>
        {
            var tempDir = new TempDir();
            var keepTempDir = false;
            try
            {
                var tempDownloadPath = Path.Join(tempDir.FullName, $"{key}.mp4");
                if (!ProcessArgs.TryCanonicalizeUrl(videoInfo.VideoUrl, out _))
                {
                    Log.Warning("Refusing to download temporary NicoNico video with unsafe URL: {Url}",
                        videoInfo.VideoUrl);
                    return null;
                }

                using var activity = StatusService.Begin(StatusCategory.Downloading,
                    $"Downloading NicoNico {key}");
                using var cts = new CancellationTokenSource(timeout);
                var resolver = new NativeMediaResolver(cookies: Program.Cookies);
                var media = await resolver.ResolveAsync(videoInfo, avPro: false, ct: cts.Token);
                if (media == null || media.Sources.Count == 0)
                {
                    Log.Warning("Failed to download temporary NicoNico: {VideoId} (no media resolved)", key);
                    return null;
                }

                var downloader = new DirectMediaDownloader(HttpUtil.DownloadClient, ToolManager.Instance.FfmpegPath);
                var options = DownloadOptions.FromConfig(DownloadFormat.MP4) with
                {
                    Remux = true
                };
                var result = await downloader.DownloadAsync(media.Sources, tempDownloadPath, options,
                    new ActivityProgress(activity), cts.Token);
                if (!result.Success || !File.Exists(tempDownloadPath))
                {
                    Log.Warning("Failed to download temporary NicoNico: {VideoId} {Error}", key, result.Error);
                    return null;
                }

                if (TempFiles.TryRemove(key, out var old))
                    old.TempDir.TryDispose();

                TempFiles[key] = (tempDir, tempDownloadPath);
                keepTempDir = true;

                var url = $"{ConfigManager.Instance.Config.YtdlpWebServerUrl.TrimEnd('/')}/nico/temp/{key}.mp4";
                return url;
            }
            catch (OperationCanceledException)
            {
                Log.Warning("Temporary NicoNico download timed out: {VideoId}", key);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "Failed to download temporary NicoNico: {VideoId}", key);
                return null;
            }
            finally
            {
                if (!keepTempDir)
                    tempDir.TryDispose();
                TempDownloadsInFlight.TryRemove(key, out _);
            }
        }));
    }

    public static async Task HandleTempVideoAsync(IHttpContext context, string fileName)
    {
        var videoId = Path.GetFileNameWithoutExtension(fileName);
        if (!TempFiles.TryGetValue(videoId, out var tempItem) ||
            string.IsNullOrEmpty(tempItem.FilePath) ||
            !File.Exists(tempItem.FilePath))
        {
            context.Response.StatusCode = 404;
            await SendStringWithLengthAsync(context, "Temp video not found", "text/plain");
            return;
        }

        var filePath = tempItem.FilePath;
        var fileLength = new FileInfo(filePath).Length;
        // NicoVideo playback only supports MP4.
        const string contentType = "video/mp4";

        context.Response.ContentType = contentType;
        context.Response.Headers["Access-Control-Allow-Origin"] = "*";
        context.Response.Headers["Access-Control-Allow-Headers"] = "*";
        context.Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
        context.Response.Headers["Accept-Ranges"] = "bytes";

        var rangeHeader = context.Request.Headers["Range"];
        if (string.IsNullOrEmpty(rangeHeader))
        {
            context.Response.StatusCode = 200;
            context.Response.ContentLength64 = fileLength;
            await using var fs = new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = 81920,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
            await using var os = context.OpenResponseStream();
            await fs.CopyToAsync(os, 81920);
            context.SetHandled();
            return;
        }

        var match = RangeHeaderRegex().Match(rangeHeader);
        if (!match.Success)
        {
            context.Response.StatusCode = 416;
            context.Response.Headers["Content-Range"] = $"bytes */{fileLength}";
            context.SetHandled();
            return;
        }

        var start = long.Parse(match.Groups[1].Value);
        var end = match.Groups[2].Success && !string.IsNullOrEmpty(match.Groups[2].Value)
            ? long.Parse(match.Groups[2].Value)
            : fileLength - 1;

        if (start >= fileLength || end >= fileLength || start > end)
        {
            context.Response.StatusCode = 416;
            context.Response.Headers["Content-Range"] = $"bytes */{fileLength}";
            context.SetHandled();
            return;
        }

        var length = end - start + 1;
        context.Response.StatusCode = 206;
        context.Response.ContentLength64 = length;
        context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{fileLength}";

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            await using var fs = new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = 81920,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
            await using var os = context.OpenResponseStream();
            fs.Seek(start, SeekOrigin.Begin);
            var remaining = length;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await fs.ReadAsync(buffer.AsMemory(0, toRead));
                if (read == 0) break;
                await os.WriteAsync(buffer.AsMemory(0, read));
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        context.SetHandled();
    }

    private static async Task SendStringWithLengthAsync(IHttpContext context, string text, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        context.Response.Headers["Access-Control-Allow-Origin"] = "*";
        context.Response.Headers["Access-Control-Allow-Headers"] = "*";
        context.Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
        await using var os = context.OpenResponseStream();
        await os.WriteAsync(bytes);
        context.SetHandled();
    }

    [GeneratedRegex(@"bytes=(\d+)-(\d*)")]
    private static partial Regex RangeHeaderRegex();

    private sealed class ActivityProgress(StatusActivity activity) : IProgress<double>
    {
        public void Report(double value) => activity.Report(value);
    }
}