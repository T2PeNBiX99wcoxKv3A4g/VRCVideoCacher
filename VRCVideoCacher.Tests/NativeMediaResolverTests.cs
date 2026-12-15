using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services.Native;

namespace VRCVideoCacher.Tests;

public class NativeMediaResolverTests
{
    [Fact]
    public async Task DirectVideoUrlResolvesWithoutPageExtraction()
    {
        var handler = new StubHandler(_ => MediaResponse("video/mp4", [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p']));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://cdn.example/video.mp4", UrlType.Other, "video1");

        Assert.NotNull(media);
        Assert.Equal("video1", media.Id);
        Assert.Equal("https://cdn.example/video.mp4", media.DirectUrl);
        Assert.Equal("mp4", media.Formats[0].Ext);
        Assert.Equal("https", media.Formats[0].Protocol);
        Assert.Equal("https://cdn.example/video.mp4", media.Sources[0].Url);
        Assert.Equal("https://cdn.example/video.mp4", Assert.Single(handler.Requests).ToString());
    }

    [Fact]
    public async Task SafeRedirectIsFollowedAndCanonicalized()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/old" => Redirect("https://cdn.example/new.mp4"),
            "/new.mp4" => MediaResponse("video/mp4", [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p']),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://example.com/old", UrlType.Other);

        Assert.NotNull(media);
        Assert.Equal("https://cdn.example/new.mp4", media.DirectUrl);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pass@evil.example/video.mp4")]
    public async Task UnsafeRedirectIsRejected(string location)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri(location) }
        });
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://example.com/video", UrlType.Other);

        Assert.Null(media);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GenericHtmlExtractionPrefersProgressiveMp4OverHls()
    {
        const string html = """
        <!DOCTYPE html>
        <html>
        <head>
          <title>Fixture Clip</title>
          <meta property="og:title" content="Fixture Clip Title">
          <meta property="og:video" content="/media/clip.webm">
          <meta property="og:video:secure_url" content="https://cdn.example/clip.mp4?token=1&amp;x=2">
          <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"VideoObject","contentUrl":"https://cdn.example/ld.mp4"}
          </script>
        </head>
        <body>
          <video controls>
            <source src="https://cdn.example/source.mp4" type="video/mp4">
            <source src="https://cdn.example/stream/master.m3u8" type="application/x-mpegURL">
          </video>
          <script>var embedded = "https:\/\/cdn.example\/escaped\/video.mp4";</script>
        </body>
        </html>
        """;
        var handler = new StubHandler(_ => HtmlResponse(html));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://example.com/page", UrlType.Other, "clip1");

        Assert.NotNull(media);
        Assert.Equal("Fixture Clip Title", media.Title);
        Assert.Equal("https://cdn.example/clip.mp4?token=1&x=2", media.DirectUrl);
        Assert.Contains(media.Formats, f => f.Url == "https://cdn.example/stream/master.m3u8" && f.Protocol == "m3u8_native");
        Assert.Contains(media.Formats, f => f.Url == "https://cdn.example/escaped/video.mp4" && f.Ext == "mp4");
        Assert.Equal("https://example.com/page",
            media.Sources[0].Headers!["Referer"]);
    }

    [Fact]
    public async Task GenericHtmlRelativeHlsBeatsDashAndResolvesRelativeUrls()
    {
        const string html = """
        <html><head>
          <meta property="og:video" content="stream/master.m3u8">
          <meta property="og:video:type" content="application/x-mpegURL">
          <meta property="og:video:url" content="/manifest.mpd">
        </head></html>
        """;
        var handler = new StubHandler(_ => HtmlResponse(html));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://example.com/watch/page", UrlType.Other);

        Assert.NotNull(media);
        Assert.Equal("https://example.com/watch/stream/master.m3u8", media.DirectUrl);
        Assert.Equal("m3u8_native", media.Formats[0].Protocol);
        Assert.Contains(media.Formats, f => f.Url == "https://example.com/manifest.mpd" && f.Protocol == "http_dash_segments");
    }

    [Fact]
    public async Task TwitterPrefersHighestBitrateMuxedMp4()
    {
        const string json = """
        {
          "code": 200,
          "message": "OK",
          "tweet": {
            "id": "1234567890",
            "text": "A fixture video tweet",
            "author": { "name": "Alice", "screen_name": "alice" },
            "media": {
              "videos": [
                { "url": "https://video.twimg.com/low.mp4", "bitrate": 832000, "width": 640, "height": 360, "content_type": "video/mp4" },
                { "url": "https://video.twimg.com/stream/master.m3u8", "content_type": "application/x-mpegURL" },
                { "url": "https://video.twimg.com/high.mp4?tag=12", "bitrate": 2176000, "width": 1280, "height": 720, "content_type": "video/mp4" }
              ]
            }
          }
        }
        """;
        var handler = new StubHandler(request =>
            request.RequestUri!.Host == "api.fxtwitter.com" ? JsonResponse(json) : new HttpResponseMessage(HttpStatusCode.NotFound));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://x.com/alice/status/1234567890", UrlType.Other);

        Assert.NotNull(media);
        Assert.Equal("A fixture video tweet", media.Title);
        Assert.Equal("Alice", media.Author);
        Assert.Equal("https://video.twimg.com/high.mp4?tag=12", media.DirectUrl);
        Assert.Equal("mp4", media.Formats[0].Ext);
        Assert.Equal("https", media.Formats[0].Protocol);
        Assert.Equal(2176, media.Formats[0].Tbr);
        Assert.Contains(media.Formats, f => f.Protocol == "m3u8_native");
        Assert.Equal("https://x.com/", media.Sources[0].Headers!["Referer"]);
    }

    [Fact]
    public async Task TwitterFallsBackToSyndicationWhenFxTwitterFails()
    {
        const string syndication = """
        {
          "text": "Syndicated fixture video",
          "user": { "name": "Bob", "screen_name": "bob" },
          "video": {
            "variants": [
              { "src": "https://video.twimg.com/low.mp4", "bitrate": 632000, "content_type": "video/mp4" },
              { "src": "https://video.twimg.com/stream/master.m3u8", "content_type": "application/x-mpegURL" },
              { "src": "https://video.twimg.com/best.mp4", "bitrate": 2176000, "content_type": "video/mp4" }
            ]
          }
        }
        """;
        var handler = new StubHandler(request =>
        {
            var host = request.RequestUri!.Host;
            if (host == "api.fxtwitter.com") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (host == "cdn.syndication.twimg.com") return JsonResponse(syndication);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://twitter.com/bob/status/555", UrlType.Other);

        Assert.NotNull(media);
        Assert.Equal("Syndicated fixture video", media.Title);
        Assert.Equal("Bob", media.Author);
        Assert.Equal("https://video.twimg.com/best.mp4", media.DirectUrl);
        Assert.Contains(handler.Requests, uri => uri.Host == "api.fxtwitter.com");
        Assert.Contains(handler.Requests, uri => uri.Host == "cdn.syndication.twimg.com");
    }

    [Fact]
    public async Task TwitterFallsBackToVxTwitterWhenOtherEndpointsFail()
    {
        const string vx = """
        {
          "text": "Vx fixture video",
          "user_name": "Carol",
          "media_extended": [
            { "type": "video", "url": "https://video.twimg.com/vx/video.mp4", "width": 1280, "height": 720 }
          ]
        }
        """;
        var handler = new StubHandler(request =>
        {
            var host = request.RequestUri!.Host;
            if (host == "api.fxtwitter.com") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (host == "cdn.syndication.twimg.com") return JsonResponse("{}");
            if (host == "api.vxtwitter.com") return JsonResponse(vx);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://x.com/carol/status/777", UrlType.Other);

        Assert.NotNull(media);
        Assert.Equal("Vx fixture video", media.Title);
        Assert.Equal("Carol", media.Author);
        Assert.Equal("https://video.twimg.com/vx/video.mp4", media.DirectUrl);
    }

    [Fact]
    public async Task VRDancingFollowsRedirectToHlsManifest()
    {
        const string playlist = """
        #EXTM3U
        #EXT-X-STREAM-INF:BANDWIDTH=1280000,RESOLUTION=1280x720
        video.m3u8
        """;
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/world/123" => Redirect("https://cdn.vrdancing.club/live/master.m3u8"),
            "/live/master.m3u8" => TextResponse(playlist, "application/vnd.apple.mpegurl"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://na2.vrdancing.club/world/123", UrlType.VRDancing);

        Assert.NotNull(media);
        Assert.Equal(UrlType.VRDancing, media.UrlType);
        Assert.Equal("https://cdn.vrdancing.club/live/master.m3u8", media.DirectUrl);
        Assert.Equal("m3u8_native", media.Formats[0].Protocol);
    }

    [Fact]
    public async Task VRDancingDetectsRawMpegTsStream()
    {
        var bytes = new byte[376];
        bytes[0] = 0x47;
        bytes[188] = 0x47;
        var handler = new StubHandler(_ => MediaResponse("application/octet-stream", bytes));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://mpegts-beta.vrdancing.club/world/456", UrlType.VRDancing);

        Assert.NotNull(media);
        Assert.Equal("ts", media.Formats[0].Ext);
        Assert.Equal("https", media.Formats[0].Protocol);
    }

    [Fact]
    public async Task VRDancingHtmlPageExtractsMediaUrl()
    {
        const string html = """
        <html><head><title>VRDancing</title></head>
        <body><video src="/media/dance.mp4"></video></body></html>
        """;
        var handler = new StubHandler(_ => HtmlResponse(html));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://eu2.vrdancing.club/weekend/abc", UrlType.Other);

        Assert.NotNull(media);
        Assert.Equal("https://eu2.vrdancing.club/media/dance.mp4", media.DirectUrl);
        Assert.Equal("mp4", media.Formats[0].Ext);
    }

    [Fact]
    public async Task PyPyDanceDirectUrlNeedsNoNetworkProbe()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("No request expected"));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://cdn.pypy.dance/song.mp4", UrlType.PyPyDance, "song");

        Assert.NotNull(media);
        Assert.Equal("https://cdn.pypy.dance/song.mp4", media.DirectUrl);
        Assert.Equal("mp4", media.Formats[0].Ext);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task NonMediaHtmlPageReturnsNull()
    {
        const string html = "<html><head><title>No video here</title></head><body><p>plain text</p></body></html>";
        var handler = new StubHandler(_ => HtmlResponse(html));
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://example.com/article", UrlType.Other);

        Assert.Null(media);
    }

    private static HttpResponseMessage HtmlResponse(string html) => TextResponse(html, "text/html");

    private static HttpResponseMessage JsonResponse(string json) => TextResponse(json, "application/json");

    private static HttpResponseMessage TextResponse(string text, string mediaType) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, mediaType)
    };

    private static HttpResponseMessage MediaResponse(string mediaType, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new(HttpStatusCode.OK)
        {
            Content = content
        };
    }

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(location) }
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            var response = responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
