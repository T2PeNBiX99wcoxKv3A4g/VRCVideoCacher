using System.Net;
using System.Text;
using VRCVideoCacher.YTDL.SiteHandlers;
using VRCVideoCacher.YTDL.SiteHandlers.Sites;

namespace VRCVideoCacher.Tests;

public class SiteHandlerTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", typeof(YouTubeHandler))]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", typeof(YouTubeHandler))]
    [InlineData("https://api.pypy.dance/video/abc", typeof(PyPyDanceHandler))]
    [InlineData("https://na2.vrdancing.club/world/123", typeof(VRDancingHandler))]
    [InlineData("https://x.com/someone/status/123", typeof(TwitterHandler))]
    [InlineData("https://twitter.com/someone/status/123", typeof(TwitterHandler))]
    [InlineData("https://www.nicovideo.jp/watch/sm9", typeof(NicoVideoHandler))]
    [InlineData("https://nico.ms/sm9", typeof(NicoVideoHandler))]
    [InlineData("https://example.com/video.mp4", typeof(GenericHandler))]
    public void ResolvesTheSiteHandlerForTheHost(string url, Type expected) =>
        Assert.IsType(expected, SiteHandlerRegistry.Resolve(new(url)));

    [Fact]
    public void UnknownHostFallsBackToGenericWithoutClaimingSupport()
    {
        var uri = new Uri("https://example.com/video.mp4");

        Assert.False(SiteHandlerRegistry.HasSpecificHandler(uri));
        Assert.IsType<GenericHandler>(SiteHandlerRegistry.Resolve(uri));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ")]
    public async Task KnownHostsAreLeftAloneByTheRewriters(string url) =>
        Assert.Equal(url, await SiteHandlerRegistry.ApplyRewrites(url));

    [Fact]
    public async Task KaraokeInSyncCustomUrlIsUnwrapped()
    {
        // The player puts the real link after a literal colon in the query, so the rewrite has to split
        // on that colon and percent-decode the remainder.
        const string url =
            "https://ksync.arcanescripts.com/custom/redir-url?Paste%20the%20YouTube%20Link%20after%20the%20colon:" +
            "https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3Dabc123";

        Assert.Equal("https://www.youtube.com/watch?v=abc123",
            await new KaraokeInSyncHandler().RewriteUrl(url, new Uri(url)));
    }

    [Fact]
    public async Task UnrecognisedKaraokeInSyncUrlIsPassedThrough()
    {
        const string url = "https://ksync.arcanescripts.com/custom/redir-url?id=abc";

        Assert.Equal(url, await new KaraokeInSyncHandler().RewriteUrl(url, new Uri(url)));
    }

    [Fact]
    public async Task YtsPlaceholderIsRewrittenToTheYouTubePath()
    {
        const string url = "https://dmn.moe/sr/dQw4w9WgXcQ";

        Assert.Equal("https://dmn.moe/yt/dQw4w9WgXcQ", await new YTSHandler().RewriteUrl(url, new Uri(url)));
    }

    [Fact]
    public async Task HtmlMetaRefreshToYouTubeIsResolved()
    {
        const string url = "https://hypertuyotuyo.github.io/chiisaki-monotachi-data/v/19.html";
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """<html><head><meta http-equiv="refresh" content="0;url=https://www.youtube.com/watch?v=p2x6rhF2-K4&amp;t=1"></head></html>""",
                Encoding.UTF8, "text/html")
        }));
        var resolver = new ThirdPartyYTResolver(client);

        Assert.Equal("https://www.youtube.com/watch?v=p2x6rhF2-K4&t=1",
            await resolver.RewriteUrl(url, new Uri(url)));
    }

    [Fact]
    public async Task HtmlMetaRefreshChainUsesRelativeTargets()
    {
        const string url = "https://example.com/redirect/start";
        using var client = new HttpClient(new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/redirect/start" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """<meta http-equiv="refresh" content="0; URL='/redirect/next'">""",
                    Encoding.UTF8, "text/html")
            },
            "/redirect/next" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """<meta content="0;url=https://youtu.be/dQw4w9WgXcQ" http-equiv="REFRESH">""",
                    Encoding.UTF8, "text/html")
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        var resolver = new ThirdPartyYTResolver(client);

        Assert.Equal("https://youtu.be/dQw4w9WgXcQ", await resolver.RewriteUrl(url, new Uri(url)));
    }

    [Fact]
    public async Task HttpRefreshHeaderToYouTubeIsResolved()
    {
        const string url = "https://example.com/refresh-page";
        using var client = new HttpClient(new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([])
            };
            response.Headers.TryAddWithoutValidation("Refresh", "0;url=https://www.youtube.com/watch?v=p2x6rhF2-K4");
            return response;
        }));
        var resolver = new ThirdPartyYTResolver(client);

        Assert.Equal("https://www.youtube.com/watch?v=p2x6rhF2-K4",
            await resolver.RewriteUrl(url, new Uri(url)));
    }

    [Fact]
    public async Task UnsafeMetaRefreshTargetIsIgnored()
    {
        const string url = "https://example.com/page";
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """<meta http-equiv="refresh" content="0;url=javascript:alert(1)">""",
                Encoding.UTF8, "text/html")
        }));
        var resolver = new ThirdPartyYTResolver(client);

        Assert.Equal(url, await resolver.RewriteUrl(url, new Uri(url)));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
