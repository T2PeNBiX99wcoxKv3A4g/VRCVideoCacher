using Newtonsoft.Json.Linq;
using VRCVideoCacher.Services.YouTube;

namespace VRCVideoCacher.Tests;

public class YouTubeParsingTests
{
    private static YouTubeFormatParseOptions SolvedOptions(string? poToken = "POT_TOKEN") => new()
    {
        Profile = YouTubeClientProfile.Web,
        VisitorData = YouTubeTestFixtures.VisitorData,
        PoToken = poToken,
        IncludeSabr = true,
        NSolutions = new Dictionary<string, string>
        {
            ["formatN"] = "solvedFormatN",
            ["formatN2"] = "solvedFormatN2",
            ["adaptiveN"] = "solvedAdaptiveN",
            ["sabrN"] = "solvedSabrN",
            ["manifestN"] = "solvedManifestN",
            ["dashN"] = "solvedDashN",
            ["sigN"] = "solvedSigN",
            ["liveN"] = "solvedLiveN"
        },
        SigSolutions = new Dictionary<string, string>
        {
            [YouTubeUrlHelpers.BuildSignatureChallenge(6)] =
                new string(new[] { (char)0, (char)2, (char)1, (char)4, (char)3, (char)5 })
        }
    };

    private static YouTubeMedia ParseFixture() =>
        YouTubeMediaParser.Parse(YouTubeTestFixtures.VideoId,
            JObject.Parse(YouTubeTestFixtures.PlayerResponseJson), SolvedOptions());

    [Fact]
    public void ParsesVideoMetadata()
    {
        var media = ParseFixture();

        Assert.Equal(YouTubeTestFixtures.VideoId, media.Id);
        Assert.Equal("Test Video", media.Title);
        Assert.Equal("Test Author", media.Author);
        Assert.Equal("UC1234567890", media.ChannelId);
        Assert.Equal(212d, media.Duration);
        Assert.False(media.IsLive);
        Assert.Equal("not_live", media.LiveStatus);
        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", media.ThumbnailUrl);
        Assert.Equal("https://www.youtube.com/watch?v=" + YouTubeTestFixtures.VideoId, media.WebpageUrl);
        Assert.Equal(YouTubePlayabilityKind.Ok, media.Playability.Kind);
        Assert.Equal("web", media.ClientName);
        Assert.Equal("POT_TOKEN", media.PoToken);
    }

    [Fact]
    public void ParsesAdaptiveMuxedAndSabrFormats()
    {
        var media = ParseFixture();
        var https = media.Formats.Where(f => f.Protocol == "https").ToList();
        var sabr = media.Formats.Where(f => f.Protocol == "sabr").ToList();

        Assert.Equal(7, https.Count);
        Assert.Equal(5, sabr.Count);

        var format137 = https.Single(f => f.FormatId == "137");
        Assert.Equal(137, format137.Itag);
        Assert.Equal("mp4", format137.Ext);
        Assert.Equal("video/mp4", format137.Container);
        Assert.Equal("avc1.640028", format137.VCodec);
        Assert.Equal("none", format137.ACodec);
        Assert.Equal(1920, format137.Width);
        Assert.Equal(1080, format137.Height);
        Assert.Equal(30d, format137.Fps);
        Assert.Equal(4200d, format137.Tbr);
        Assert.Equal(50000000L, format137.Filesize);
        Assert.Equal("SDR", format137.DynamicRange);
        Assert.Equal("CgA=", format137.Xtags);
        Assert.Equal(1700000000000000L, format137.LastModified);
        Assert.Contains("n=solvedAdaptiveN", format137.Url);
        Assert.Contains("pot=POT_TOKEN", format137.Url);
        Assert.Null(format137.Language);
        Assert.Equal(-1, format137.LanguagePreference);

        var format140 = https.Single(f => f.FormatId == "140");
        Assert.Equal("en", format140.Language);
        Assert.Equal(10, format140.LanguagePreference);
        Assert.Equal("mp4a.40.2", format140.ACodec);
        Assert.Equal("none", format140.VCodec);
        Assert.Equal("m4a", format140.Ext);

        var drc = https.Single(f => f.FormatId == "251-drc");
        Assert.True(drc.IsDrc);
        Assert.Equal("opus", drc.ACodec);

        var cipher = https.Single(f => f.FormatId == "401");
        Assert.Contains("sig=ACBEDF", cipher.Url);
        Assert.Contains("n=solvedSigN", cipher.Url);
        Assert.Contains("pot=POT_TOKEN", cipher.Url);

        var muxed = https.Single(f => f.FormatId == "22");
        Assert.True(muxed.IsCombined);
        Assert.Contains("n=solvedFormatN2", muxed.Url);

        var sabr137 = sabr.Single(f => f.FormatId == "137");
        Assert.NotNull(sabr137.Sabr);
        Assert.Equal("web", sabr137.Sabr!.ClientName);
        Assert.Equal("BASE64USTREAMER", sabr137.Sabr.VideoPlaybackUstreamerConfig);
        Assert.Equal("POT_TOKEN", sabr137.Sabr.PoToken);
        Assert.Equal("not_live", sabr137.Sabr.LiveStatus);
        Assert.Equal(YouTubeTestFixtures.VideoId, sabr137.Sabr.VideoId);
        Assert.Equal("CgA=", sabr137.Sabr.Xtags);
        Assert.Equal("sabr", sabr137.Protocol);
        Assert.Contains("n=solvedSabrN", sabr137.Url);
        Assert.DoesNotContain("pot=", sabr137.Url);

        Assert.Equal(
            "https://manifest.googlevideo.com/api/manifest/hls_variant/itag/0/n/solvedManifestN/index.m3u8",
            media.HlsManifestUrl);
        Assert.Equal(
            "https://manifest.googlevideo.com/api/manifest/dash/id/1/n/solvedDashN/index.mpd",
            media.DashManifestUrl);
        Assert.Contains("n=solvedSabrN", media.ServerAbrStreamingUrl);
    }

