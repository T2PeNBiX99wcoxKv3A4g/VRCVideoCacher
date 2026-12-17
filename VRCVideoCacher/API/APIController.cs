using System.Text;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using JetBrains.Annotations;
using Serilog;
using VRCVideoCacher.Database;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.API;

public class ApiController : WebApiController
{
    private static readonly ILogger Log = Program.Logger.ForContext<ApiController>();

    public static bool Enabled = true;

    [Route(HttpVerbs.Post, "/youtube-cookies")]
    [PublicAPI]
    public async Task ReceiveYoutubeCookies()
    {
        HttpContext.Response.Headers.Add("Access-Control-Allow-Origin", "*");
        using var reader = new StreamReader(HttpContext.OpenRequestStream(), Encoding.UTF8);
        var cookies = await reader.ReadToEndAsync();
        cookies = FilterCookies(cookies);
        if (!Program.IsCookiesValid(cookies))
        {
            Log.Error("Invalid cookies received, maybe you haven't logged in yet, not saving.");
            HttpContext.Response.StatusCode = 400;
            await HttpContext.SendStringAsync("Invalid cookies.", "text/plain", Encoding.UTF8);
            return;
        }

        await Program.Cookies.ReplaceFromHeaderStringAsync(cookies);
        await Program.Cookies.FlushAsync();

        HttpContext.Response.StatusCode = 200;
        await HttpContext.SendStringAsync("Cookies received.", "text/plain", Encoding.UTF8);

        Log.Information("Received Youtube cookies from browser extension.");
        Program.NotifyCookiesUpdated();
        if (!ConfigManager.Instance.Config.YtdlpUseCookies)
            Log.Warning("Config is NOT set to use cookies from browser extension.");
    }

    internal static string FilterCookies(string cookies)
    {
        if (cookies.Length == 0)
            return string.Empty;

        var builder = new StringBuilder(cookies.Length);
        var first = true;
        var start = 0;
        while (true)
        {
            var end = cookies.IndexOf('\n', start);
            var line = end < 0 ? cookies.AsSpan(start) : cookies.AsSpan(start, end - start);
            if (!IsStCookieLine(line))
            {
                if (!first)
                    builder.Append('\n');
                builder.Append(line);
                first = false;
            }

            if (end < 0)
                break;
            start = end + 1;
        }

        return builder.ToString();
    }

