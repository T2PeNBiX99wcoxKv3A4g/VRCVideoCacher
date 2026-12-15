using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services.YouTube;

public sealed class YouTubeClient(
    HttpClient http,
    IYouTubeCookieProvider? cookies = null,
    IYouTubePotProvider? pot = null,
    IYouTubeJsSolver? jsSolver = null,
    ILogger? log = null,
    YouTubeClientProfile? primary = null,
    YouTubeClientProfile? fallback = null)
{
    private const string DefaultInnertubeKey = "AIzaSyAO_FJ2SlqU8Q4STEHLGCilw_Y9_11qcW8";
    private const string DefaultBrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly IYouTubeCookieProvider _cookies = cookies ?? NullYouTubeCookieProvider.Instance;
    private readonly IYouTubePotProvider? _pot = pot;
    private readonly IYouTubeJsSolver? _jsSolver = jsSolver;
    private readonly ILogger? _log = log;
    private readonly YouTubeClientProfile _primary = primary ?? YouTubeClientProfile.Web;
    private readonly YouTubeClientProfile? _fallback = fallback ?? YouTubeClientProfile.AndroidVr;
    private const int NoSignatureTimestamp = -1;

    private readonly ConcurrentDictionary<string, string> _challengeCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _playerJsCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _playerJsGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _signatureTimestampCache = new(StringComparer.Ordinal);
    private static readonly Regex SignatureTimestampRegex =
        new(@"(?:signatureTimestamp|sts)\s*:\s*(\d{5,8})", RegexOptions.Compiled);

    public static async Task<YouTubeClient> CreateDefaultAsync(bool usePotProvider = true, bool useCookies = true,
        CancellationToken ct = default, YouTubeClientProfile? primary = null, YouTubeClientProfile? fallback = null)
    {
        var runtimeInfo = await JsRuntimeLocator.GetRequiredAsync(JsRuntimeLocator.CreateDefault(), ct);
        var httpClient = HttpUtil.HttpClient;
        IYouTubeCookieProvider cookies = useCookies
            ? new CookieStoreCookieProvider(Program.Cookies)
            : NullYouTubeCookieProvider.Instance;
        if (primary is null)
        {
            // Mirror the browser client choice: authenticated sessions use tv_downgraded (direct HTTPS
            // formats, no GVS PO token), anonymous sessions fall back to web + android_vr.
            var cookieHeader = await cookies.GetCookieHeaderAsync(new Uri("https://www.youtube.com"), ct);
            var hasCookies = !string.IsNullOrEmpty(cookieHeader);
            primary = hasCookies ? YouTubeClientProfile.TvDowngraded : YouTubeClientProfile.Web;
            fallback ??= hasCookies ? YouTubeClientProfile.Web : YouTubeClientProfile.AndroidVr;
        }

        IYouTubePotProvider pot = usePotProvider
            ? new BgUtilHttpPotProvider(httpClient, BgUtilPotProvider.BaseUrl,
                Program.Logger.ForContext<BgUtilHttpPotProvider>())
            : NullYouTubePotProvider.Instance;
        IJsRuntime runtime = runtimeInfo.Kind == JsRuntimeKind.Embedded
            ? new JintJsRuntime()
            : new ProcessJsRuntime(runtimeInfo);
        return new(httpClient, cookies, pot, new YouTubeJsChallengeSolver(runtime),
            Program.Logger.ForContext<YouTubeClient>(), primary, fallback);
    }

    public async Task<YouTubeMedia> GetMediaAsync(string videoUrlOrId, CancellationToken ct = default)
    {
        var videoId = YouTubeUrl.GetRequiredVideoId(videoUrlOrId);
        YouTubeMedia? primaryMedia = null;
        Exception? primaryError = null;
        try
        {
            primaryMedia = await ExtractWithProfileAsync(videoId, _primary, ct);
            if (primaryMedia.Playability.Kind == YouTubePlayabilityKind.Ok && primaryMedia.Formats.Count > 0)
                return primaryMedia;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            primaryError = ex;
        }

        if (_fallback is not null && _fallback.Name != _primary.Name)
        {
            try
            {
                var fallbackMedia = await ExtractWithProfileAsync(videoId, _fallback, ct);
                if (fallbackMedia.Playability.Kind == YouTubePlayabilityKind.Ok && fallbackMedia.Formats.Count > 0)
                    return fallbackMedia;
                if (primaryMedia?.Playability is { IsError: true } primaryPlayability)
                    throw new YouTubePlayabilityException(videoId, primaryPlayability);
                if (fallbackMedia.Playability.IsError)
                    throw new YouTubePlayabilityException(videoId, fallbackMedia.Playability);
                return fallbackMedia;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (YouTubePlayabilityException)
            {
                throw;
            }
            catch (Exception) when (primaryMedia is not null)
            {
                if (primaryMedia.Playability.IsError)
                    throw new YouTubePlayabilityException(videoId, primaryMedia.Playability);
                return primaryMedia;
            }
        }

        if (primaryMedia is not null)
        {
            if (primaryMedia.Playability.IsError)
                throw new YouTubePlayabilityException(videoId, primaryMedia.Playability);
            return primaryMedia;
        }

        throw primaryError is not null
            ? new YouTubeExtractionException($"YouTube extraction failed for {videoId}: {primaryError.Message}")
            : new YouTubeExtractionException($"YouTube extraction returned no data for {videoId}");
    }

    public async Task<JObject> GetExtractorJsonAsync(string videoUrlOrId, CancellationToken ct = default) =>
        (await GetMediaAsync(videoUrlOrId, ct)).ToExtractorJson();

    public async Task<YouTubeMetadata> GetMetadataAsync(string videoUrlOrId, CancellationToken ct = default)
    {
        var media = await GetMediaAsync(videoUrlOrId, ct);
        return new(media.Id, media.Title, media.Author, media.Duration, media.IsLive, media.LiveStatus);
    }

    public async Task<string?> SelectStreamUrlAsync(string videoUrlOrId, string selector,
        CancellationToken ct = default)
    {
        var media = await GetMediaAsync(videoUrlOrId, ct);
        return await SelectStreamUrlAsync(media, selector, ct);
    }

    public Task<string?> SelectStreamUrlAsync(YouTubeMedia media, string selector,
        CancellationToken ct = default) =>
        SelectStreamUrlCoreAsync(media, selector, null, ct);

    private async Task<string?> SelectStreamUrlCoreAsync(YouTubeMedia media, string selector,
        HlsPlaylistCache? hlsCache, CancellationToken ct)
    {
        var format = YouTubeFormatSelector.Select(media.Formats, selector);
        if (!string.IsNullOrEmpty(format?.Url))
            return format.Url;
        if (string.IsNullOrEmpty(media.HlsManifestUrl))
            return null;

        IReadOnlyList<YouTubeFormat>? hlsFormats = hlsCache is { Loaded: true } ? hlsCache.Formats : null;
        if (hlsFormats is null)
        {
            try
            {
                var playlist = await http.GetStringAsync(media.HlsManifestUrl, ct);
                hlsFormats = YouTubeHlsParser.ParseMasterPlaylist(media.HlsManifestUrl, playlist, media.PoToken);
                if (hlsCache is not null)
                {
                    hlsCache.Formats = hlsFormats;
                    hlsCache.Loaded = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                _log?.Debug(ex, "Failed to read HLS master playlist for {VideoId}", media.Id);
                return null;
            }
        }

        return YouTubeFormatSelector.Select(hlsFormats, selector)?.Url;
    }

    private sealed class HlsPlaylistCache
    {
        public bool Loaded { get; set; }
        public IReadOnlyList<YouTubeFormat>? Formats { get; set; }
    }

    public async Task<(string Url, bool Success)> GetLegacyStreamUrlAsync(string videoUrlOrId, bool avPro,
        int maxHeight, bool allowAv1 = true, bool allowVp9 = true, string? dubLanguage = null,
        CancellationToken ct = default)
    {
        var media = await GetMediaAsync(videoUrlOrId, ct);
        var selector = avPro
            ? YouTubeFormatSelector.BuildAvProSelector(Math.Min(maxHeight, 1080), allowAv1, allowVp9, dubLanguage)
            : YouTubeFormatSelector.BuildUnitySelector(Math.Clamp(maxHeight, 360, 1080));
        var hlsCache = new HlsPlaylistCache();
        var url = await SelectStreamUrlCoreAsync(media, selector, hlsCache, ct);
        if (url is null && avPro)
            url = await SelectStreamUrlCoreAsync(media,
                YouTubeFormatSelector.BuildUnitySelector(Math.Clamp(maxHeight, 360, 1080)), hlsCache, ct);
        return (url ?? string.Empty, url is not null);
    }

    private async Task<YouTubeMedia> ExtractWithProfileAsync(string videoId, YouTubeClientProfile profile,
        CancellationToken ct)
    {
        var watchUri = new Uri($"https://www.youtube.com/watch?v={videoId}");
        var cookieHeader = await _cookies.GetCookieHeaderAsync(watchUri, ct);
        YouTubeWatchPage? page = null;
        if (profile.FetchWatchPage)
            page = await TryFetchWatchPageAsync(watchUri, cookieHeader, ct);

        var visitorData = page?.VisitorData ?? ExtractVisitorData(page?.InitialPlayerResponse);
        // The html5_generate_content_po_token experiment binds the GVS PO token to the video ID and
        // overrides session binding. Otherwise logged-in sessions bind to the account dataSyncId, and
        // anonymous sessions to visitorData; a mismatched binding is rejected with ATTESTATION_REQUIRED.
        var contentBinding = page is { GvsPoTokenBoundToVideoId: true }
            ? videoId
            : page is { LoggedIn: true, DataSyncId: { Length: > 0 } dataSyncId }
                ? dataSyncId
                : visitorData;
        var clientVersion = profile.UsePageClientVersion && page?.ClientVersion is { Length: > 0 } pageVersion
            ? pageVersion
            : profile.ClientVersion;
        var effectiveProfile = profile.WithClientVersion(clientVersion);
        var signatureTimestamp = page?.SignatureTimestamp ?? await TryGetSignatureTimestampAsync(page?.PlayerUrl, ct);

        // The web client's player request needs the GVS PO token up front — without it YouTube answers
        // the player call with UNPLAYABLE "The page needs to be reloaded."
        YouTubePotResult? potResult = null;
        var potAttempted = false;
        if (effectiveProfile.UsePot && _pot is not null && !string.IsNullOrEmpty(contentBinding))
        {
            potAttempted = true;
            potResult = await _pot.GetPoTokenAsync(
                new(contentBinding, videoId, effectiveProfile.ClientName,
                    effectiveProfile.ClientVersion, visitorData), ct);
        }

        var playerResponse = page?.InitialPlayerResponse is not null
            ? await RequestPlayerAsync(videoId, effectiveProfile, visitorData, page.ApiKey, cookieHeader, watchUri,
                  potResult?.PoToken, page, signatureTimestamp, ct)
              ?? page.InitialPlayerResponse
            : await RequestPlayerAsync(videoId, effectiveProfile, visitorData, page?.ApiKey, cookieHeader, watchUri,
                potResult?.PoToken, page, signatureTimestamp, ct);
        if (playerResponse is null)
            throw new YouTubeExtractionException($"No player response returned for {videoId} ({profile.Name})");

        visitorData = ExtractVisitorData(playerResponse) ?? visitorData;
        var playability = YouTubePlayabilityParser.Parse(playerResponse);
        if (playability.Kind != YouTubePlayabilityKind.Ok && page?.InitialPlayerResponse is not null &&
            !ReferenceEquals(playerResponse, page.InitialPlayerResponse))
        {
            // The watch page already carried a usable player response; a failed player call must not
            // hide it (some client/context combinations answer UNPLAYABLE while the page response is fine).
            var pagePlayability = YouTubePlayabilityParser.Parse(page.InitialPlayerResponse);
            if (pagePlayability.Kind == YouTubePlayabilityKind.Ok)
            {
                playerResponse = page.InitialPlayerResponse;
                playability = pagePlayability;
                visitorData = ExtractVisitorData(playerResponse) ?? visitorData;
            }
        }

        var poToken = potResult?.PoToken;
        var nSolutions = new Dictionary<string, string>(StringComparer.Ordinal);
        var sigSolutions = new Dictionary<string, string>(StringComparer.Ordinal);

        if (playability.Kind == YouTubePlayabilityKind.Ok)
        {
            if (!potAttempted && poToken is null && profile.UsePot && _pot is not null &&
                !string.IsNullOrEmpty(contentBinding))
            {
                potResult = await _pot.GetPoTokenAsync(
                    new(contentBinding, videoId, effectiveProfile.ClientName,
                        effectiveProfile.ClientVersion, visitorData), ct);
                poToken = potResult?.PoToken;
            }

            var challenges = YouTubeChallengeCollector.Collect(playerResponse);
            if (challenges.NChallenges.Count > 0 || challenges.SignatureLengths.Count > 0)
                (nSolutions, sigSolutions) = await SolveChallengesAsync(page?.PlayerUrl, challenges, ct);
        }

        return YouTubeMediaParser.Parse(videoId, playerResponse, new()
        {
            Profile = effectiveProfile,
            PlayerUrl = page?.PlayerUrl,
            VisitorData = visitorData,
            PoToken = poToken,
            IncludeSabr = effectiveProfile.SupportsSabr,
            NSolutions = nSolutions,
            SigSolutions = sigSolutions
        });
    }

    private async Task<YouTubeWatchPage?> TryFetchWatchPageAsync(Uri watchUri, string? cookieHeader,
        CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, watchUri);
            // The watch page is always fetched as the browser web client; the profile only decides
            // which innertube client the player call uses.
            request.Headers.TryAddWithoutValidation("User-Agent", DefaultBrowserUserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            if (!string.IsNullOrEmpty(cookieHeader))
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            var html = await response.Content.ReadAsStringAsync(ct);
            return YouTubeWatchPage.Parse(html);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Debug(ex, "Failed to read YouTube watch page {Url}", watchUri);
            return null;
        }
    }

    private async Task<JObject?> RequestPlayerAsync(string videoId, YouTubeClientProfile profile,
        string? visitorData, string? apiKey, string? cookieHeader, Uri watchUri, string? poToken, YouTubeWatchPage? page,
        int? signatureTimestamp, CancellationToken ct)
    {
        try
        {
            var clientContext = profile.CreateClientContext(visitorData);
            var contentPlaybackContext = new JObject
            {
                ["html5Preference"] = "HTML5_PREF_WANTS"
            };
            if (signatureTimestamp is { } sts)
                contentPlaybackContext["signatureTimestamp"] = sts;
            var body = new JObject
            {
                ["context"] = new JObject { ["client"] = clientContext },
                ["videoId"] = videoId,
                ["contentCheckOk"] = true,
                ["racyCheckOk"] = true,
                ["playbackContext"] = new JObject
                {
                    ["contentPlaybackContext"] = contentPlaybackContext
                }
            };
            if (!string.IsNullOrEmpty(poToken))
                body["serviceIntegrityDimensions"] = new JObject { ["poToken"] = poToken };
            var key = string.IsNullOrWhiteSpace(apiKey) ? DefaultInnertubeKey : apiKey;
            var url = $"https://www.youtube.com/youtubei/v1/player?key={Uri.EscapeDataString(key)}&prettyPrint=false";
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json")
            };
            ApplyHeaders(request, profile, cookieHeader, watchUri, isApiRequest: true);
            ApplyApiAuthHeaders(request, cookieHeader, page);
            if (!string.IsNullOrEmpty(visitorData))
                request.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", visitorData);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _log?.Debug("Innertube player returned {Status} for {VideoId} ({Client})",
                    (int)response.StatusCode, videoId, profile.Name);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            try
            {
                return JObject.Parse(json);
            }
            catch (JsonException ex)
            {
                _log?.Debug(ex, "Invalid innertube player JSON for {VideoId}", videoId);
                return null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Debug(ex, "Innertube player request failed for {VideoId} ({Client})", videoId, profile.Name);
            return null;
        }
    }

    private async Task<(Dictionary<string, string> N, Dictionary<string, string> Sig)> SolveChallengesAsync(
        string? playerUrl, YouTubeChallengeSet challenges, CancellationToken ct)
    {
        var nSolutions = new Dictionary<string, string>(StringComparer.Ordinal);
        var sigSolutions = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(playerUrl))
            return (nSolutions, sigSolutions);

        var missingN = new List<string>();
        foreach (var challenge in challenges.NChallenges)
        {
            if (_challengeCache.TryGetValue(CacheKey(playerUrl, "n", challenge), out var solved))
                nSolutions[challenge] = solved;
            else
                missingN.Add(challenge);
        }

        var sigChallenges = challenges.SignatureLengths
            .Select(YouTubeUrlHelpers.BuildSignatureChallenge).ToList();
        var missingSig = new List<string>();
        foreach (var challenge in sigChallenges)
        {
            if (_challengeCache.TryGetValue(CacheKey(playerUrl, "sig", challenge), out var solved))
                sigSolutions[challenge] = solved;
            else
                missingSig.Add(challenge);
        }

        if (missingN.Count == 0 && missingSig.Count == 0)
            return (nSolutions, sigSolutions);
        if (_jsSolver is null)
            return (nSolutions, sigSolutions);

        try
        {
            var playerJs = await GetPlayerJsAsync(playerUrl, ct);
            var requests = new List<YouTubeJsRequest>();
            if (missingN.Count > 0)
                requests.Add(new("n", missingN));
            if (missingSig.Count > 0)
                requests.Add(new("sig", missingSig));
            var batch = await _jsSolver.SolveAsync(playerJs, requests, ct);
            if (!batch.Success && batch.Error is { } error)
                _log?.Warning("YouTube JS challenge solver failed (continuing fail-open): {Error}", error);
            for (var i = 0; i < requests.Count && i < batch.Responses.Count; i++)
            {
                var request = requests[i];
                var response = batch.Responses[i];
                if (!response.Success || response.Data is null)
                {
                    if (response.Error is { } responseError)
                        _log?.Debug("YouTube JS challenge request {Type} failed: {Error}",
                            request.Type, responseError);
                    continue;
                }

                foreach (var challenge in request.Challenges)
                {
                    if (!response.Data.TryGetValue(challenge, out var solved) || solved is null)
                        continue;
                    if (request.Type == "sig" && solved.Length != challenge.Length)
                        continue;
                    if (request.Type == "n" && solved.EndsWith(challenge, StringComparison.Ordinal))
                        continue;
                    _challengeCache[CacheKey(playerUrl, request.Type, challenge)] = solved;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "Failed to solve YouTube JS challenges (continuing fail-open)");
        }

        foreach (var challenge in challenges.NChallenges)
            if (_challengeCache.TryGetValue(CacheKey(playerUrl, "n", challenge), out var solved))
                nSolutions[challenge] = solved;
        foreach (var challenge in sigChallenges)
            if (_challengeCache.TryGetValue(CacheKey(playerUrl, "sig", challenge), out var solved))
                sigSolutions[challenge] = solved;
        return (nSolutions, sigSolutions);
    }

    private async Task<string> GetPlayerJsAsync(string playerUrl, CancellationToken ct)
    {
        var resolved = playerUrl.StartsWith("//", StringComparison.Ordinal)
            ? "https:" + playerUrl
            : new Uri(new Uri("https://www.youtube.com"), playerUrl).AbsoluteUri;
        if (_playerJsCache.TryGetValue(resolved, out var cached))
            return cached;

        // Concurrent extractions for the same player share one download instead of each fetching
        // the multi-megabyte player script.
        var gate = _playerJsGates.GetOrAdd(resolved, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_playerJsCache.TryGetValue(resolved, out cached))
                return cached;
            using var response = await http.GetAsync(resolved, ct);
            response.EnsureSuccessStatusCode();
            var js = await response.Content.ReadAsStringAsync(ct);
            _playerJsCache.TryAdd(resolved, js);
            return js;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<int?> TryGetSignatureTimestampAsync(string? playerUrl, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(playerUrl))
            return null;
        if (_signatureTimestampCache.TryGetValue(playerUrl, out var cached))
            return cached == NoSignatureTimestamp ? null : cached;
        try
        {
            var playerJs = await GetPlayerJsAsync(playerUrl, ct);
            var match = SignatureTimestampRegex.Match(playerJs);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var sts))
            {
                _signatureTimestampCache[playerUrl] = NoSignatureTimestamp;
                return null;
            }

            _signatureTimestampCache[playerUrl] = sts;
            return sts;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Debug(ex, "Failed to read YouTube signatureTimestamp from {PlayerUrl}", playerUrl);
            return null;
        }
    }

    /// <summary>
    /// Innertube requests made with account cookies need the <c>SAPISIDHASH</c> family of Authorization
    /// headers plus the account session headers, otherwise authenticated clients answer UNPLAYABLE
    /// "The page needs to be reloaded.".
    /// </summary>
    private static void ApplyApiAuthHeaders(HttpRequestMessage request, string? cookieHeader, YouTubeWatchPage? page)
    {
        if (page?.DelegatedSessionId is { Length: > 0 } delegatedSessionId)
            request.Headers.TryAddWithoutValidation("X-Goog-PageId", delegatedSessionId);
        if (page?.DelegatedSessionId is { Length: > 0 } || page?.SessionIndex is not null)
            request.Headers.TryAddWithoutValidation("X-Goog-AuthUser", (page?.SessionIndex ?? 0).ToString());

        if (BuildSidAuthorization(cookieHeader, page?.UserSessionId) is { } authorization)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
            request.Headers.TryAddWithoutValidation("X-Origin", ApiOrigin);
        }

        if (page?.LoggedIn == true)
            request.Headers.TryAddWithoutValidation("X-Youtube-Bootstrap-Logged-In", "true");
    }

    private static string? BuildSidAuthorization(string? cookieHeader, string? userSessionId)
    {
        var cookies = ParseCookieHeader(cookieHeader);
        if (cookies.Count == 0)
            return null;
        cookies.TryGetValue("SAPISID", out var sapisid);
        if (string.IsNullOrEmpty(sapisid))
            cookies.TryGetValue("__Secure-3PAPISID", out sapisid);
        cookies.TryGetValue("__Secure-1PAPISID", out var p1Sapisid);
        cookies.TryGetValue("__Secure-3PAPISID", out var p3Sapisid);

        var authorizations = new List<string>(3);
        if (!string.IsNullOrEmpty(sapisid))
            authorizations.Add(MakeSidAuthorization("SAPISIDHASH", sapisid, userSessionId));
        if (!string.IsNullOrEmpty(p1Sapisid))
            authorizations.Add(MakeSidAuthorization("SAPISID1PHASH", p1Sapisid, userSessionId));
        if (!string.IsNullOrEmpty(p3Sapisid))
            authorizations.Add(MakeSidAuthorization("SAPISID3PHASH", p3Sapisid, userSessionId));
        return authorizations.Count == 0 ? null : string.Join(' ', authorizations);
    }

    private static string MakeSidAuthorization(string scheme, string sid, string? userSessionId)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var input = string.IsNullOrEmpty(userSessionId)
            ? $"{timestamp} {sid} {ApiOrigin}"
            : $"{userSessionId} {timestamp} {sid} {ApiOrigin}";
        var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(input)));
        return string.IsNullOrEmpty(userSessionId)
            ? $"{scheme} {timestamp}_{hash}"
            : $"{scheme} {timestamp}_{hash}_u";
    }

    private static Dictionary<string, string> ParseCookieHeader(string? cookieHeader)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(cookieHeader))
            return result;
        foreach (var pair in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
                continue;
            result[pair[..separator]] = pair[(separator + 1)..];
        }

        return result;
    }

    private const string ApiOrigin = "https://www.youtube.com";

    private static void ApplyHeaders(HttpRequestMessage request, YouTubeClientProfile profile,
        string? cookieHeader, Uri referer, bool isApiRequest)
    {
        var userAgent = !string.IsNullOrEmpty(profile.UserAgent) ? profile.UserAgent : DefaultBrowserUserAgent;
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        if (!string.IsNullOrEmpty(cookieHeader))
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        if (!isApiRequest)
            return;
        request.Headers.TryAddWithoutValidation("Origin", ApiOrigin);
        request.Headers.TryAddWithoutValidation("Referer", referer.AbsoluteUri);
        request.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", profile.ClientNameId.ToString());
        request.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", profile.ClientVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static string? ExtractVisitorData(JObject? response) =>
        response?["responseContext"]?["visitorData"]?.Value<string>()
        ?? response?["context"]?["client"]?["visitorData"]?.Value<string>();

    private static string CacheKey(string playerUrl, string type, string challenge) =>
        $"{playerUrl}\n{type}\n{challenge}";
}