    [Fact]
    public void DetectsSuperResolutionTagFromXtags()
    {
        var json = """
            {
              "playabilityStatus": { "status": "OK" },
              "videoDetails": { "videoId": "dQw4w9WgXcQ", "title": "Test", "lengthSeconds": "1" },
              "streamingData": {
                "formats": [],
                "adaptiveFormats": [
                  {
                    "itag": 137,
                    "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=137&expire=1",
                    "mimeType": "video/mp4; codecs=\"avc1.640028\"",
                    "width": 1920,
                    "height": 1080,
                    "vcodec": "avc1.640028",
                    "acodec": "none",
                    "xtags": "CgcKAnNyEgEx"
                  }
                ],
                "serverAbrStreamingUrl": "https://rr1---sn.googlevideo.com/videoplayback?itag=0&expire=1"
              },
              "playerConfig": {
                "mediaCommonConfig": {
                  "mediaUstreamerRequestConfig": { "videoPlaybackUstreamerConfig": "U" }
                }
              }
            }
            """;
        var media = YouTubeMediaParser.Parse(YouTubeTestFixtures.VideoId, JObject.Parse(json),
            new YouTubeFormatParseOptions { Profile = YouTubeClientProfile.Web, IncludeSabr = true });

        var formats = media.Formats.Where(f => f.Itag == 137).ToList();
        Assert.Equal(2, formats.Count); // https + sabr
        Assert.All(formats, f =>
        {
            Assert.Equal("137-sr", f.FormatId);
            Assert.True(f.IsSuperResolution);
        });
    }

    [Fact]
    public void ParsesLiveDetailsIntoSabrConfig()
    {
        var media = YouTubeMediaParser.Parse(YouTubeTestFixtures.VideoId,
            JObject.Parse(YouTubeTestFixtures.LivePlayerResponseJson), new()
            {
                Profile = YouTubeClientProfile.Web,
                PoToken = "LIVE_POT",
                NSolutions = new Dictionary<string, string> { ["liveN"] = "solvedLiveN" }
            });

        Assert.True(media.IsLive);
        Assert.Equal("is_live", media.LiveStatus);
        var sabr = Assert.Single(media.Formats, f => f.Protocol == "sabr");
        Assert.NotNull(sabr.Sabr);
        Assert.Equal("is_live", sabr.Sabr!.LiveStatus);
        Assert.Equal(2d, sabr.Sabr.TargetDurationSec);
        Assert.Contains("n=solvedLiveN", sabr.Url);
        Assert.Equal(0d, media.Duration);
    }

