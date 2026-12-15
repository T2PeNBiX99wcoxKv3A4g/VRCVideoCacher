using System.Buffers;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services.Native;

/// <summary>
/// Resolves direct media URLs, HLS/DASH manifests, HTML pages and site-specific public endpoints into
/// downloadable <see cref="MediaSource" /> entries without spawning an external downloader.
/// </summary>
public sealed partial class NativeMediaResolver
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const int MaxHtmlBytes = 4 * 1024 * 1024;
    private const int MaxJsonBytes = 2 * 1024 * 1024;
    private const int MaxRedirects = 5;
    private const int SniffBytes = 512;
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(30);

    private static readonly ILogger Log = Program.Logger.ForContext<NativeMediaResolver>();

    private static readonly HttpClient SharedHttpClient = CreateDefaultHttpClient();

    private static readonly HashSet<string> TwitterHosts =
    [
        "twitter.com", "www.twitter.com", "mobile.twitter.com", "x.com", "www.x.com", "mobile.x.com"
    ];

    private static readonly HashSet<string> VrDancingHosts =
    [
        "na2.vrdancing.club", "eu2.vrdancing.club", "mpegts-beta.vrdancing.club"
    ];

    private readonly HttpClient _http;
    private readonly CookieStore? _cookies;

    public NativeMediaResolver(HttpClient? httpClient = null, CookieStore? cookies = null)
    {
        _http = httpClient ?? SharedHttpClient;
        _cookies = cookies;
    }

    public static bool IsTwitterUri(Uri uri) => TwitterHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    public Task<ResolvedMedia?> ResolveAsync(VideoInfo videoInfo, bool avPro = false, CancellationToken ct = default) =>
        ResolveAsync(videoInfo.VideoUrl, videoInfo.UrlType, videoInfo.VideoId, avPro, ct);

    public async Task<ResolvedMedia?> ResolveAsync(string url, UrlType urlType, string? id = null, bool avPro = false,
        CancellationToken ct = default)
    {
        if (urlType == UrlType.YouTube)
            return null;

        if (!ProcessArgs.TryCanonicalizeUrl(url, out var canonical) ||
            !Uri.TryCreate(canonical, UriKind.Absolute, out var uri) || !IsHttpUri(uri) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            Log.Warning("Refusing to resolve unsafe URL: {Url}", url);
            return null;
        }

        var mediaId = string.IsNullOrEmpty(id) ? VideoId.HashUrl(url.Trim()) : id;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ResolveTimeout);

        try
        {
            return urlType switch
            {
                UrlType.NicoVideo => await ResolveNicoAsync(mediaId, canonical, timeout.Token),
                UrlType.PyPyDance => ResolvePyPyDance(mediaId, canonical, uri),
                UrlType.VRDancing => await ResolvePageMediaAsync(mediaId, canonical, uri, UrlType.VRDancing, timeout.Token),
                _ when IsTwitterUri(uri) => await ResolveTwitterAsync(mediaId, canonical, uri, timeout.Token),
                _ when VrDancingHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase) =>
                    await ResolvePageMediaAsync(mediaId, canonical, uri, UrlType.Other, timeout.Token),
                _ => await ResolvePageMediaAsync(mediaId, canonical, uri, urlType, timeout.Token)
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warning("Native media resolution timed out for {Url}", url);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Native media resolution failed for {Url}", url);
            return null;
        }
    }

    private ResolvedMedia? ResolvePyPyDance(string id, string canonicalUrl, Uri uri)
    {
        var ext = "mp4";
        var format = new ResolvedFormat($"http-{ext}", canonicalUrl, ext, ProtocolFor(uri), "avc1", "mp4a");
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = BrowserUserAgent,
            ["Referer"] = "https://api.pypy.dance/"
        };
        return CreateMedia(id, string.Empty, null, null, false, UrlType.PyPyDance, [format], uri, headers);
    }

    private async Task<ResolvedMedia?> ResolveNicoAsync(string videoId, string url, CancellationToken ct)
    {
        var api = NicoVideoApiService.Instance;
        if (api.IsValidLiveId(videoId))
        {
            var live = await api.FetchLiveResult(videoId);
            if (live == null)
                return null;

            return new ResolvedMedia
            {
                Id = videoId,
                Title = live.Title ?? string.Empty,
                Author = live.Author,
                IsLive = true,
                UrlType = UrlType.NicoVideo,
                Cookies = live.Cookies
            };
        }

        var result = await api.FetchVideoResult(videoId);
        if (result == null || string.IsNullOrEmpty(result.StreamUrl))
            return null;

        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = NicoVideoApiService.UserAgent,
            ["Referer"] = "https://www.nicovideo.jp/",
            ["Origin"] = "https://www.nicovideo.jp",
            ["Accept"] = "*/*"
        };
        var cookies = result.Cookies;
        Func<CancellationToken, Task<string?>>? cookieProvider = null;
        if (cookies.Count > 0)
        {
            var header = string.Join("; ", cookies.Select(pair => $"{pair.Key}={pair.Value}"));
            if (header.Length > 0)
                cookieProvider = _ => Task.FromResult<string?>(header);
        }

        var format = new ResolvedFormat("hls", result.StreamUrl, "mp4", "m3u8_native");
        var source = new MediaSource(result.StreamUrl, headers, cookieProvider);
        return new ResolvedMedia
        {
            Id = videoId,
            Title = result.Title ?? string.Empty,
            Author = result.Author,
            Duration = result.Duration,
            IsLive = false,
            UrlType = UrlType.NicoVideo,
            Formats = [format],
            Sources = [source],
            Headers = headers,
            Cookies = cookies,
            CookieProvider = cookieProvider
        };
    }

    private async Task<ResolvedMedia?> ResolvePageMediaAsync(string id, string inputUrl, Uri uri, UrlType urlType,
        CancellationToken ct)
    {
        using var response = await SendWithRedirectsAsync(HttpMethod.Get, uri,
            "text/html,application/xhtml+xml,application/xml;q=0.9,application/vnd.apple.mpegurl,*/*;q=0.8", ct);
        if (response == null)
            return null;

        if (!response.Message.IsSuccessStatusCode)
        {
            Log.Warning("Media URL returned HTTP {Status}: {Url}", (int)response.Message.StatusCode, inputUrl);
            return null;
        }

        await using var stream = await response.Message.Content.ReadAsStreamAsync(ct);
        var mediaType = response.Message.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
        var pathExtension = Path.GetExtension(response.FinalUri.AbsolutePath).ToLowerInvariant();

        if (mediaType.Contains("mpegurl", StringComparison.Ordinal))
            return BuildSingleMedia(id, response.FinalUri, "hls", urlType, string.Empty, null, null);
        if (mediaType.Contains("dash+xml", StringComparison.Ordinal))
            return BuildSingleMedia(id, response.FinalUri, "dash", urlType, string.Empty, null, null);

        var head = new byte[SniffBytes];
        var headLength = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var prefixText = Encoding.UTF8.GetString(head, 0, headLength);
        var trimmed = prefixText.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

        if (trimmed.StartsWith("#EXTM3U", StringComparison.Ordinal) || pathExtension == ".m3u8" && LooksLikeHlsMarker(trimmed))
            return BuildSingleMedia(id, response.FinalUri, "hls", urlType, string.Empty, null, null);
        if (trimmed.Contains("<MPD", StringComparison.OrdinalIgnoreCase) || pathExtension == ".mpd" && LooksLikeXml(trimmed))
            return BuildSingleMedia(id, response.FinalUri, "dash", urlType, string.Empty, null, null);

        if (mediaType is "text/html" or "application/xhtml+xml" || LooksLikeHtml(trimmed))
        {
            var html = await ReadTextAsync(head, headLength, stream, MaxHtmlBytes, ct);
            var extraction = ExtractHtml(html, response.FinalUri);
            var ordered = OrderGeneric(extraction.Candidates);
            var formats = BuildFormats(ordered);
            if (formats.Count == 0)
                return null;

            var headers = CreateMediaHeaders(response.FinalUri);
            return CreateMedia(id, extraction.Title ?? string.Empty, extraction.Author, extraction.Duration, false,
                urlType, formats, response.FinalUri, headers, extraction: response.FinalUri, cookiesFromStore: true);
        }

        if (TryClassifyMediaExtension(mediaType, pathExtension, head.AsSpan(0, headLength), out var ext))
            return BuildSingleMedia(id, response.FinalUri, ext, urlType, string.Empty, null, null);

        if (mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType is "application/json" or "")
        {
            var text = await ReadTextAsync(head, headLength, stream, MaxHtmlBytes, ct);
            var direct = text.Trim();
            if (direct.Length is > 0 and < 8192 && Uri.TryCreate(direct, UriKind.Absolute, out var linked) &&
                IsHttpUri(linked) && MediaExtensionFromPath(linked.AbsolutePath) is { Length: > 0 } linkedExt)
                return BuildSingleMedia(id, linked, linkedExt, urlType, string.Empty, null, null);
        }

        return null;
    }

    private ResolvedMedia? BuildSingleMedia(string id, Uri mediaUri, string kind, UrlType urlType, string title,
        string? author, double? duration)
    {
        var canonical = ProcessArgs.TryCanonicalizeUrl(mediaUri.AbsoluteUri, out var safe) ? safe : mediaUri.AbsoluteUri;
        if (!Uri.TryCreate(canonical, UriKind.Absolute, out var safeUri) || !IsHttpUri(safeUri))
            return null;

        var format = kind switch
        {
            "hls" => new ResolvedFormat("hls", canonical, "mp4", "m3u8_native"),
            "dash" => new ResolvedFormat("dash", canonical, "mp4", "http_dash_segments"),
            _ => new ResolvedFormat($"http-{kind}", canonical, kind, ProtocolFor(safeUri),
                kind == "mp4" ? "avc1" : kind == "webm" ? "vp9" : null,
                kind == "mp4" ? "mp4a" : kind == "webm" ? "opus" : null)
        };
        return CreateMedia(id, title, author, duration, false, urlType, [format], safeUri,
            CreateMediaHeaders(safeUri), cookiesFromStore: true);
    }

    private ResolvedMedia CreateMedia(
        string id,
        string title,
        string? author,
        double? duration,
        bool isLive,
        UrlType urlType,
        IReadOnlyList<ResolvedFormat> formats,
        Uri sourceUri,
        IReadOnlyDictionary<string, string>? headers,
        Func<CancellationToken, Task<string?>>? cookieProvider = null,
        Uri? extraction = null,
        bool cookiesFromStore = false)
    {
        IReadOnlyDictionary<string, string>? effectiveHeaders = headers;
        if (effectiveHeaders != null && extraction != null)
        {
            var withReferer = new Dictionary<string, string>(effectiveHeaders)
            {
                ["Referer"] = extraction.AbsoluteUri
            };
            effectiveHeaders = withReferer;
        }

        if (cookieProvider == null && cookiesFromStore && _cookies is { } cookieStore)
        {
            var uri = sourceUri;
            cookieProvider = _ =>
            {
                var header = cookieStore.GetCookieHeader(uri);
                return Task.FromResult<string?>(string.IsNullOrEmpty(header) ? null : header);
            };
        }

        IReadOnlyList<MediaSource> sources = formats.Count == 0
            ? []
            : [new MediaSource(formats[0].Url, effectiveHeaders, cookieProvider)];

        return new ResolvedMedia
        {
            Id = id,
            Title = title,
            Author = author,
            Duration = duration,
            IsLive = isLive,
            UrlType = urlType,
            Formats = formats,
            Sources = sources,
            Headers = effectiveHeaders,
            CookieProvider = cookieProvider
        };
    }

    private Dictionary<string, string> CreateMediaHeaders(Uri uri)
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = BrowserUserAgent
        };
        if (IsTwitterUri(uri))
            headers["Referer"] = "https://x.com/";
        return headers;
    }

    private static List<ResolvedFormat> BuildFormats(IReadOnlyList<MediaCandidate> orderedCandidates)
    {
        var formats = new List<ResolvedFormat>(orderedCandidates.Count);
        for (var i = 0; i < orderedCandidates.Count; i++)
        {
            var candidate = orderedCandidates[i];
            var prefix = candidate.Protocol switch
            {
                "m3u8_native" => "hls",
                "http_dash_segments" => "dash",
                _ => candidate.Ext
            };
            var codec = candidate.Protocol is "m3u8_native" or "http_dash_segments"
                ? (null, null)
                : candidate.Ext switch
                {
                    "mp4" or "m4v" or "mov" => ("avc1", "mp4a"),
                    "webm" => ("vp9", "opus"),
                    _ => (null, null)
                };
            formats.Add(new ResolvedFormat(
                $"{prefix}-{i}",
                candidate.Url,
                candidate.Ext,
                candidate.Protocol,
                codec.Item1,
                codec.Item2,
                candidate.Width,
                candidate.Height,
                candidate.TbrBps / 1000.0,
                candidate.Filesize,
                candidate.Note));
        }

        return formats;
    }

    private static List<MediaCandidate> OrderGeneric(IEnumerable<MediaCandidate> candidates) =>
    [
        .. candidates
            .Select((candidate, index) => (candidate, index))
            .OrderBy(pair => GenericRank(pair.candidate))
            .ThenBy(pair => pair.index)
            .Select(pair => pair.candidate)
    ];

    private static int GenericRank(MediaCandidate candidate)
    {
        if (candidate.Protocol is "m3u8_native") return 1;
        if (candidate.Protocol is "http_dash_segments") return 2;
        return candidate.Ext is "mp4" or "m4v" or "mov" ? 0 : 3;
    }

    private async Task<ResolvedMedia?> ResolveTwitterAsync(string id, string inputUrl, Uri uri, CancellationToken ct)
    {
        var match = TweetIdRegex().Match(uri.AbsolutePath);
        if (!match.Success)
        {
            Log.Warning("Failed to parse tweet ID from URL: {Url}", inputUrl);
            return null;
        }

        var tweetId = match.Groups[1].Value;
        var candidates = new List<MediaCandidate>();
        string? title = null;
        string? author = null;
        double? duration = null;

        async Task<bool> TryEndpointAsync(string endpoint, Func<JToken, bool> parser)
        {
            var body = await TryGetStringAsync(endpoint, MaxJsonBytes, "application/json", ct);
            if (body == null)
                return false;
            try
            {
                var root = JToken.Parse(body);
                if (!parser(root))
                    return false;
                if (candidates.Count > 0)
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Debug(ex, "Failed to parse Twitter endpoint response from {Endpoint}", endpoint);
            }

            return false;
        }

        static string? GetTitle(JToken? token)
        {
            if (token is not JObject obj)
                return null;
            return StringValue(Child(obj, "text")) ?? StringValue(Child(obj, "full_text")) ??
                   StringValue(Child(Child(obj, "raw_text"), "text"));
        }

        static string? GetAuthor(JToken? token)
        {
            if (token is not JObject obj)
                return null;
            var user = Child(obj, "user") ?? Child(obj, "author");
            return StringValue(Child(user, "name")) ?? StringValue(Child(user, "screen_name"))
                   ?? StringValue(Child(obj, "user_name")) ?? StringValue(Child(obj, "user_screen_name"));
        }

        var found = await TryEndpointAsync($"https://api.fxtwitter.com/status/{tweetId}", root =>
        {
            var tweet = Child(root, "tweet");
            if (tweet == null)
                return false;
            title ??= GetTitle(tweet);
            author ??= GetAuthor(tweet);
            duration ??= NumberValue(Child(tweet, "duration"));
            var media = Child(tweet, "media");
            var addedBefore = candidates.Count;
            if (Child(media, "videos") is JArray videos)
                foreach (var video in videos.OfType<JObject>())
                    AddVariantCandidates(candidates, video);
            if (Child(media, "all") is JArray all)
                foreach (var item in all.OfType<JObject>())
                    if (StringValue(Child(item, "type")) is "video" or "gif")
                        AddVariantCandidates(candidates, item);
            return candidates.Count > addedBefore;
        });

        if (!found)
            found = await TryEndpointAsync(
                $"https://cdn.syndication.twimg.com/tweet-result?id={tweetId}&lang=en", root =>
                {
                    title ??= GetTitle(root);
                    author ??= GetAuthor(root);
                    var addedBefore = candidates.Count;
                    foreach (var video in FindObjects(root, "video").OfType<JObject>())
                        if (Child(video, "variants") is JArray variants)
                            foreach (var variant in variants.OfType<JObject>())
                                AddVariantObject(candidates, variant);
                    CollectVariantArrays(root, candidates);
                    duration ??= NumberValue(Child(Child(root, "video"), "durationMs")) is { } ms
                        ? ms / 1000.0
                        : NumberValue(Child(root, "duration"));
                    return candidates.Count > addedBefore;
                });

        if (!found)
            found = await TryEndpointAsync($"https://api.vxtwitter.com/status/{tweetId}", root =>
            {
                if (root is not JObject obj)
                    return false;
                title ??= GetTitle(obj);
                author ??= GetAuthor(obj);
                var addedBefore = candidates.Count;
                if (Child(obj, "media_extended") is JArray mediaExtended)
                    foreach (var item in mediaExtended.OfType<JObject>())
                    {
                        var type = StringValue(Child(item, "type"));
                        if (type is "image" or "photo" or "thumbnail")
                            continue;
                        AddApiCandidate(candidates, StringValue(Child(item, "url")),
                            type == "gif" ? "video/mp4" : "video/mp4", null,
                            IntValue(Child(item, "width")), IntValue(Child(item, "height")), "vxtwitter");
                    }

                if (Child(obj, "mediaURLs") is JArray mediaUrls)
                    foreach (var url in mediaUrls)
                        AddApiCandidate(candidates, StringValue(url), null, null, null, null, "vxtwitter");
                return candidates.Count > addedBefore;
            });

        if (!found)
        {
            var htmlUrls = new List<string>
            {
                $"https://platform.twitter.com/embed/Tweet.html?id={tweetId}",
                inputUrl
            };
            foreach (var htmlUrl in htmlUrls)
            {
                var html = await TryGetStringAsync(htmlUrl, MaxHtmlBytes, "text/html,application/xhtml+xml,*/*;q=0.8", ct);
                if (html == null)
                    continue;
                var extraction = ExtractHtml(html, VideoId.ToUri(htmlUrl) ?? uri);
                title ??= extraction.Title;
                author ??= extraction.Author;
                duration ??= extraction.Duration;
                candidates.AddRange(extraction.Candidates);
                if (candidates.Any(IsMuxedMp4))
                    break;
            }
        }

        var unique = candidates
            .GroupBy(candidate => candidate.Url, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        var muxed = unique
            .Where(IsMuxedMp4)
            .OrderByDescending(candidate => candidate.TbrBps ?? 0)
            .ThenByDescending(candidate => (candidate.Width ?? 0) * (candidate.Height ?? 0))
            .ThenByDescending(candidate => candidate.Height ?? 0)
            .ToList();
        var selected = muxed.Concat(OrderGeneric(unique.Where(candidate => !IsMuxedMp4(candidate)))).ToList();
        var formats = BuildFormats(selected);
        if (formats.Count == 0)
            return null;

        var headers = CreateMediaHeaders(uri);
        headers["Referer"] = "https://x.com/";
        return CreateMedia(id, title ?? string.Empty, author, duration, false, UrlType.Other, formats,
            VideoId.ToUri(formats[0].Url) ?? uri, headers, cookiesFromStore: true);
    }

    private static bool IsMuxedMp4(MediaCandidate candidate) =>
        candidate.Protocol is not ("m3u8_native" or "http_dash_segments") &&
        candidate.Ext is "mp4" or "m4v" or "mov";

    private static void AddVariantCandidates(List<MediaCandidate> output, JObject obj)
    {
        AddVariantObject(output, obj);
        if (Child(obj, "variants") is JArray variants)
            foreach (var variant in variants.OfType<JObject>())
                AddVariantObject(output, variant);
    }

    private static void AddVariantObject(List<MediaCandidate> output, JObject variant)
    {
        var url = StringValue(Child(variant, "url")) ?? StringValue(Child(variant, "src")) ??
                  StringValue(Child(variant, "content_url"));
        if (string.IsNullOrWhiteSpace(url))
            return;
        var contentType = StringValue(Child(variant, "content_type")) ?? StringValue(Child(variant, "type"));
        var bitrate = NumberValue(Child(variant, "bitrate")) ?? NumberValue(Child(variant, "bit_rate"));
        AddApiCandidate(output, url, contentType, bitrate, IntValue(Child(variant, "width")),
            IntValue(Child(variant, "height")), "twitter");
    }

    private static void CollectVariantArrays(JToken token, List<MediaCandidate> output)
    {
        if (token is JObject obj)
        {
            if (Child(obj, "variants") is JArray variants)
                foreach (var variant in variants.OfType<JObject>())
                    AddVariantObject(output, variant);
            foreach (var property in obj.Properties())
                CollectVariantArrays(property.Value, output);
        }
        else if (token is JArray array)
        {
            foreach (var child in array)
                CollectVariantArrays(child, output);
        }
    }

    private static void AddApiCandidate(List<MediaCandidate> output, string? rawUrl, string? contentType,
        double? bitrate, int? width, int? height, string? note)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !ProcessArgs.TryCanonicalizeUrl(rawUrl, out var canonical) ||
            !Uri.TryCreate(canonical, UriKind.Absolute, out var uri) || !IsHttpUri(uri))
            return;

        var type = (contentType ?? string.Empty).ToLowerInvariant();
        if (type.StartsWith("image/", StringComparison.Ordinal))
            return;

        var pathExt = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (type.Contains("mpegurl", StringComparison.Ordinal) || pathExt == ".m3u8")
        {
            output.Add(new MediaCandidate(canonical, "mp4", "m3u8_native", width, height, bitrate, null, note));
            return;
        }

        if (pathExt == ".mpd" || type.Contains("dash+xml", StringComparison.Ordinal))
        {
            output.Add(new MediaCandidate(canonical, "mp4", "http_dash_segments", width, height, bitrate, null, note));
            return;
        }

        var ext = MediaExtensionFromPath(uri.AbsolutePath);
        if (ext.Length == 0)
        {
            if (!type.StartsWith("video/", StringComparison.Ordinal) && !type.StartsWith("audio/", StringComparison.Ordinal) &&
                note is not ("fxtwitter" or "twitter" or "vxtwitter"))
                return;
            ext = "mp4";
        }

        output.Add(new MediaCandidate(canonical, ext, ProtocolFor(uri), width, height, bitrate, null, note));
    }

    private static IEnumerable<JToken> FindObjects(JToken? token, string propertyName)
    {
        if (token is null)
            yield break;
        if (token is JObject obj)
        {
            if (Child(obj, propertyName) is { } found)
                yield return found;
            foreach (var property in obj.Properties())
            foreach (var child in FindObjects(property.Value, propertyName))
                yield return child;
        }
        else if (token is JArray array)
        {
            foreach (var item in array)
            foreach (var child in FindObjects(item, propertyName))
                yield return child;
        }
    }

    private async Task<string?> TryGetStringAsync(string url, int maxBytes, string accept, CancellationToken ct)
    {
        if (!ProcessArgs.TryCanonicalizeUrl(url, out var canonical) ||
            !Uri.TryCreate(canonical, UriKind.Absolute, out var uri) || !IsHttpUri(uri))
            return null;
        try
        {
            using var response = await SendWithRedirectsAsync(HttpMethod.Get, uri, accept, ct);
            if (response == null || !response.Message.IsSuccessStatusCode)
                return null;
            await using var stream = await response.Message.Content.ReadAsStreamAsync(ct);
            return await ReadBoundedTextAsync(stream, maxBytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Failed to fetch {Url}", url);
            return null;
        }
    }

    private async Task<SafeResponse?> SendWithRedirectsAsync(HttpMethod method, Uri uri, string? accept,
        CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(method, current);
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            if (!string.IsNullOrEmpty(accept))
                request.Headers.TryAddWithoutValidation("Accept", accept);
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            if (_cookies != null)
            {
                var cookie = _cookies.GetCookieHeader(current);
                if (!string.IsNullOrEmpty(cookie))
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308))
                return new SafeResponse(response, current);

            var location = response.Headers.Location;
            if (location == null)
                return new SafeResponse(response, current);

            var resolved = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (!TryResolveSafeRedirect(resolved, out var next))
            {
                Log.Warning("Ignoring unsafe redirect target from {Url}", current);
                response.Dispose();
                return null;
            }

            response.Dispose();
            current = next;
        }

        Log.Warning("Too many redirects while resolving {Url}", uri);
        return null;
    }

    private static bool TryResolveSafeRedirect(Uri resolved, out Uri next)
    {
        next = null!;
        if (!ProcessArgs.TryCanonicalizeUrl(resolved.OriginalString, out var canonical))
            return false;
        if (!Uri.TryCreate(canonical, UriKind.Absolute, out var candidate) || !IsHttpUri(candidate) ||
            !string.IsNullOrEmpty(candidate.UserInfo))
            return false;
        next = candidate;
        return true;
    }

    private static Task<string> ReadTextAsync(byte[] head, int headLength, Stream stream, int maxBytes,
        CancellationToken ct) =>
        ReadBoundedTextAsync(stream, maxBytes, ct, head, headLength);

    private static async Task<string> ReadBoundedTextAsync(Stream stream, int maxBytes, CancellationToken ct,
        byte[]? head = null, int headLength = 0)
    {
        using var buffer = new MemoryStream(Math.Min(maxBytes, 81920));
        if (head is not null && headLength > 0)
            buffer.Write(head, 0, headLength);
        var chunk = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            var total = headLength;
            while (total < maxBytes)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxBytes - total)), ct);
                if (read == 0)
                    break;
                buffer.Write(chunk, 0, read);
                total += read;
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static HtmlExtraction ExtractHtml(string html, Uri baseUri)
    {
        var candidates = new List<MediaCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? title = null;
        string? author = null;
        double? duration = null;
        int? width = null;
        int? height = null;
        string? videoType = null;

        void Add(string? rawUrl, string note, bool allowUnknownExtension = false)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
                return;
            var trimmed = WebUtility.HtmlDecode(rawUrl.Trim());
            if (trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith('#'))
                return;
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
                trimmed = $"{baseUri.Scheme}:{trimmed}";
            if (!Uri.TryCreate(baseUri, trimmed, out var resolved))
                return;
            if (!ProcessArgs.TryCanonicalizeUrl(resolved.OriginalString, out var canonical) ||
                !Uri.TryCreate(canonical, UriKind.Absolute, out var uri) || !IsHttpUri(uri))
                return;
            if (!seen.Add(canonical))
                return;

            var pathExt = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (pathExt == ".m3u8" ||
                pathExt != ".mpd" && (videoType?.Contains("mpegurl", StringComparison.Ordinal) ?? false))
            {
                candidates.Add(new MediaCandidate(canonical, "mp4", "m3u8_native", width, height, null, null, note));
                return;
            }

            if (pathExt == ".mpd" || (videoType?.Contains("dash", StringComparison.Ordinal) ?? false))
            {
                candidates.Add(new MediaCandidate(canonical, "mp4", "http_dash_segments", width, height, null, null, note));
                return;
            }

            var ext = MediaExtensionFromPath(uri.AbsolutePath);
            if (ext.Length == 0)
            {
                var typeExt = ExtensionFromContentType(videoType);
                if (allowUnknownExtension || typeExt.Length > 0)
                    ext = typeExt.Length > 0 ? typeExt : "mp4";
                else
                    return;
            }

            candidates.Add(new MediaCandidate(canonical, ext, ProtocolFor(uri), width, height, null, null, note));
        }

        foreach (Match metaMatch in MetaTagRegex().Matches(html))
        {
            var attrs = ParseAttributes(metaMatch.Value);
            var content = attrs.GetValueOrDefault("content");
            if (string.IsNullOrWhiteSpace(content))
                continue;
            var key = (attrs.GetValueOrDefault("property") ?? attrs.GetValueOrDefault("name") ?? string.Empty)
                .ToLowerInvariant();
            var itemprop = attrs.GetValueOrDefault("itemprop")?.ToLowerInvariant();

            if (key is "og:title" or "twitter:title" || itemprop == "name")
                title ??= content;
            else if (key is "author" or "twitter:creator" or "article:author" || itemprop == "author")
                author ??= content;
            else if (key is "og:video:width" or "twitter:player:width")
                width ??= ParseInt(content);
            else if (key is "og:video:height" or "twitter:player:height")
                height ??= ParseInt(content);
            else if (key is "og:video:type")
                videoType = content.ToLowerInvariant();
            else if (key is "og:video:duration" or "video:duration")
                duration ??= ParseDouble(content);
            else if (key is "og:video" or "og:video:url" or "og:video:secure_url" or "twitter:player:stream" ||
                     key.StartsWith("og:video:", StringComparison.Ordinal) &&
                     key is not ("og:video:width" or "og:video:height" or "og:video:type" or "og:video:duration") ||
                     itemprop == "contenturl")
                Add(content, "meta", allowUnknownExtension: true);
        }

        var titleMatch = TitleRegex().Match(html);
        if (title != null || titleMatch.Success)
            title ??= WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim();

        foreach (Match tag in VideoTagRegex().Matches(html))
        {
            var attrs = ParseAttributes(tag.Value);
            Add(attrs.GetValueOrDefault("src"), "video", allowUnknownExtension: true);
            Add(attrs.GetValueOrDefault("data-src"), "video", allowUnknownExtension: true);
        }

        foreach (Match script in JsonLdRegex().Matches(html))
        {
            try
            {
                var token = JToken.Parse(WebUtility.HtmlDecode(script.Groups[1].Value));
                CollectJsonLdContentUrls(token, url => Add(url, "jsonld", allowUnknownExtension: true));
            }
            catch (JsonException)
            {
                // Ignore malformed structured data.
            }
        }

        var normalized = NormalizeEmbeddedHtml(html);
        foreach (Match match in EmbeddedAbsoluteUrlRegex().Matches(normalized))
            Add(match.Value, "script");
        foreach (Match match in EmbeddedQuotedUrlRegex().Matches(normalized))
            Add(match.Groups[1].Value, "script");

        return new HtmlExtraction(candidates, title, author, duration);
    }

    private static string NormalizeEmbeddedHtml(string html)
    {
        if (!html.Contains('\\')) return html;

        StringBuilder? builder = null;
        var copyFrom = 0;
        for (var i = 0; i < html.Length; i++)
        {
            if (html[i] != '\\') continue;
            var span = html.AsSpan(i);
            char? replacement = null;
            var length = 0;
            if (span.StartsWith("\\/", StringComparison.Ordinal))
            {
                replacement = '/';
                length = 2;
            }
            else if (span.Length >= 6)
            {
                var token = span[..6];
                if (token.Equals("\\u002F", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = '/';
                    length = 6;
                }
                else if (token.Equals("\\u0026", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = '&';
                    length = 6;
                }
                else if (token.Equals("\\u003A", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = ':';
                    length = 6;
                }
                else if (token.Equals("\\u003D", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = '=';
                    length = 6;
                }
                else if (token.Equals("\\u003F", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = '?';
                    length = 6;
                }
            }

            if (replacement is null) continue;
            builder ??= new StringBuilder(html.Length);
            builder.Append(html, copyFrom, i - copyFrom);
            builder.Append(replacement.Value);
            i += length - 1;
            copyFrom = i + 1;
        }

        if (builder is null) return html;
        builder.Append(html, copyFrom, html.Length - copyFrom);
        return builder.ToString();
    }

    private static void CollectJsonLdContentUrls(JToken token, Action<string?> add)
    {
        if (token is JObject obj)
        {
            foreach (var property in obj.Properties())
            {
                if (property.Name.Equals("contentUrl", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value is JArray array)
                        foreach (var item in array)
                            add(StringValue(item));
                    else
                        add(StringValue(property.Value));
                }
                else
                {
                    CollectJsonLdContentUrls(property.Value, add);
                }
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in array)
                CollectJsonLdContentUrls(item, add);
        }
    }

    private static Dictionary<string, string> ParseAttributes(string tag)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex().Matches(tag))
        {
            var name = match.Groups[1].Value;
            var value = match.Groups[2].Success ? match.Groups[2].Value :
                match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value;
            result[name] = value;
        }

        return result;
    }

    private static bool TryClassifyMediaExtension(string mediaType, string pathExtension, ReadOnlySpan<byte> head,
        out string ext)
    {
        ext = string.Empty;
        if (mediaType.StartsWith("video/", StringComparison.Ordinal) ||
            mediaType.StartsWith("audio/", StringComparison.Ordinal))
        {
            ext = ExtensionFromContentType(mediaType);
            if (ext.Length > 0)
                return true;
        }

        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            ext = pathExtension is ".mov" or ".m4a" ? pathExtension[1..] : "mp4";
            return true;
        }

        if (head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
        {
            ext = pathExtension == ".webm" ? "webm" : "mkv";
            return true;
        }

        if (head.Length > 0 && head[0] == 0x47 && (head.Length < 189 || head[188] == 0x47))
        {
            ext = "ts";
            return true;
        }

        if (head.Length >= 4 && head.Slice(0, 4).SequenceEqual("OggS"u8))
        {
            ext = "ogg";
            return true;
        }

        if (head.Length >= 3 && head[0] == 0x49 && head[1] == 0x44 && head[2] == 0x33)
        {
            ext = "mp3";
            return true;
        }

        var fromPath = MediaExtensionFromPath("x" + pathExtension);
        if (fromPath.Length > 0 && (mediaType is "" or "application/octet-stream" or "binary/octet-stream") &&
            !LooksLikeText(head))
        {
            ext = fromPath;
            return true;
        }

        return false;
    }

    private static string ExtensionFromContentType(string? mediaType)
    {
        if (string.IsNullOrEmpty(mediaType))
            return string.Empty;
        var type = mediaType.ToLowerInvariant();
        if (type.Contains("mpegurl", StringComparison.Ordinal)) return "mp4";
        if (type.Contains("mp4", StringComparison.Ordinal)) return "mp4";
        if (type.Contains("webm", StringComparison.Ordinal)) return "webm";
        if (type.Contains("matroska", StringComparison.Ordinal)) return "mkv";
        if (type.Contains("quicktime", StringComparison.Ordinal)) return "mov";
        if (type.Contains("mp2t", StringComparison.Ordinal) || type.Contains("mpegts", StringComparison.Ordinal)) return "ts";
        if (type.Contains("mpeg", StringComparison.Ordinal) || type.Contains("mp3", StringComparison.Ordinal)) return "mp3";
        if (type.Contains("aac", StringComparison.Ordinal)) return "aac";
        if (type.Contains("ogg", StringComparison.Ordinal)) return "ogg";
        if (type.Contains("opus", StringComparison.Ordinal)) return "opus";
        if (type.Contains("wav", StringComparison.Ordinal)) return "wav";
        return string.Empty;
    }

    private static string MediaExtensionFromPath(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Length == 0) return string.Empty;
        return extension[1..].ToLowerInvariant() switch
        {
            "mp4" => "mp4",
            "m4v" => "m4v",
            "webm" => "webm",
            "mkv" => "mkv",
            "mov" => "mov",
            "ts" => "ts",
            "m4a" => "m4a",
            "mp3" => "mp3",
            "ogg" => "ogg",
            "opus" => "opus",
            "aac" => "aac",
            "wav" => "wav",
            _ => string.Empty
        };
    }

    private static bool LooksLikeHtml(string trimmed) =>
        trimmed.StartsWith('<') && (trimmed.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                                    trimmed.Contains("<!doctype", StringComparison.OrdinalIgnoreCase) ||
                                    trimmed.Contains("<head", StringComparison.OrdinalIgnoreCase) ||
                                    trimmed.Contains("<body", StringComparison.OrdinalIgnoreCase) ||
                                    trimmed.Contains("<meta", StringComparison.OrdinalIgnoreCase) ||
                                    trimmed.Contains("<video", StringComparison.OrdinalIgnoreCase) ||
                                    trimmed.Contains("<script", StringComparison.OrdinalIgnoreCase)) ||
        trimmed.Contains("<html", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeXml(string trimmed) => trimmed.StartsWith('<');

    private static bool LooksLikeHlsMarker(string trimmed) => trimmed.StartsWith("#", StringComparison.Ordinal);

    private static bool LooksLikeText(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return true;
        var text = 0;
        foreach (var b in data)
        {
            if (b == 0)
                return false;
            if (b is >= 0x20 and < 0x7F || b is (byte)'\r' or (byte)'\n' or (byte)'\t')
                text++;
        }

        return text * 10 > data.Length * 8;
    }

    private static bool IsHttpUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    private static string ProtocolFor(Uri uri) => uri.Scheme == Uri.UriSchemeHttps ? "https" : "http";

    private static JToken? Child(JToken? token, string name) =>
        token is JObject obj ? obj.GetValue(name, StringComparison.OrdinalIgnoreCase) : null;

    private static string? StringValue(JToken? token) => token switch
    {
        null => null,
        JValue { Value: string value } => value,
        JValue { Value: not null } => token.ToString(),
        _ => null
    };

    private static double? NumberValue(JToken? token)
    {
        if (token is not JValue value)
            return null;
        return value.Type switch
        {
            JTokenType.Integer => Convert.ToDouble(value.Value),
            JTokenType.Float => Convert.ToDouble(value.Value),
            JTokenType.String when double.TryParse((string?)value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static int? IntValue(JToken? token) => NumberValue(token) is { } number ? (int)Math.Round(number) : null;

    private static int? ParseInt(string? value) => int.TryParse(value, out var parsed) ? parsed : null;

    private static double? ParseDouble(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    private sealed record MediaCandidate(
        string Url,
        string Ext,
        string Protocol,
        int? Width,
        int? Height,
        double? TbrBps,
        long? Filesize,
        string? Note);

    private sealed record HtmlExtraction(
        List<MediaCandidate> Candidates,
        string? Title,
        string? Author,
        double? Duration);

    private sealed record SafeResponse(HttpResponseMessage Message, Uri FinalUri) : IDisposable
    {
        public void Dispose() => Message.Dispose();
    }

    [GeneratedRegex(@"/status(?:es)?/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TweetIdRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex(@"<(?:video|source)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VideoTagRegex();

    [GeneratedRegex(@"<script\b[^>]*\btype\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex JsonLdRegex();

    [GeneratedRegex(@"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"(?:https?:)?//[^\s""'<>()\\]+?\.(?:mp4|m4v|webm|mov|m3u8|mpd)(?:\?[^\s""'<>()\\]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EmbeddedAbsoluteUrlRegex();

    [GeneratedRegex(@"[""']((?:https?:)?(?://|/|\./|\.\./)?[^""'\\\s<>()]+?\.(?:mp4|m4v|webm|mov|m3u8|mpd)(?:\?[^""'\\\s<>()]*)?)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EmbeddedQuotedUrlRegex();
}
