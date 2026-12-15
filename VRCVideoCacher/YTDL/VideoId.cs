using System.Security.Cryptography;
using System.Text;
using JetBrains.Annotations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Database;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.Native;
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
                var json = await client.GetExtractorJsonAsync(url);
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

        try
        {
            var resolver = new NativeMediaResolver(cookies: Program.Cookies);
            var media = await resolver.ResolveAsync(videoInfo);
            if (media == null)
            {
                Log.Warning("Failed to resolve media info: {Url}", url);
                return string.Empty;
            }

            return BuildResoniteJson(videoInfo, media).ToString(Formatting.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to resolve media info: {Url}", url);
            return string.Empty;
        }
    }

    private static JObject BuildResoniteJson(VideoInfo videoInfo, ResolvedMedia media)
    {
        var root = new JObject
        {
            ["id"] = media.Id,
            ["title"] = media.Title,
            ["author"] = ToToken(media.Author),
            ["author_name"] = ToToken(media.Author),
            ["duration"] = ToToken(media.Duration),
            ["is_live"] = media.IsLive,
            ["webpage_url"] = videoInfo.VideoUrl,
            ["url"] = media.DirectUrl ?? string.Empty,
            ["extractor"] = ExtractName(videoInfo.UrlType),
            ["extractor_key"] = ExtractName(videoInfo.UrlType),
            ["formats"] = new JArray(media.Formats.Select(format => new JObject
            {
                ["format_id"] = format.FormatId,
                ["url"] = format.Url,
                ["ext"] = format.Ext,
                ["protocol"] = format.Protocol,
                ["vcodec"] = ToToken(format.VCodec),
                ["acodec"] = ToToken(format.ACodec),
                ["height"] = ToToken(format.Height),
                ["width"] = ToToken(format.Width),
                ["resolution"] = ToToken(format.Resolution),
                ["tbr"] = ToToken(format.Tbr)
            }))
        };
        return root;
    }

    private static JToken ToToken(object? value) => value is null ? JValue.CreateNull() : JToken.FromObject(value);

    private static string ExtractName(UrlType urlType) => urlType switch
    {
        UrlType.PyPyDance => "pypy",
        UrlType.VRDancing => "vrdancing",
        UrlType.NicoVideo => "niconico",
        UrlType.YouTube => "youtube",
        _ => "generic"
    };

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
        if (uri == null)
            return new("Invalid URL.", false);

        try
        {
            var resolver = new NativeMediaResolver(cookies: Program.Cookies);
            var media = await resolver.ResolveAsync(videoInfo, avPro);
            if (media?.DirectUrl is { Length: > 0 } directUrl)
                return new(directUrl, true);

            if (!avPro)
                return new($"No playable media found for URL: {url}", false);

            Log.Warning("AVPro media resolution failed, retrying with the Unity Player format.");
            return await GetUrl(videoInfo, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to resolve stream URL: {Url}", url);
            if (avPro)
                return await GetUrl(videoInfo, false);
            return new(ex.Message, false);
        }
    }
}