    [Theory]
    [InlineData(YouTubeTestFixtures.UnavailableJson, YouTubePlayabilityKind.Unavailable)]
    [InlineData(YouTubeTestFixtures.BotCheckJson, YouTubePlayabilityKind.BotCheck)]
    [InlineData(YouTubeTestFixtures.AgeRestrictedJson, YouTubePlayabilityKind.AgeRestricted)]
    [InlineData(YouTubeTestFixtures.LegacyAgeGateJson, YouTubePlayabilityKind.AgeRestricted)]
    [InlineData(YouTubeTestFixtures.LoginRequiredJson, YouTubePlayabilityKind.LoginRequired)]
    [InlineData(YouTubeTestFixtures.GenericErrorJson, YouTubePlayabilityKind.Error)]
    public void ClassifiesPlayabilityErrors(string json, YouTubePlayabilityKind expected)
    {
        var playability = YouTubePlayabilityParser.Parse(JObject.Parse(json));

        Assert.Equal(expected, playability.Kind);
        Assert.True(playability.IsError);
        Assert.False(string.IsNullOrWhiteSpace(playability.Message));
    }

    [Fact]
    public void ExtractorJsonMatchesSabrExtractorFieldAccesses()
    {
        var json = ParseFixture().ToExtractorJson();

        Assert.Equal(YouTubeTestFixtures.VideoId, json["id"]?.Value<string>());
        Assert.Equal("Test Video", json["title"]?.Value<string>());
        Assert.Equal("Test Author", json["author"]?.Value<string>());
        Assert.Equal("Test Author", json["author_name"]?.Value<string>());
        Assert.Equal("Test Author", json["uploader"]?.Value<string>());
        Assert.Equal(212d, json["duration"]?.Value<double>());
        Assert.False(json["is_live"]?.Value<bool>());
        Assert.Equal("not_live", json["live_status"]?.Value<string>());

        var formats = Assert.IsType<JArray>(json["formats"]);
        var sabrWeb = formats
            .Where(f => f["protocol"]?.Value<string>() == "sabr")
            .Where(f => f["_sabr_config"]?["client_name"]?.Value<string>() == "web")
            .ToList();
        Assert.Equal(5, sabrWeb.Count);

        var video = sabrWeb.Single(f => f["format_id"]?.Value<string>() == "137");
        var audio = sabrWeb.Single(f => f["format_id"]?.Value<string>() == "140");

        // Fields read directly by SabrExtractor.ExtractAsync / PickVideo / PickAudio.
        Assert.Equal("avc1.640028", video["vcodec"]?.Value<string>());
        Assert.Equal("none", video["acodec"]?.Value<string>());
        Assert.Equal(1080, video["height"]?.Value<int>());
        Assert.Equal(1920, video["width"]?.Value<int>());
        Assert.Equal("SDR", video["dynamic_range"]?.Value<string>());
        Assert.Equal("sabr", video["protocol"]?.Value<string>());
        Assert.Contains("n=solvedSabrN", video["url"]?.Value<string>());
        Assert.NotNull(video["tbr"]?.Value<long?>());
        Assert.Equal("mp4a.40.2", audio["acodec"]?.Value<string>());
        Assert.Equal("none", audio["vcodec"]?.Value<string>());
        Assert.Equal("en", audio["language"]?.Value<string>());
        Assert.Equal(10, audio["language_preference"]?.Value<int>());

        var config = video["_sabr_config"]!;
        Assert.Equal("web", config["client_name"]?.Value<string>());
        Assert.Equal(137, config["itag"]?.Value<int>());
        Assert.Equal(1700000000000000UL, config["last_modified"]?.Value<ulong>());
        Assert.Equal("CgA=", config["xtags"]?.Value<string>());
        Assert.Equal("BASE64USTREAMER", config["video_playback_ustreamer_config"]?.Value<string>());
        Assert.Equal("POT_TOKEN", config["po_token"]?.Value<string>());
        Assert.Equal("not_live", config["live_status"]?.Value<string>());
        Assert.NotNull(config["target_duration_sec"]);
        Assert.Equal(YouTubeTestFixtures.VideoId, config["video_id"]?.Value<string>());

        var clientInfo = config["client_info"]!;
        Assert.Equal("WEB", clientInfo["client_name"]?.Value<string>());
        Assert.Equal("2.20260708.00.00", clientInfo["client_version"]?.Value<string>());
        Assert.Null(clientInfo["os_name"]?.Value<string>());
        Assert.Null(clientInfo["os_version"]?.Value<string>());
        Assert.Null(clientInfo["device_make"]?.Value<string>());
        Assert.Null(clientInfo["device_model"]?.Value<string>());
        Assert.Null(clientInfo["android_sdk_version"]?.Value<int?>());

        var audioConfig = audio["_sabr_config"]!;
        Assert.Equal(140, audioConfig["itag"]?.Value<int>());
        Assert.Equal("WEB", audioConfig["client_info"]?["client_name"]?.Value<string>());
        Assert.Equal("POT_TOKEN", audioConfig["po_token"]?.Value<string>());
        Assert.NotNull(audioConfig["last_modified"]);
    }

