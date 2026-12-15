using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Services.YouTube;

namespace VRCVideoCacher.Tests;

public class YouTubeClientTests
{
    [Fact]
    public async Task ExtractsMediaWithCookiesPotAndJsSolver()
    {
        var handler = CreateDefaultHandler();
        var cookies = new FakeCookieProvider();
        var pot = new FakePotProvider();
        var solver = new FakeJsSolver();
        var client = new YouTubeClient(new HttpClient(handler), cookies, pot, solver);

        var media = await client.GetMediaAsync("https://www.youtube.com/watch?v=" + YouTubeTestFixtures.VideoId);

        Assert.Equal(YouTubeTestFixtures.VideoId, media.Id);
        Assert.Equal("Test Video", media.Title);
        Assert.Equal("web", media.ClientName);
        Assert.Equal("POT123", media.PoToken);
        Assert.Equal("/s/player/abc123/player_ias.vflset/en_US/base.js", media.PlayerUrl);

        var format137 = media.Formats.Single(f => f.Protocol == "https" && f.FormatId == "137");
        Assert.Contains("n=SOLVED_adaptiveN_DONE", format137.Url);
        Assert.Contains("pot=POT123", format137.Url);
        var cipher = media.Formats.Single(f => f.Protocol == "https" && f.FormatId == "401");
        Assert.Contains("sig=FEDCBA", cipher.Url);
        Assert.Contains("n=SOLVED_sigN_DONE", cipher.Url);
        Assert.Contains("/n/SOLVED_manifestN_DONE/", media.HlsManifestUrl);

        var watchRequest = Assert.Single(handler.Requests, r => r.Method == "GET" && r.Url.Contains("/watch?v="));
        Assert.Equal("SID=abc; PREF=f1", watchRequest.Headers.GetValueOrDefault("Cookie"));

        var playerRequest = Assert.Single(handler.Requests, r => r.Url.Contains("/youtubei/v1/player"));
        Assert.Contains("key=TEST_API_KEY", playerRequest.Url);
        Assert.Equal("1", playerRequest.Headers.GetValueOrDefault("X-YouTube-Client-Name"));
        Assert.Equal("2.20260101.00.00", playerRequest.Headers.GetValueOrDefault("X-YouTube-Client-Version"));
        Assert.Equal("SID=abc; PREF=f1", playerRequest.Headers.GetValueOrDefault("Cookie"));
        Assert.Equal("https://www.youtube.com", playerRequest.Headers.GetValueOrDefault("Origin"));

        var body = JObject.Parse(playerRequest.Body!);
        Assert.Equal(YouTubeTestFixtures.VideoId, body["videoId"]?.Value<string>());
        Assert.Equal("WEB", body["context"]?["client"]?["clientName"]?.Value<string>());
        Assert.Equal("2.20260101.00.00", body["context"]?["client"]?["clientVersion"]?.Value<string>());
        Assert.Equal(YouTubeTestFixtures.VisitorData, body["context"]?["client"]?["visitorData"]?.Value<string>());

        Assert.Single(pot.Requests);
        Assert.Equal(YouTubeTestFixtures.VisitorData, pot.Requests[0].ContentBinding);
        Assert.Equal("WEB", pot.Requests[0].ClientName);
        Assert.Single(cookies.Requests);
        Assert.Equal("https://www.youtube.com/watch?v=" + YouTubeTestFixtures.VideoId, cookies.Requests[0].ToString());

        Assert.Equal(1, solver.Calls);
        Assert.Equal(YouTubeTestFixtures.PlayerJs, solver.LastPlayerJs);
        var nRequest = Assert.Single(solver.LastRequests, r => r.Type == "n");
        Assert.Contains("adaptiveN", nRequest.Challenges);
        Assert.Contains("sabrN", nRequest.Challenges);
        Assert.Contains("manifestN", nRequest.Challenges);
        Assert.Contains("sigN", nRequest.Challenges);
        var sigRequest = Assert.Single(solver.LastRequests, r => r.Type == "sig");
        Assert.Equal(YouTubeUrlHelpers.BuildSignatureChallenge(6), Assert.Single(sigRequest.Challenges));

        var jsRequest = Assert.Single(handler.Requests, r => r.Url.EndsWith("/base.js", StringComparison.Ordinal));
        Assert.Equal("https://www.youtube.com/s/player/abc123/player_ias.vflset/en_US/base.js", jsRequest.Url);

        var second = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);
        Assert.Equal(1, solver.Calls);
        Assert.Equal(media.Formats.Count, second.Formats.Count);
    }

    [Fact]
    public async Task FallsBackToAndroidVrWhenWebIsBotChecked()
    {
        var handler = new FakeHttpHandler((request, body, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
            {
                var clientName = JObject.Parse(body!)["context"]?["client"]?["clientName"]?.Value<string>();
                return Task.FromResult(clientName == "WEB"
                    ? FakeHttpHandler.Json(YouTubeTestFixtures.BotCheckJson)
                    : FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var solver = new FakeJsSolver();
        var client = new YouTubeClient(new HttpClient(handler), jsSolver: solver);

        var media = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        Assert.Equal("android_vr", media.ClientName);
        Assert.DoesNotContain(media.Formats, f => f.Protocol == "sabr");
        Assert.DoesNotContain(media.Formats, f => f.FormatId == "401");
        Assert.Equal(6, media.Formats.Count);
        Assert.Equal(0, solver.Calls);
        var playerPosts = handler.Requests.Where(r => r.Url.Contains("/youtubei/v1/player")).ToList();
        Assert.Equal(2, playerPosts.Count);
        Assert.Equal("ANDROID_VR", JObject.Parse(playerPosts[1].Body!)["context"]?["client"]?["clientName"]
            ?.Value<string>());
        Assert.Null(media.PoToken);
    }

    [Theory]
    [InlineData(YouTubeTestFixtures.UnavailableJson, YouTubePlayabilityKind.Unavailable)]
    [InlineData(YouTubeTestFixtures.BotCheckJson, YouTubePlayabilityKind.BotCheck)]
    [InlineData(YouTubeTestFixtures.AgeRestrictedJson, YouTubePlayabilityKind.AgeRestricted)]
    [InlineData(YouTubeTestFixtures.LoginRequiredJson, YouTubePlayabilityKind.LoginRequired)]
    [InlineData(YouTubeTestFixtures.GenericErrorJson, YouTubePlayabilityKind.Error)]
    public async Task ThrowsTypedPlayabilityErrorWhenBothClientsFail(string errorJson,
        YouTubePlayabilityKind expected)
    {
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(errorJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var client = new YouTubeClient(new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<YouTubePlayabilityException>(
            () => client.GetMediaAsync(YouTubeTestFixtures.VideoId));

        Assert.Equal(expected, exception.Playability.Kind);
        Assert.Equal(YouTubeTestFixtures.VideoId, exception.VideoId);
        Assert.True(exception.Playability.IsError);
    }

    [Fact]
    public async Task AuthenticatedWebPoTokenIsBoundToDataSyncId()
    {
        const string dataSyncId = "DelegatedSession123||UserSession456";
        const string watchPage = """
            <html><head><script>
            ytcfg.set({"INNERTUBE_API_KEY":"TEST_API_KEY","INNERTUBE_CLIENT_VERSION":"2.20260101.00.00","VISITOR_DATA":"CgtWaXNpdG9yLTEyMyIs","LOGGED_IN":true,"DATASYNC_ID":"DelegatedSession123||UserSession456"});
            </script></head><body></body></html>
            """;
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(watchPage));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var pot = new FakePotProvider();
        var client = new YouTubeClient(new HttpClient(handler), new FakeCookieProvider(), pot);

        var media = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        Assert.Equal("POT123", media.PoToken);
        var request = Assert.Single(pot.Requests);
        Assert.Equal(dataSyncId, request.ContentBinding);
        Assert.Equal(YouTubeTestFixtures.VisitorData, request.VisitorData);
        Assert.Equal("WEB", request.ClientName);
    }

    [Fact]
    public async Task GvsPoTokenIsBoundToVideoIdWhenExperimentEnabled()
    {
        const string watchPage = """
            <html><head><script>
            ytcfg.set({"INNERTUBE_API_KEY":"TEST_API_KEY","INNERTUBE_CLIENT_VERSION":"2.20260101.00.00","VISITOR_DATA":"CgtWaXNpdG9yLTEyMyIs","LOGGED_IN":true,"DATASYNC_ID":"DelegatedSession123||UserSession456","WEB_PLAYER_CONTEXT_CONFIGS":{"WEB_PLAYER_CONTEXT_CONFIG_ID_KEVLAR_WATCH":{"serializedExperimentFlags":"html5_generate_content_po_token\u003dtrue\u0026foo\u003dbar"}}});
            </script></head><body></body></html>
            """;
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(watchPage));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var pot = new FakePotProvider();
        var client = new YouTubeClient(new HttpClient(handler), new FakeCookieProvider(), pot);

        var media = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        Assert.Equal("POT123", media.PoToken);
        var request = Assert.Single(pot.Requests);
        Assert.Equal(YouTubeTestFixtures.VideoId, request.ContentBinding);
        Assert.Equal(YouTubeTestFixtures.VisitorData, request.VisitorData);
        Assert.Equal("WEB", request.ClientName);
    }

    [Fact]
    public async Task TvDowngradedProfileSendsCookieAuthAndSignatureTimestamp()
    {
        const string watchPage = """
            <html><head><script>
            ytcfg.set({"INNERTUBE_API_KEY":"TV_KEY","INNERTUBE_CLIENT_VERSION":"2.20260101.00.00","VISITOR_DATA":"TvVisitor","PLAYER_JS_URL":"\/s\/player\/tv\/base.js","LOGGED_IN":true,"USER_SESSION_ID":"user123","STS":20796001,"SESSION_INDEX":"2"});
            </script><script>
            var ytInitialPlayerResponse = {"playabilityStatus":{"status":"OK"},"videoDetails":{"videoId":"dQw4w9WgXcQ","title":"Initial"}};
            </script></head><body></body></html>
            """;
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(watchPage));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var cookies = new FakeCookieProvider
        {
            Header = "SAPISID=sap; __Secure-1PAPISID=p1; __Secure-3PAPISID=p3; LOGIN_INFO=login"
        };
        var client = new YouTubeClient(new HttpClient(handler), cookies,
            primary: YouTubeClientProfile.TvDowngraded, fallback: YouTubeClientProfile.TvDowngraded);

        var media = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        Assert.Equal("tv_downgraded", media.ClientName);
        var watchRequest = Assert.Single(handler.Requests, r => r.Method == "GET" && r.Url.Contains("/watch?v="));
        var watchUserAgent = watchRequest.Headers.GetValueOrDefault("User-Agent");
        Assert.Contains("Windows NT 10.0", watchUserAgent);
        Assert.DoesNotContain("Cobalt", watchUserAgent);
        Assert.Equal(cookies.Header, watchRequest.Headers.GetValueOrDefault("Cookie"));

        var playerRequest = Assert.Single(handler.Requests, r => r.Url.Contains("/youtubei/v1/player"));
        Assert.Equal("7", playerRequest.Headers.GetValueOrDefault("X-YouTube-Client-Name"));
        Assert.Equal("5.20260707", playerRequest.Headers.GetValueOrDefault("X-YouTube-Client-Version"));
        Assert.Equal("2", playerRequest.Headers.GetValueOrDefault("X-Goog-AuthUser"));
        Assert.Equal("TvVisitor", playerRequest.Headers.GetValueOrDefault("X-Goog-Visitor-Id"));
        Assert.Equal("https://www.youtube.com", playerRequest.Headers.GetValueOrDefault("X-Origin"));
        Assert.Equal("true", playerRequest.Headers.GetValueOrDefault("X-Youtube-Bootstrap-Logged-In"));
        AssertCookieAuthorization(playerRequest.Headers.GetValueOrDefault("Authorization"), "user123");

        var body = JObject.Parse(playerRequest.Body!);
        Assert.Equal("TVHTML5", body["context"]?["client"]?["clientName"]?.Value<string>());
        Assert.Equal("5.20260707", body["context"]?["client"]?["clientVersion"]?.Value<string>());
        Assert.Equal(20796001,
            body["playbackContext"]?["contentPlaybackContext"]?["signatureTimestamp"]?.Value<int>());
    }

    [Fact]
    public async Task ReadsSignatureTimestampFromPlayerJsWhenWatchPageHasNoSts()
    {
        var playerJs = "var player=function(){return {signatureTimestamp:98765432}};";
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml));
            if (request.Method == HttpMethod.Get && url.EndsWith("/base.js", StringComparison.Ordinal))
                return Task.FromResult(FakeHttpHandler.Text(playerJs));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var client = new YouTubeClient(new HttpClient(handler),
            primary: YouTubeClientProfile.TvDowngraded, fallback: YouTubeClientProfile.TvDowngraded);

        await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        var playerRequest = Assert.Single(handler.Requests, r => r.Url.Contains("/youtubei/v1/player"));
        var body = JObject.Parse(playerRequest.Body!);
        Assert.Equal(98765432,
            body["playbackContext"]?["contentPlaybackContext"]?["signatureTimestamp"]?.Value<int>());
    }

    private static void AssertCookieAuthorization(string? authorization, string userId)
    {
        Assert.NotNull(authorization);
        var parts = authorization!.Split(' ');
        Assert.Equal(6, parts.Length);
        foreach (var (scheme, sid) in new[] { ("SAPISIDHASH", "sap"), ("SAPISID1PHASH", "p1"), ("SAPISID3PHASH", "p3") })
        {
            Assert.Equal(scheme, parts.First(p => p == scheme));
        }

        var first = parts[1];
        var timestamp = first[..first.IndexOf('_')];
        var expectedHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(
            Encoding.UTF8.GetBytes($"{userId} {timestamp} sap https://www.youtube.com")));
        Assert.Equal($"{timestamp}_{expectedHash}_u", parts[1]);
        Assert.EndsWith("_u", parts[3]);
        Assert.EndsWith("_u", parts[5]);
    }

    [Fact]
    public async Task SolverFailureIsFailOpen()
    {
        var handler = CreateDefaultHandler();
        var solver = new FakeJsSolver
        {
            Responder = _ => new(false, [], "solver exploded")
        };
        var client = new YouTubeClient(new HttpClient(handler), pot: new FakePotProvider(), jsSolver: solver);

        var media = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        Assert.Equal("Test Video", media.Title);
        var format137 = media.Formats.Single(f => f.Protocol == "https" && f.FormatId == "137");
        Assert.Contains("n=adaptiveN", format137.Url);
        Assert.Contains("pot=POT123", format137.Url);
        Assert.DoesNotContain(media.Formats, f => f.Protocol == "https" && f.FormatId == "401");
        Assert.Equal(1, solver.Calls);
    }

    [Fact]
    public async Task SelectsLegacyStreamUrlsForAvProAndUnity()
    {
        var handler = CreateDefaultHandler();
        var client = new YouTubeClient(new HttpClient(handler), pot: new FakePotProvider(), jsSolver: new FakeJsSolver());

        var (avProUrl, avProSuccess) = await client.GetLegacyStreamUrlAsync(
            YouTubeTestFixtures.VideoId, avPro: true, maxHeight: 1080);
        var (unityUrl, unitySuccess) = await client.GetLegacyStreamUrlAsync(
            YouTubeTestFixtures.VideoId, avPro: false, maxHeight: 1080);

        Assert.True(avProSuccess);
        Assert.Contains("itag=22", avProUrl);
        Assert.Contains("n=SOLVED_formatN2_DONE", avProUrl);
        Assert.Contains("pot=POT123", avProUrl);
        Assert.True(unitySuccess);
        Assert.Contains("itag=22", unityUrl);
    }

    [Fact]
    public async Task SelectStreamUrlFallsBackToHlsManifestWhenNoMuxedFormatExists()
    {
        var response = JObject.Parse(YouTubeTestFixtures.PlayerResponseJson);
        response["streamingData"]!.Value<JObject>()!.Remove("formats");
        var media = YouTubeMediaParser.Parse(YouTubeTestFixtures.VideoId, response, new()
        {
            Profile = YouTubeClientProfile.Web,
            PoToken = "POT_TOKEN",
            NSolutions = new Dictionary<string, string> { ["manifestN"] = "solvedManifestN" }
        });
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            if (request.RequestUri!.ToString().Contains("manifest.googlevideo.com"))
                return Task.FromResult(FakeHttpHandler.Text(YouTubeTestFixtures.HlsMasterPlaylist));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var client = new YouTubeClient(new HttpClient(handler));

        var url = await client.SelectStreamUrlAsync(media,
            YouTubeFormatSelector.BuildAvProSelector(1080, true, true, null));

        Assert.NotNull(url);
        Assert.Contains("itag/299/index.m3u8", url);
        Assert.Contains("pot=POT_TOKEN", url);
        Assert.Single(handler.Requests, r => r.Url == media.HlsManifestUrl);
    }

    [Fact]
    public async Task ExposesMetadataAndExtractorJsonHelpers()
    {
        var handler = CreateDefaultHandler();
        var client = new YouTubeClient(new HttpClient(handler));

        var metadata = await client.GetMetadataAsync(YouTubeTestFixtures.VideoId);
        var json = await client.GetExtractorJsonAsync(YouTubeTestFixtures.VideoId);

        Assert.Equal(YouTubeTestFixtures.VideoId, metadata.Id);
        Assert.Equal("Test Video", metadata.Title);
        Assert.Equal("Test Author", metadata.Author);
        Assert.Equal(212d, metadata.Duration);
        Assert.False(metadata.IsLive);
        Assert.Equal("not_live", metadata.LiveStatus);
        Assert.Equal(YouTubeTestFixtures.VideoId, json["id"]?.Value<string>());
        Assert.Equal("Test Video", json["title"]?.Value<string>());
        Assert.Equal("Test Author", json["author_name"]?.Value<string>());
        Assert.Equal(212d, json["duration"]?.Value<double>());
        Assert.False(json["is_live"]?.Value<bool>());
        Assert.Contains("sabr", json["formats"]!.Select(f => f["protocol"]?.Value<string>()));
    }

    private static FakeHttpHandler CreateDefaultHandler() =>
        new((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            if (request.Method == HttpMethod.Get && url.Contains("/s/player/"))
                return Task.FromResult(FakeHttpHandler.Text(YouTubeTestFixtures.PlayerJs));
            if (request.Method == HttpMethod.Get && url.Contains("manifest.googlevideo.com"))
                return Task.FromResult(FakeHttpHandler.Text(YouTubeTestFixtures.HlsMasterPlaylist));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
}

internal sealed record CapturedRequest(string Method, string Url, string? Body,
    IReadOnlyDictionary<string, string> Headers);

internal sealed class FakeHttpHandler(
    Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> handler)
    : HttpMessageHandler
{
    private readonly Lock _lock = new();

    public List<CapturedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(
            header => header.Key,
            header => string.Join(",", header.Value),
            StringComparer.OrdinalIgnoreCase);
        lock (_lock)
            Requests.Add(new(request.Method.Method, request.RequestUri!.ToString(), body, headers));
        return await handler(request, body, cancellationToken);
    }

    public static HttpResponseMessage Html(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    public static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Text(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };
}

internal sealed class FakeCookieProvider : IYouTubeCookieProvider
{
    public List<Uri> Requests { get; } = [];
    public string? Header { get; init; } = "SID=abc; PREF=f1";

    public Task<string?> GetCookieHeaderAsync(Uri uri, CancellationToken ct = default)
    {
        Requests.Add(uri);
        return Task.FromResult(Header);
    }
}

internal sealed class FakePotProvider : IYouTubePotProvider
{
    public List<YouTubePotRequest> Requests { get; } = [];

    public Task<YouTubePotResult?> GetPoTokenAsync(YouTubePotRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return Task.FromResult<YouTubePotResult?>(new("POT123", request.ContentBinding, null));
    }
}

internal sealed class FakeJsSolver : IYouTubeJsSolver
{
    public int Calls { get; private set; }
    public string? LastPlayerJs { get; private set; }
    public List<YouTubeJsRequest> LastRequests { get; private set; } = [];
    public Func<IReadOnlyList<YouTubeJsRequest>, YouTubeJsBatchResult>? Responder { get; init; }

    public Task<YouTubeJsBatchResult> SolveAsync(string playerJs, IReadOnlyList<YouTubeJsRequest> requests,
        CancellationToken ct = default)
    {
        Calls++;
        LastPlayerJs = playerJs;
        LastRequests = requests.ToList();
        return Task.FromResult(Responder?.Invoke(requests) ?? Solve(requests));
    }

    private static YouTubeJsBatchResult Solve(IReadOnlyList<YouTubeJsRequest> requests)
    {
        var responses = new List<YouTubeJsResponse>();
        foreach (var request in requests)
        {
            var data = new Dictionary<string, string>();
            foreach (var challenge in request.Challenges)
            {
                if (request.Type == "sig")
                {
                    var chars = challenge.ToCharArray();
                    Array.Reverse(chars);
                    data[challenge] = new string(chars);
                }
                else
                {
                    data[challenge] = $"SOLVED_{challenge}_DONE";
                }
            }

            responses.Add(new(true, data, null));
        }

        return new(true, responses, null);
    }
}
