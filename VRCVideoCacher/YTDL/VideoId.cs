using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using JetBrains.Annotations;
using Newtonsoft.Json;
using VRCVideoCacher.Database;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Services.YouTube;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL.SiteHandlers;

namespace VRCVideoCacher.YTDL;

[Singleton]
public partial class VideoId
{
    internal static Uri? ToUri(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;

    internal static string HashUrl(string url) =>
        Convert.ToBase64String(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(url)))
            .Replace("/", "")
            .Replace("+", "")
            .Replace("=", "");

    private static Process GetYtdlpProcess()
    {
        var process = new Process
        {
            StartInfo =
            {
                FileName = YtdlManager.Instance.YtdlPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        return process;
    }

    private async Task<(string Output, string Error, int ExitCode)> RunYtdlpAsync(List<string> args, string url)
    {
        // SECURITY: the URL may come from a remote redirect. Never interpolate it raw — a '"' in it would
        // close the quoting and let it append its own options (e.g. --exec, i.e. code execution).
        if (!ProcessArgs.TryUrlArg(url, out var urlArg))
        {
            Log.Warning("Refusing to pass unsafe URL to yt-dlp: {URL}", url);
            return (string.Empty, "Refused unsafe URL.", -1);
        }

        using var ytdlpProcess = GetYtdlpProcess();
        ytdlpProcess.StartInfo.Arguments = YtdlManager.Instance.GenerateYtdlArgs(args, urlArg);

        // yt-dlp rewrites the cookie jar on exit; overlapping it with the download queue corrupts the
        // session and gets us bot-checked. See YtdlCookieJar.
        await using var cookieJar = await YtdlCookieJar.AcquireIfNeededAsync();

        Log.Information("Starting yt-dlp with args: {Args:l}", ytdlpProcess.StartInfo.Arguments);
        ytdlpProcess.Start();
        using var processTracker = ChildProcessTracker.Instance.Tracking(ytdlpProcess);
        if (processTracker.TrackResult == ChildProcessTracker.TrackResult.Terminating) return ("", "", 0);
        var outputTask = ytdlpProcess.StandardOutput.ReadToEndAsync();
        var errorTask = ytdlpProcess.StandardError.ReadToEndAsync();
        var output = await outputTask;
        var error = await errorTask;
        await ytdlpProcess.WaitForExitAsync();
        Log.Information("Finished yt-dlp");
        return (output.Trim(), error.Trim(), ytdlpProcess.ExitCode);
    }

    [PublicAPI]
    public async Task<VideoInfo?> GetVideoId(string url, bool avPro)
    {
        url = url.Trim();
        url = await SiteHandlerRegistry.ApplyRewrites(url);

        var uri = ToUri(url);
        if (uri == null) return null;

        var handler = SiteHandlerRegistry.Resolve(uri);
        return handler == null ? null : await handler.GetVideoInfo(url, uri, avPro);
    }

    private static Task<YouTubeClient> CreateYouTubeClientAsync(CancellationToken ct = default) =>
        YouTubeClient.CreateDefaultAsync(!SabrExtractor.AccountIsPremium && BgUtilPotProvider.IsReady,
            Program.IsCookiesEnabledAndValid(), ct);

    [PublicAPI]
    public async Task<string> TryGetYouTubeVideoId(string url)
    {
        YouTubeMetadata data;
        try
        {
            var client = await CreateYouTubeClientAsync();
            data = await client.GetMetadataAsync(url);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to get video ID: {Error}", ex.Message);
            return string.Empty;
        }

        if (string.IsNullOrEmpty(data.Id) || data.Duration is null)
        {
            Log.Warning("Failed to get video ID");
            return string.Empty;
        }

        await DatabaseManager.AddVideoInfoCacheAsync(new()
        {
            Id = data.Id,
            Title = data.Title,
            Author = data.Author,
            Duration = data.Duration,
            Type = UrlType.YouTube
        });

        if (data.IsLive)
        {
            Log.Warning("Failed to get video ID: Video is a stream");
            return string.Empty;
        }

        // ReSharper disable once InvertIf
        if (data.Duration > ConfigManager.Instance.Config.CacheYouTubeMaxLength * 60)
        {
            Log.Warning("Failed to get video ID: Video is longer than configured max length ({Length}s > {Max}s)",
                data.Duration, ConfigManager.Instance.Config.CacheYouTubeMaxLength * 60);
            return string.Empty;
        }

        return data.Id;
    }

    [PublicAPI]
    public async Task<string> GetURLResonite(VideoInfo videoInfo)
    {
        // Don't hit YouTube for a video we already know is gone — a looping player would otherwise get us
        // bot-checked. Resonite treats an empty response as "no video", which is what we want here.
        if (videoInfo.UrlType == UrlType.YouTube && UnavailableVideoCache.IsUnavailable(videoInfo.VideoId))
            return string.Empty;

        var url = videoInfo.VideoUrl;
        if (videoInfo.UrlType == UrlType.YouTube)
        {
            try
            {
                var client = await CreateYouTubeClientAsync();
                var json = await client.GetYtDlpJsonAsync(url);
                return json.ToString(Formatting.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (UnavailableVideoCache.IsUnavailabilityError(ex.Message))
                    UnavailableVideoCache.Mark(videoInfo.VideoId);
                else if (ex.Message.Contains("Sign in to confirm you’re not a bot")) // Exact Text, do not modify.
                    Log.Error("Fix this error by running cookie setup.");
                else
                    Log.Warning(ex, "Failed to get YouTube info: {Url}", url);
                return string.Empty;
            }
        }

        var args = new List<string>();
        // Only accept a plain language tag: it is embedded inside a quoted -f argument.
        if (ProcessArgs.IsSafeToken(ConfigManager.Instance.Config.YtdlpDubLanguage))
            args.Add($"-f \"[language={ConfigManager.Instance.Config.YtdlpDubLanguage}]\"");
        args.Add("--flat-playlist");
        args.Add("-i");
        args.Add("-J"); // --dump-single-json
        args.Add("-s");
        args.Add("--impersonate=\"safari\"");
        args.Add("--extractor-args=\"youtube:player_client=web;youtubetab:skip=authcheck\"");

        var (output, error, exitCode) = await RunYtdlpAsync(args, url);
        // ReSharper disable once InvertIf
        if (exitCode != 0)
        {
            // Remember a gone video so the next request short-circuits before touching YouTube.
            if (videoInfo.UrlType == UrlType.YouTube && UnavailableVideoCache.IsUnavailabilityError(error))
                UnavailableVideoCache.Mark(videoInfo.VideoId);
            else if (error.Contains("Sign in to confirm you’re not a bot")) // Exact Text, do not modify.
                Log.Error("Fix this error by running cookie setup.");

            return string.Empty;
        }

        return output;
    }

    [PublicAPI]
    public async Task<Tuple<string, bool>> GetUrl(VideoInfo videoInfo, bool avPro)
    {
        var url = videoInfo.VideoUrl;

        // if url contains "results?" then it's a search
        if (videoInfo.VideoUrl.Contains("results?") && videoInfo.UrlType == UrlType.YouTube)
        {
            const string message = "URL is a search query, cannot get video URL.";
            return new(message, false);
        }

        if (videoInfo.UrlType == UrlType.YouTube)
        {
            try
            {
                var client = await CreateYouTubeClientAsync();
                var config = ConfigManager.Instance.Config;
                var dub = ProcessArgs.IsSafeToken(config.YtdlpDubLanguage) ? config.YtdlpDubLanguage : null;
                var (streamUrl, success) = await client.GetLegacyStreamUrlAsync(url, avPro,
                    config.YouTubeMaxResolution, config.YtdlpAllowAV1, config.AllowVP9, dub);
                if (!success && avPro)
                {
                    Log.Warning("AVPro format request failed, retrying with the Unity Player format.");
                    (streamUrl, success) = await client.GetLegacyStreamUrlAsync(url, false,
                        config.YouTubeMaxResolution, config.YtdlpAllowAV1, config.AllowVP9, null);
                }

                if (success) return new(streamUrl, true);
                return new(string.Empty, false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex.Message.Contains("Sign in to confirm you’re not a bot")) // Exact Text, do not modify.
                    Log.Error("Fix this error by running cookie setup.");
                else
                    Log.Warning(ex, "Failed to get YouTube stream URL: {Url}", url);
                if (avPro)
                {
                    Log.Warning("AVPro format request failed, retrying with the Unity Player format.");
                    try
                    {
                        var client = await CreateYouTubeClientAsync();
                        var config = ConfigManager.Instance.Config;
                        var (streamUrl, success) = await client.GetLegacyStreamUrlAsync(url, false,
                            config.YouTubeMaxResolution, config.YtdlpAllowAV1, config.AllowVP9, null);
                        if (success) return new(streamUrl, true);
                    }
                    catch (Exception retryEx) when (retryEx is not OperationCanceledException)
                    {
                        Log.Warning(retryEx, "Failed to get YouTube stream URL: {Url}", url);
                        return new(retryEx.Message, false);
                    }
                }

                return new(ex.Message, false);
            }
        }

        var uri = ToUri(url);
        var handler = uri != null ? SiteHandlerRegistry.Resolve(uri) : null;
        var args = handler?.GetYtdlpArguments(uri!, avPro) ?? [];
        args.Add("--get-url");

        var (output, error, exitCode) = await RunYtdlpAsync(args, url);

        if (exitCode == 0) // success
            return new(output, true);

        if (error.Contains("Sign in to confirm you’re not a bot")) // Exact Text, do not modify.
            Log.Error("Fix this error by running cookie setup.");

        // ReSharper disable once InvertIf
        if (error.Contains(
                "Requested format is not available. Use --list-formats for a list of available formats") && avPro)
        {
            Log.Warning("AVPro format request failed, retrying with the Unity Player format.");
            // ReSharper disable once TailRecursiveCall
            return await GetUrl(videoInfo, false);
        }

        return new(error, false);
    }
}