    [Fact]
    public void JsonAdapterUsesLegacyFieldNames()
    {
        var json = ParseFixture().ToExtractorJson();
        var info = System.Text.Json.JsonSerializer.Deserialize<Dictionaries.NamedJson>(json.ToString());

        Assert.NotNull(info);
        Assert.Equal(YouTubeTestFixtures.VideoId, info!.Id);
        Assert.Equal("Test Video", info.Title);
        Assert.Equal("Test Author", info.Author);
        Assert.Equal(212d, info.Duration);
        Assert.False(info.IsLive);
    }

    [Fact]
    public void BuildsYouTubeHandlerSelectorStrings()
    {
        Assert.Equal("(mp4/best)[height<=?1080][height>=?64][width>=?64]",
            YouTubeFormatSelector.BuildAvProSelector(1080, true, true, null));
        Assert.Equal(
            "(mp4/best)[height<=?720][height>=?64][width>=?64][vcodec!^=av01][vcodec!~='(vp9|vp09)']",
            YouTubeFormatSelector.BuildAvProSelector(720, false, false, null));
        Assert.Equal(
            "((mp4/best)[height<=?1080][height>=?64][width>=?64][language=ja]/(mp4/best)[height<=?1080][height>=?64][width>=?64])",
            YouTubeFormatSelector.BuildAvProSelector(1080, true, true, "ja"));
        Assert.Equal(
            "(mp4/best)[vcodec!^=av01][vcodec!^=vp09][vcodec!^=vp9][height<=?1080][height>=?64][width>=?64][protocol^=http]",
            YouTubeFormatSelector.BuildUnitySelector(1080));
    }

    [Fact]
    public void SelectorPicksAvProAndUnityFormatsAndHonoursCodecFilters()
    {
        var media = ParseFixture();
        var avPro = YouTubeFormatSelector.BuildAvProSelector(1080, true, true, null);
        var unity = YouTubeFormatSelector.BuildUnitySelector(1080);

        var avProSelected = YouTubeFormatSelector.Select(media.Formats, avPro);
        var unitySelected = YouTubeFormatSelector.Select(media.Formats, unity);

        Assert.Equal("22", avProSelected?.FormatId);
        Assert.Equal("22", unitySelected?.FormatId);
        var blocked = YouTubeFormatSelector.BuildAvProSelector(1080, false, false, null);
        Assert.Equal("22", YouTubeFormatSelector.Select(media.Formats, blocked)?.FormatId);
        Assert.Null(YouTubeFormatSelector.Select(media.Formats, "best[height<=?100]"));
        Assert.Equal("299", YouTubeFormatSelector.Select(media.Formats, "bestvideo[vcodec^=avc1]")?.FormatId);
        Assert.Equal("140", YouTubeFormatSelector.Select(media.Formats, "bestaudio[acodec^=mp4a]")?.FormatId);
    }

