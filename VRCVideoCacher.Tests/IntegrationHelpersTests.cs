using VRCVideoCacher.Services;
using VRCVideoCacher.Services.YouTube;

namespace VRCVideoCacher.Tests;

public sealed class IntegrationHelpersTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), $"vvc-integration-tests-{Guid.NewGuid():N}");

    public IntegrationHelpersTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // The temp folder is disposable.
        }
    }

    [Fact]
    public async Task CookieStoreCookieProviderServesMatchingCookiesFromTheStore()
    {
        await using var store = new CookieStore(Path.Join(_root, "cookies.dat"));
        var content = string.Join('\n',
        [
            "# Netscape HTTP Cookie File",
            ".youtube.com\tTRUE\t/\tTRUE\t0\tLOGIN_INFO\tlogin",
            ".youtube.com\tTRUE\t/\tTRUE\t0\tSID\tsid-value",
            ".example.com\tTRUE\t/\tFALSE\t0\tOTHER\tnope"
        ]);
        await store.ReplaceFromNetscapeAsync(content);
        var provider = new CookieStoreCookieProvider(store);

        var header = await provider.GetCookieHeaderAsync(new Uri("https://www.youtube.com/watch?v=abc"));

        Assert.Contains("LOGIN_INFO=login", header);
        Assert.Contains("SID=sid-value", header);
        Assert.DoesNotContain("OTHER", header);
        Assert.Null(await provider.GetCookieHeaderAsync(new Uri("https://unrelated.test/")));
        Assert.Equal("OTHER=nope",
            await provider.GetCookieHeaderAsync(new Uri("https://www.example.com/")));
    }

    [Fact]
    public void DownloadSelectorsMatchCodecPriorityAndDubLanguage()
    {
        var formats = new List<YouTubeFormat>
        {
            new()
            {
                FormatId = "av1", Ext = "mp4", VCodec = "av01.0.08M.08", ACodec = "none", Height = 720,
                Width = 1280, DynamicRange = "SDR", Protocol = "https"
            },
            new()
            {
                FormatId = "vp9", Ext = "webm", VCodec = "vp09.00.10.08", ACodec = "none", Height = 1080,
                Width = 1920, DynamicRange = "SDR", Protocol = "https"
            },
            new()
            {
                FormatId = "h264", Ext = "mp4", VCodec = "avc1.640028", ACodec = "none", Height = 1080,
                Width = 1920, DynamicRange = "SDR", Protocol = "https"
            },
            new()
            {
                FormatId = "audio-en", Ext = "m4a", VCodec = "none", ACodec = "mp4a.40.2", Language = "en",
                LanguagePreference = 10, Protocol = "https"
            },
            new()
            {
                FormatId = "audio-ja", Ext = "m4a", VCodec = "none", ACodec = "mp4a.40.2", Language = "ja",
                LanguagePreference = -1, Protocol = "https"
            },
            new()
            {
                FormatId = "audio-opus", Ext = "webm", VCodec = "none", ACodec = "opus", Language = "en",
                Protocol = "https"
            }
        };

        var (mkvVideo, mkvAudio) = YouTubeFormatSelector.BuildDownloadSelectors(true, 1080, true, true, "ja");
        Assert.Equal("av1", YouTubeFormatSelector.Select(formats, mkvVideo)?.FormatId);
        Assert.Equal("audio-ja", YouTubeFormatSelector.Select(formats, mkvAudio)?.FormatId);

        var (vp9Video, _) = YouTubeFormatSelector.BuildDownloadSelectors(true, 1080, false, true, null);
        Assert.Equal("vp9", YouTubeFormatSelector.Select(formats, vp9Video)?.FormatId);

        var (h264Video, _) = YouTubeFormatSelector.BuildDownloadSelectors(true, 1080, false, false, null);
        Assert.Equal("h264", YouTubeFormatSelector.Select(formats, h264Video)?.FormatId);

        var (mp4Video, mp4Audio) = YouTubeFormatSelector.BuildDownloadSelectors(false, 2160, true, true, "en");
        Assert.Equal("h264", YouTubeFormatSelector.Select(formats, mp4Video)?.FormatId);
        Assert.Equal("audio-en", YouTubeFormatSelector.Select(formats, mp4Audio)?.FormatId);

        var (_, fallbackDubAudio) = YouTubeFormatSelector.BuildDownloadSelectors(false, 1080, true, true, "fr");
        Assert.Equal("audio-en", YouTubeFormatSelector.Select(formats, fallbackDubAudio)?.FormatId);
    }
}
