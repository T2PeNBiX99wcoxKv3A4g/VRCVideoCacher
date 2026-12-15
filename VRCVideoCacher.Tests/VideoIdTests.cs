using Newtonsoft.Json.Linq;
using VRCVideoCacher.Models;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Tests;

public class VideoIdTests
{
    [Fact]
    public void HashIsSafeToUseAsAFileName()
    {
        // The hash becomes the cached file name, so it must not contain path separators or any other
        // character that Windows rejects.
        var hash = VideoId.HashUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ");

        Assert.DoesNotContain('/', hash);
        Assert.DoesNotContain('+', hash);
        Assert.DoesNotContain('=', hash);
        Assert.All(hash, character => Assert.True(char.IsLetterOrDigit(character), $"'{character}' is not usable"));
        Assert.Equal(hash, VideoId.HashUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
    }

    [Fact]
    public void DifferentUrlsHashDifferently()
    {
        Assert.NotEqual(VideoId.HashUrl("https://example.com/a"), VideoId.HashUrl("https://example.com/b"));
    }

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    public void ToUriRejectsWhatIsNotAnAbsoluteUrl(string url, bool expected) =>
        Assert.Equal(expected, VideoId.ToUri(url) is not null);

    [Fact]
    public async Task ResoniteJsonIsBuiltNativelyFromResolvedMedia()
    {
        var videoInfo = new VideoInfo
        {
            VideoUrl = "https://cdn.pypy.dance/song.mp4",
            VideoId = "song",
            UrlType = UrlType.PyPyDance,
            DownloadFormat = DownloadFormat.MP4
        };

        var json = await VideoId.Instance.GetURLResonite(videoInfo);
        var root = JObject.Parse(json);

        Assert.Equal("song", (string?)root["id"]);
        Assert.Equal("https://cdn.pypy.dance/song.mp4", (string?)root["webpage_url"]);
        Assert.Equal("https://cdn.pypy.dance/song.mp4", (string?)root["url"]);
        Assert.NotNull(root["title"]);
        Assert.NotNull(root["duration"]);
        Assert.NotNull(root["is_live"]);
        var format = Assert.IsType<JObject>(Assert.Single((JArray)root["formats"]!));
        Assert.Equal("https://cdn.pypy.dance/song.mp4", (string?)format["url"]);
        Assert.Equal("mp4", (string?)format["ext"]);
        Assert.Equal("https", (string?)format["protocol"]);
        foreach (var key in new[] { "format_id", "vcodec", "acodec", "height", "width" })
            Assert.True(format.ContainsKey(key), $"Missing format key {key}");
    }
}