    [Fact]
    public void SelectorPrefersRequestedDubLanguageThenFallsBack()
    {
        var formats = new List<YouTubeFormat>
        {
            new()
            {
                FormatId = "original", Ext = "mp4", VCodec = "avc1", ACodec = "mp4a", Height = 1080, Width = 1920,
                Language = "en", Protocol = "https"
            },
            new()
            {
                FormatId = "dub", Ext = "mp4", VCodec = "avc1", ACodec = "mp4a", Height = 720, Width = 1280,
                Language = "ja", Protocol = "https"
            }
        };

        var dubSelector = YouTubeFormatSelector.BuildAvProSelector(1080, true, true, "ja");
        Assert.Equal("dub", YouTubeFormatSelector.Select(formats, dubSelector)?.FormatId);
        Assert.Equal("original",
            YouTubeFormatSelector.Select(formats, YouTubeFormatSelector.BuildAvProSelector(1080, true, true, "fr"))
                ?.FormatId);
        Assert.Equal("original",
            YouTubeFormatSelector.Select(formats, YouTubeFormatSelector.BuildAvProSelector(1080, true, true, null))
                ?.FormatId);
    }

    [Fact]
    public void SelectorRejectsAv1Vp9AndNonHttpProtocolsForUnity()
    {
        var formats = new List<YouTubeFormat>
        {
            new()
            {
                FormatId = "av1", Ext = "mp4", VCodec = "av01.0.08M.08", ACodec = "mp4a", Height = 1080,
                Width = 1920, Protocol = "https"
            },
            new()
            {
                FormatId = "vp9", Ext = "webm", VCodec = "vp09.00.10.08", ACodec = "opus", Height = 1080,
                Width = 1920, Protocol = "https"
            },
            new()
            {
                FormatId = "hls", Ext = "mp4", VCodec = "avc1", ACodec = "mp4a", Height = 1080, Width = 1920,
                Protocol = "m3u8_native"
            },
            new()
            {
                FormatId = "http", Ext = "mp4", VCodec = "avc1", ACodec = "mp4a", Height = 720, Width = 1280,
                Protocol = "https"
            }
        };

        Assert.Equal("av1", YouTubeFormatSelector
            .Select(formats, YouTubeFormatSelector.BuildAvProSelector(1080, true, true, null))?.FormatId);
        Assert.Equal("http", YouTubeFormatSelector
            .Select(formats, YouTubeFormatSelector.BuildUnitySelector(1080))?.FormatId);
        Assert.Equal("hls", YouTubeFormatSelector
            .Select(formats, YouTubeFormatSelector.BuildAvProSelector(1080, false, true, null))?.FormatId);
        Assert.Equal("hls", YouTubeFormatSelector
            .Select(formats, YouTubeFormatSelector.BuildAvProSelector(1080, false, false, null))?.FormatId);
        var noHls = formats.Where(f => f.FormatId != "hls").ToList();
        Assert.Equal("vp9", YouTubeFormatSelector.Select(noHls, "best[vcodec!^=av01]")?.FormatId);
        Assert.Equal("http", YouTubeFormatSelector
            .Select(noHls, "best[vcodec!^=av01][vcodec!~='(vp9|vp09)']")?.FormatId);
    }

    [Fact]
    public void ParsesHlsMasterPlaylistVariants()
    {
        var formats = YouTubeHlsParser.ParseMasterPlaylist(
            "https://manifest.googlevideo.com/api/manifest/hls_variant/index.m3u8",
            YouTubeTestFixtures.HlsMasterPlaylist, "POT_TOKEN");

        Assert.Equal(2, formats.Count);
        var best = YouTubeFormatSelector.Select(formats, YouTubeFormatSelector.BuildAvProSelector(1080, true, true, null));
        Assert.NotNull(best);
        Assert.Equal(1080, best!.Height);
        Assert.Equal(60d, best.Fps);
        Assert.Equal("m3u8_native", best.Protocol);
        Assert.Contains("pot=POT_TOKEN", best.Url);
        Assert.True(best.IsCombined);
    }