    // Netscape cookie format: domain flag path secure expiration name value
    // Skip lines where the cookie name (index 5) starts with "ST-"
    // Breaks YT cookie checks otherwise, seems to be a mostly firefox issue.
    private static bool IsStCookieLine(ReadOnlySpan<char> line)
    {
        var fields = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '\t')
                continue;
            fields++;
            if (fields == 5)
                return line[(i + 1)..].StartsWith("ST-", StringComparison.Ordinal);
        }

        return false;
    }

    [Route(HttpVerbs.Get, "/getvideo")]
    [PublicAPI]
    public async Task GetVideo()
    {
        if(!Enabled)
        {
            Log.Warning("API is disabled, ignoring request.");
            HttpContext.Response.StatusCode = 403;
            await HttpContext.SendStringAsync("API is disabled.", "text/plain", Encoding.UTF8);
            return;
        }
        // escape double quotes for our own safety
        var requestUrl = Request.QueryString["url"]?.Replace("\"", "%22").Trim();
        var avPro = string.Compare(Request.QueryString["avpro"], "true", StringComparison.OrdinalIgnoreCase) == 0;
        var source = Request.QueryString["source"];

        if (string.IsNullOrEmpty(requestUrl))
        {
            Log.Warning("No URL provided.");
            await HttpContext.SendStringAsync("No URL provided.", "text/plain", Encoding.UTF8);
            return;
        }

        Log.Information("Request URL: {Url}", requestUrl);

        var config = ConfigManager.Instance.Config;

        if (requestUrl.StartsWith("https://eu2.vrdancing.club/weekend/") && config.RedirectVRDancing)
        {
            await HttpContext.SendStringAsync(requestUrl.Replace("eu2", "na2"), "text/plain", Encoding.UTF8);
            return;
        }

        if (IsBlockedUrl(requestUrl, config.BlockedUrls))
        {
            Log.Warning("URL Is Blocked: {Url}", requestUrl);
            requestUrl = config.BlockRedirect;
        }

        foreach (var (redirectUrl, redirectTo) in config.RedirectUrls)
        {
            if (!requestUrl.StartsWith(redirectUrl)) continue;
            Log.Information("URL Is Redirected: {Url}", requestUrl);
            requestUrl = redirectTo;
            break;
        }

        if (requestUrl.StartsWith("https://mightygymcdn.nyc3.cdn.digitaloceanspaces.com"))
        {
            Log.Information("URL Is Mighty Gym: Bypassing.");
            await HttpContext.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
            return;
        }

        // pls no villager
        if (requestUrl.StartsWith("https://anime.illumination.media"))
            avPro = true;
        else if (requestUrl.Contains(".imvrcdn.com") ||
                 requestUrl.Contains(".illumination.media") && !requestUrl.StartsWith("https://yt.illumination.media"))
        {
            Log.Information("URL Is Illumination media: Bypassing.");
            await HttpContext.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
            return;
        }

        // bypass vfi - cinema
        if (requestUrl.StartsWith("https://virtualfilm.institute"))
        {
            Log.Information("URL Is VFI - Cinema: Bypassing.");
            await HttpContext.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
            return;
        }

        if (requestUrl.StartsWith("https://manifest.googlevideo.com"))
        {
            Log.Information("URL already handled: Return.");
            await HttpContext.SendStringAsync(requestUrl, "text/plain", Encoding.UTF8);
            return;
        }

        if (requestUrl.StartsWith(config.YtdlpWebServerUrl))
        {
            Log.Information("URL Is Local Cache: Return.");
            await HttpContext.SendStringAsync(requestUrl, "text/plain", Encoding.UTF8);
            return;
        }

        var videoInfo = await VideoId.Instance.GetVideoId(requestUrl, avPro);
        if (videoInfo == null)
        {
            Log.Information("Failed to get Video Info for URL: {Url}", requestUrl);
            return;
        }

        await DatabaseManager.AddPlayHistoryAsync(videoInfo);

        if (source == "resonite")
        {
            Log.Information("Request sent from resonite sending json.");
            await HttpContext.SendStringAsync(await VideoId.Instance.GetURLResonite(videoInfo), "text/plain", Encoding.UTF8);
            return;
        }

        var (isCached, filePath, fileName) = GetCachedFile(videoInfo.VideoId, avPro);
        if (isCached)
        {
            File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow);
            var url = $"{config.YtdlpWebServerUrl}/{fileName}";
            Log.Information("Responding with Cached URL: {Url}", url);
            await HttpContext.SendStringAsync(url, "text/plain", Encoding.UTF8);
            return;
        }

        if (string.IsNullOrEmpty(videoInfo.VideoId))
        {
            Log.Information("Failed to get Video ID: Bypassing.");
            await HttpContext.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
            return;
        }

        // A player that loops on a deleted video would otherwise make us re-extract against YouTube on
        // every request, which is exactly what gets us bot-checked. If we already learned the video is
        // gone, refuse it here — before any YouTube contact — with a 403 so the player stops asking.
        if (videoInfo.UrlType == UrlType.YouTube && UnavailableVideoCache.IsUnavailable(videoInfo.VideoId))
        {
            await RespondVideoUnavailable(videoInfo.VideoId);
            return;
        }

        if (config.CacheOnly)
        {
            Log.Information("Cache Only Mode Enabled: Bypassing.");
            await HttpContext.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
            return;
        }

        // Direct live streams (MPEG-TS / HLS / DASH) are player-native: probing them with extraction only
        // adds latency and can turn a perfectly playable stream into a 401. Pass one through only after
        // confirming it actually serves media; otherwise return empty rather than a dead URL. This
        // applies to both players: AVPro decodes these containers natively, and the Unity player could
        // not have played a live stream through the old extraction path either — the difference is that
        // the short path skips a pointless probe. Verification still guarantees the URL is real media.
        if (videoInfo.UrlType == UrlType.Other &&
            DirectStreamProbe.IsDirectStreamUrl(videoInfo.VideoUrl))
        {
            if (await DirectStreamProbe.IsPlayableAsync(videoInfo.VideoUrl))
            {
                Log.Information("Responding with verified direct stream URL: {Url}", videoInfo.VideoUrl);
                await HttpContext.SendStringAsync(videoInfo.VideoUrl, "text/plain", Encoding.UTF8);
            }
            else
            {
                Log.Information("Direct stream is not playable, refusing: {Url}", videoInfo.VideoUrl);
                await HttpContext.SendStringAsync(string.Empty, "text/plain", Encoding.UTF8);
            }

            return;
        }

        if (videoInfo.UrlType == UrlType.NicoVideo)
        {
            if (avPro)
            {
                var streamUrl = await NicoRestreamService.GetRestreamUrlAsync(videoInfo);
                if (!string.IsNullOrEmpty(streamUrl))
                {
                    Log.Information("Responding with NicoNico HLS restream URL: {Url}", streamUrl);
                    await HttpContext.SendStringAsync(streamUrl, "text/plain", Encoding.UTF8);

                    if (!NicoVideoApiService.Instance.IsValidLiveId(videoInfo.VideoId) && config.CacheNicoVideo)
                        VideoDownloader.Instance.QueueDownload(videoInfo);

                    return;
                }

                if (!NicoVideoApiService.Instance.IsValidLiveId(videoInfo.VideoId))
                    Log.Warning("NicoNico HLS restream URL resolution failed for {VideoId}, falling back to download.",
                        videoInfo.VideoId);
            }

            if (NicoVideoApiService.Instance.IsValidLiveId(videoInfo.VideoId))
            {
                Log.Warning("Failed to serve NicoNico Live: {VideoId}", videoInfo.VideoId);
                HttpContext.Response.StatusCode = 500;
                await HttpContext.SendStringAsync("Failed to load NicoNico Live.", "text/plain", Encoding.UTF8);
                return;
            }

            if (config.CacheNicoVideo)
            {
                Log.Information("NicoNico requested, downloading and waiting for cache for {VideoId}...",
                    videoInfo.VideoId);
                var downloaded = await VideoDownloader.Instance.DownloadAndWaitAsync(videoInfo, TimeSpan.FromMinutes(2));
                (isCached, filePath, fileName) = GetCachedFile(videoInfo.VideoId, avPro);
                if (downloaded && isCached)
                {
                    File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow);
                    var url = $"{config.YtdlpWebServerUrl}/{fileName}";
                    Log.Information("Responding with Cached NicoNico URL: {Url}", url);
                    await HttpContext.SendStringAsync(url, "text/plain", Encoding.UTF8);
                    return;
                }
            }
            else
            {
                Log.Information("NicoNico requested with cache disabled, downloading to temporary file for {VideoId}...",
                    videoInfo.VideoId);
                var tempUrl = await NicoRestreamService.DownloadTempVideoAsync(videoInfo, TimeSpan.FromMinutes(2));
                if (!string.IsNullOrEmpty(tempUrl))
                {
                    Log.Information("Responding with NicoNico restream URL: {Url}", tempUrl);
                    await HttpContext.SendStringAsync(tempUrl, "text/plain", Encoding.UTF8);
                    return;
                }
            }

            Log.Warning("Failed to download or serve NicoNico: {VideoId}", videoInfo.VideoId);
            HttpContext.Response.StatusCode = 500;
            await HttpContext.SendStringAsync("Failed to load NicoNico.", "text/plain", Encoding.UTF8);
            return;
        }

        // SABR-first (SabrPreferStreaming): route every AVPro YouTube request through the SABR restream
        // path before trying the legacy direct URL. SABR serves HLS, which only AVPro can play — the Unity
        // built-in player (avpro=false) can't, so it must take the legacy direct-URL path below instead.
        // When off ("legacy-first"), skip this and let the legacy path run first; SABR-only videos still
        // fall back to SABR via the rescue below.
        if (config.SabrPreferStreaming && avPro && videoInfo.UrlType == UrlType.YouTube)
        {
            var forcedUrl = await SabrRestreamService.TryGetRestreamUrlAsync(videoInfo);
            if (!string.IsNullOrEmpty(forcedUrl))
            {
                Log.Information("Responding with forced SABR restream URL: {Url}", forcedUrl);
                await HttpContext.SendStringAsync(forcedUrl, "text/plain", Encoding.UTF8);
                // The SABR session fetches the whole video anyway and writes the cached file itself, so
                // downloading it again would fetch the same video twice.
                // Never queue a livestream: it has no end, and the download worker is a single serial
                // thread, so one live job blocks every other cache download indefinitely.
                if (config.CacheYouTube && !SabrRestreamService.CacheConverges
                                        && !SabrRestreamService.IsLiveSession(videoInfo.VideoId))
                    VideoDownloader.Instance.QueueDownload(videoInfo);
                return;
            }

            Log.Warning("Forced SABR restream failed; falling back to normal resolution.");

            // The SABR extract may have just learned the video is gone (deleted/private). If so, don't
            // fall through to another extraction call for the same dead video — refuse it now.
            if (UnavailableVideoCache.IsUnavailable(videoInfo.VideoId))
            {
                await RespondVideoUnavailable(videoInfo.VideoId);
                return;
            }
        }

        var (response, success) = await VideoId.Instance.GetUrl(videoInfo, avPro);
        if (!success)
        {
            Log.Warning("Get URL: {Error}", response);
            // only send the error back if it's for YouTube, otherwise let it play the request URL normally
            if (videoInfo.UrlType == UrlType.YouTube)
            {
                // A genuinely gone video fails identically on every retry — and through SABR too — so
                // record it and stop, sparing both the SABR rescue below and the player's next request.
                if (UnavailableVideoCache.IsUnavailabilityError(response))
                {
                    UnavailableVideoCache.Mark(videoInfo.VideoId);
                    await RespondVideoUnavailable(videoInfo.VideoId);
                    return;
                }

                // SABR-only videos have no playable direct URL; try to restream them live — but only for
                // AVPro, since SABR serves HLS the Unity built-in player cannot play. A non-AVPro SABR-only
                // video therefore has nothing to fall back to and simply fails (the 500 below).
                if (avPro)
                {
                    var restreamUrl = await SabrRestreamService.TryGetRestreamUrlAsync(videoInfo);
                    if (!string.IsNullOrEmpty(restreamUrl))
                    {
                        Log.Information("Responding with SABR restream URL: {Url}", restreamUrl);
                        await HttpContext.SendStringAsync(restreamUrl, "text/plain", Encoding.UTF8);
                        // Still cache in the background so the next play is a direct cache hit — unless it
                        // is a live broadcast, which can never be "fully" downloaded.
                        if (config.CacheYouTube && !SabrRestreamService.IsLiveSession(videoInfo.VideoId))
                            VideoDownloader.Instance.QueueDownload(videoInfo);
                        return;
                    }
                }

                HttpContext.Response.StatusCode = 500;
                // Never echo extractor details to the player: they can carry local paths and the Windows
                // user name. The details are already in the log above.
                await HttpContext.SendStringAsync("Video unavailable.", "text/plain", Encoding.UTF8);
                return;
            }

            response = string.Empty;
        }

        if (videoInfo.UrlType == UrlType.YouTube ||
            videoInfo.VideoUrl.StartsWith("https://manifest.googlevideo.com") ||
            videoInfo.VideoUrl.Contains("googlevideo.com"))
        {
            var prefetchRetries = VvcConfigService.Instance.CurrentConfig.RetryCount;
            var isPrefetchSuccessful = await VideoTools.Instance.Prefetch(response, prefetchRetries);

            if (!isPrefetchSuccessful && avPro)
            {
                Log.Warning("Prefetch failed with AVPro, retrying without AVPro.");
                avPro = false;
                (response, _) = await VideoId.Instance.GetUrl(videoInfo, avPro);
                await VideoTools.Instance.Prefetch(response, prefetchRetries);
            }
        }

        Log.Information("Responding with URL: {Url}", response);
        await HttpContext.SendStringAsync(response, "text/plain", Encoding.UTF8);

        // Don't attempt to cache if its a livestream
        if (videoInfo.VideoId == "live")
            return;

        // check if file is cached again to handle race condition
        // Only queue when resolution succeeded: for a non-YouTube URL that just failed (a dead or
        // private direct stream), the download would repeat the exact same failure as a background job
        // and surface it again as an error. Direct streams are excluded even on success: a live stream
        // never ends, so it can never become a cache file.
        (isCached, _, _) = GetCachedFile(videoInfo.VideoId, avPro);
        if (success && !isCached && !DirectStreamProbe.IsDirectStreamUrl(videoInfo.VideoUrl) && (
            videoInfo.UrlType == UrlType.YouTube && config.CacheYouTube ||
            videoInfo.UrlType == UrlType.PyPyDance && config.CachePyPyDance ||
            videoInfo.UrlType == UrlType.VRDancing && config.CacheVrDancing ||
            videoInfo.UrlType == UrlType.NicoVideo && config.CacheNicoVideo ||
            videoInfo.UrlType == UrlType.Other && config.CacheGeneric))
            VideoDownloader.Instance.QueueDownload(videoInfo);
    }

    private static bool IsBlockedUrl(string requestUrl, string[] blockedUrls)
    {
        foreach (var blockedUrl in blockedUrls)
            if (requestUrl.StartsWith(blockedUrl))
                return true;
        return false;
    }

    /// <summary>
    ///     Refuses a known-unavailable video with 403. A 4xx tells the player this is a permanent "won't
    ///     serve", so a well-behaved one stops retrying — unlike the 500 a real error returns, which invites
    ///     the retry loop that gets us bot-checked. Either way we no longer touch YouTube for it.
    /// </summary>
    private async Task RespondVideoUnavailable(string videoId)
    {
        Log.Information("Refusing known-unavailable video {VideoId} without contacting YouTube.", videoId);
        HttpContext.Response.StatusCode = 403;
        await HttpContext.SendStringAsync("Video unavailable.", "text/plain", Encoding.UTF8);
    }

    internal static (bool isCached, string filePath, string fileName) GetCachedFile(string videoId, bool avPro)
    {
        var cachePath = CacheManager.Instance.CachePath;
        if (avPro)
        {
            var mkvName = $"{videoId}.mkv";
            var mkvPath = Path.Join(cachePath, mkvName);
            if (File.Exists(mkvPath))
                return (true, mkvPath, mkvName);

            var webmName = $"{videoId}.webm";
            var webmPath = Path.Join(cachePath, webmName);
            if (File.Exists(webmPath))
                return (true, webmPath, webmName);
        }

        var mp4Name = $"{videoId}.mp4";
        var mp4Path = Path.Join(cachePath, mp4Name);
        return (File.Exists(mp4Path), mp4Path, mp4Name);
    }
}