    [Fact]
    public void UrlHelpersReplaceQueriesAndSolveSignatures()
    {
        var url = "https://example.com/videoplayback?itag=140&n=old&expire=1";
        Assert.Equal("old", YouTubeUrlHelpers.GetQueryValue(url, "n"));
        var updated = YouTubeUrlHelpers.SetQueryValue(url, "n", "new value");
        Assert.Equal("new value", YouTubeUrlHelpers.GetQueryValue(updated, "n"));
        Assert.Equal("140", YouTubeUrlHelpers.GetQueryValue(updated, "itag"));
        Assert.Equal("https://example.com/videoplayback?itag=140&n=new%20value&expire=1&pot=P",
            YouTubeUrlHelpers.SetQueryValue(updated, "pot", "P"));
        Assert.Equal("ABCDEF", YouTubeUrlHelpers.SolveSignature("ABCDEF", YouTubeUrlHelpers.BuildSignatureChallenge(6)));
        Assert.Equal("ACBEDF",
            YouTubeUrlHelpers.SolveSignature("ABCDEF",
                new string(new[] { (char)0, (char)2, (char)1, (char)4, (char)3, (char)5 })));
        Assert.Null(YouTubeUrlHelpers.SolveSignature("ABC", "%"));
    }

    [Fact]
    public void ParsesWatchPageConfigAndInitialResponse()
    {
        var page = YouTubeWatchPage.Parse(YouTubeTestFixtures.WatchPageHtml);

        Assert.Equal("TEST_API_KEY", page.ApiKey);
        Assert.Equal("2.20260101.00.00", page.ClientVersion);
        Assert.Equal(YouTubeTestFixtures.VisitorData, page.VisitorData);
        Assert.Equal("/s/player/abc123/player_ias.vflset/en_US/base.js", page.PlayerUrl);
        Assert.Equal("Initial", page.InitialPlayerResponse?["videoDetails"]?["title"]?.Value<string>());
    }

    [Fact]
    public void ParsesAuthenticatedWatchPageDataSyncId()
    {
        var page = YouTubeWatchPage.Parse(
            """<html><script>ytcfg.set({"LOGGED_IN":true,"DATASYNC_ID":"Delegated123||User456"});</script></html>""");

        Assert.True(page.LoggedIn);
        Assert.Equal("Delegated123||User456", page.DataSyncId);
        Assert.Equal("Delegated123", page.DelegatedSessionId);
        Assert.Equal("User456", page.UserSessionId);

        var fromResponse = YouTubeWatchPage.Parse(
            """<html><script>var ytInitialPlayerResponse = {"responseContext":{"mainAppWebResponseContext":{"datasyncId":"UserOnly||"}}};</script></html>""");
        Assert.Equal("UserOnly||", fromResponse.DataSyncId);
        Assert.Equal("UserOnly", fromResponse.UserSessionId);
    }

    [Fact]
    public void ParsesGvsPoTokenVideoIdExperimentFlag()
    {
        var page = YouTubeWatchPage.Parse(
            """<html><script>ytcfg.set({"WEB_PLAYER_CONTEXT_CONFIGS":{"WEB_PLAYER_CONTEXT_CONFIG_ID_KEVLAR_WATCH":{"serializedExperimentFlags":"foo\u003d1\u0026html5_generate_content_po_token\u003dtrue\u0026bar\u003d0"}}});</script></html>""");

        Assert.True(page.GvsPoTokenBoundToVideoId);

        var disabled = YouTubeWatchPage.Parse(
            """<html><script>ytcfg.set({"WEB_PLAYER_CONTEXT_CONFIGS":{"W":{"serializedExperimentFlags":"html5_generate_content_po_token\u003dfalse"}}});</script></html>""");
        Assert.False(disabled.GvsPoTokenBoundToVideoId);

        var missing = YouTubeWatchPage.Parse(
            """<html><script>ytcfg.set({"VISITOR_DATA":"CgtWaXNpdG9yLTEyMyIs"});</script></html>""");
        Assert.False(missing.GvsPoTokenBoundToVideoId);
    }

    private static class Dictionaries
    {
        public sealed class NamedJson
        {
            [System.Text.Json.Serialization.JsonPropertyName("id")]
            public string? Id { get; init; }

            [System.Text.Json.Serialization.JsonPropertyName("title")]
            public string? Title { get; init; }

            [System.Text.Json.Serialization.JsonPropertyName("author_name")]
            public string? Author { get; init; }

            [System.Text.Json.Serialization.JsonPropertyName("duration")]
            public double? Duration { get; init; }

            [System.Text.Json.Serialization.JsonPropertyName("is_live")]
            public bool? IsLive { get; init; }
        }
    }
}
