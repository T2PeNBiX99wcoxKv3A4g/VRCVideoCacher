using System.Net;
using System.Security.Cryptography;
using System.Text;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services.Native;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;
using VRCVideoCacher.YTDL.SiteHandlers;
using VRCVideoCacher.YTDL.SiteHandlers.Sites;

namespace VRCVideoCacher.Tests;

public class PerformanceDownloadTests
{
    [Fact]
    public async Task DownloadsVodHlsSegmentsConcurrentlyInPlaylistOrder()
    {
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var handler = new FakeHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/vod.m3u8")
                return Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    first.ts
                    #EXTINF:1.0,
                    second.ts
                    #EXT-X-ENDLIST
                    """);
            if (path is "/first.ts" or "/second.ts")
            {
                if (Interlocked.Increment(ref started) == 2)
                    bothStarted.TrySetResult();
                await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return Bytes(path == "/first.ts" ? "FIRST"u8.ToArray() : "SECOND"u8.ToArray());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "out.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/vod.m3u8")], output, new() { Remux = false });

        Assert.True(result.Success, result.Error);
        Assert.Equal("FIRSTSECOND"u8.ToArray(), await File.ReadAllBytesAsync(output));
        Assert.Equal(["out.ts"], Directory.GetFileSystemEntries(dir.FullName).Select(Path.GetFileName));
    }

    [Fact]
    public async Task DecryptsConcurrentVodSegmentsInOrderAndFetchesKeyOnce()
    {
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var iv = new byte[16];
        iv[15] = 3;
        var firstPlain = "first-plaintext"u8.ToArray();
        var secondPlain = "second-plaintext"u8.ToArray();
        var firstEncrypted = Encrypt(firstPlain, key, iv);
        var secondEncrypted = Encrypt(secondPlain, key, iv);

        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var keyRequests = 0;
        var handler = new FakeHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/vod.m3u8")
                return Text("""
                    #EXTM3U
                    #EXT-X-MEDIA-SEQUENCE:0
                    #EXT-X-KEY:METHOD=AES-128,URI="key.bin",IV=0x00000000000000000000000000000003
                    #EXTINF:1.0,
                    first.ts
                    #EXTINF:1.0,
                    second.ts
                    #EXT-X-ENDLIST
                    """);
            if (path == "/key.bin")
            {
                Interlocked.Increment(ref keyRequests);
                return Bytes(key);
            }
            if (path is "/first.ts" or "/second.ts")
            {
                if (Interlocked.Increment(ref started) == 2)
                    bothStarted.TrySetResult();
                await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return Bytes(path == "/first.ts" ? firstEncrypted : secondEncrypted);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "out.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/vod.m3u8")], output, new() { Remux = false });

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, keyRequests);
        Assert.Equal(firstPlain.Concat(secondPlain).ToArray(), await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task VodHlsConcurrentDownloadStillEnforcesMaxBytes()
    {
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/vod.m3u8")
                return Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    one.ts
                    #EXTINF:1.0,
                    two.ts
                    #EXTINF:1.0,
                    three.ts
                    #EXT-X-ENDLIST
                    """);
            return path is "/one.ts" or "/two.ts" or "/three.ts"
                ? Bytes("12345678"u8.ToArray())
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "too-big.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/vod.m3u8")], output, new() { Remux = false, MaxBytes = 10 });

        Assert.False(result.Success);
        Assert.Contains("size limit", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
    }

    [Fact]
    public async Task VodHlsConcurrentDownloadStopsReadingAtSharedMaxBytes()
    {
        var totalRead = 0;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/vod.m3u8")
                return Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    one.ts
                    #EXTINF:1.0,
                    two.ts
                    #EXTINF:1.0,
                    three.ts
                    #EXTINF:1.0,
                    four.ts
                    #EXT-X-ENDLIST
                    """);
            if (path is "/one.ts" or "/two.ts" or "/three.ts" or "/four.ts")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ByteCountingStream(new byte[64], n => Interlocked.Add(ref totalRead, n)))
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "too-big.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/vod.m3u8")], output, new() { Remux = false, MaxBytes = 200 });

        Assert.False(result.Success);
        Assert.Contains("size limit", result.Error, StringComparison.OrdinalIgnoreCase);
        // The playlist fits, so the segments hit the shared 200-byte budget. Each of the 4 workers may
        // read at most one extra byte to discover the limit, instead of streaming its own 200 bytes.
        Assert.InRange(Volatile.Read(ref totalRead), 201, 204);
        Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
    }

    [Fact]
    public void SelectBestVariantStillAppliesHeightFilterAfterCodecFallback()
    {
        HlsVariant[] variants =
        [
            new(new("https://example.com/av1-4k.m3u8"), 500, "av01", 2160),
            new(new("https://example.com/vp9-1080.m3u8"), 300, "vp09", 1080),
            new(new("https://example.com/av1-720.m3u8"), 400, "av01", 720)
        ];

        Assert.Equal("https://example.com/av1-720.m3u8",
            DirectHlsPlaylist.SelectBestVariant(variants, maxHeight: 1080, allowAv1: false, allowVp9: false)!
                .Uri.AbsoluteUri);
        Assert.Equal("https://example.com/av1-4k.m3u8",
            DirectHlsPlaylist.SelectBestVariant(variants, maxHeight: 500, allowAv1: false, allowVp9: false)!
                .Uri.AbsoluteUri);
    }

    [Fact]
    public void ParsesPlaylistWithCrlfBomAndTieBreaksLikeBefore()
    {
        byte[] bomPlaylist = [0xEF, 0xBB, 0xBF, (byte)' ', (byte)'\r', (byte)'\n', .. "#EXTM3U"u8];
        Assert.True(DirectHlsPlaylist.LooksLikePlaylist(bomPlaylist));
        Assert.False(DirectHlsPlaylist.LooksLikePlaylist("<html>"u8));
        Assert.False(DirectHlsPlaylist.LooksLikePlaylist("\uFEFF  <html>"));

        const string media = "#EXTM3U\r\n" +
                             "#EXT-X-MEDIA-SEQUENCE:5\r\n" +
                             "#EXT-X-KEY:METHOD=AES-128,URI=\"k.key\",IV=0x01\r\n" +
                             "#EXT-X-MAP:URI=\"init.mp4\",BYTERANGE=\"10@0\"\r\n" +
                             "#EXT-X-BYTERANGE:20@5\r\n" +
                             "#EXTINF:2.5,\r\n" +
                             "a.ts\r\n" +
                             "#EXT-X-BYTERANGE:20\r\n" +
                             "#EXTINF:2.5,\r\n" +
                             "a.ts\r\n" +
                             "#EXT-X-ENDLIST";
        var baseUri = new Uri("https://example.com/hls/index.m3u8");
        var info = DirectHlsPlaylist.ParseMediaPlaylistInfo(media, baseUri);

        Assert.True(info.IsVod);
        Assert.Equal(2, info.Segments.Count);
        Assert.Equal(5, info.Segments[0].MediaSequence);
        Assert.Equal(6, info.Segments[1].MediaSequence);
        Assert.Equal(new HlsByteRange(20, 5), info.Segments[0].ByteRange);
        Assert.Equal(new HlsByteRange(20, 25), info.Segments[1].ByteRange);
        Assert.Equal(new HlsByteRange(10, 0), info.Segments[0].MapByteRange);
        Assert.Equal(1, info.Segments[0].Key!.Iv![15]);
        Assert.Equal(2.5, info.Segments[1].Duration);

        HlsVariant[] variants =
        [
            new(new("https://example.com/av1.m3u8"), 100, "av01.0.08M.08", 1080),
            new(new("https://example.com/h264.m3u8"), 100, "avc1.640028", 720),
            new(new("https://example.com/low.m3u8"), 50, "avc1.640028", 1080)
        ];
        Assert.Equal("https://example.com/av1.m3u8", DirectHlsPlaylist.SelectBestVariant(variants)!.Uri.AbsoluteUri);
        Assert.Equal("https://example.com/h264.m3u8",
            DirectHlsPlaylist.SelectBestVariant(variants, allowAv1: false)!.Uri.AbsoluteUri);
        Assert.Equal("https://example.com/av1.m3u8",
            DirectHlsPlaylist.SelectBestVariant(variants, maxHeight: 600)!.Uri.AbsoluteUri);

        HlsVariant[] onlyAv1 =
        [
            new(new("https://example.com/one.m3u8"), 10, "av01", 1080),
            new(new("https://example.com/two.m3u8"), 20, "av01", 1080)
        ];
        Assert.Equal("https://example.com/two.m3u8",
            DirectHlsPlaylist.SelectBestVariant(onlyAv1, allowAv1: false)!.Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ProgressStreamTimesOutRepeatedlyWithoutAllocatingPerReadAndThrottlesReports()
    {
        var inner = new ScriptedReadStream("abcd"u8.ToArray());
        await using (var stream = new ProgressStream(inner, 4, _ => { }, TimeSpan.FromMilliseconds(100)))
        {
            var buffer = new byte[2];
            Assert.Equal(2, await stream.ReadAsync(buffer.AsMemory()));
            inner.ReadDelay = TimeSpan.FromSeconds(10);
            await Assert.ThrowsAsync<TimeoutException>(async () =>
            {
                var read = await stream.ReadAsync(new byte[2]);
                Assert.Fail($"Unexpected read: {read}");
            });
        }

        var payload = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        var inner2 = new ScriptedReadStream(payload);
        var values = new List<double>();
        await using (var stream = new ProgressStream(inner2, payload.Length, values.Add, TimeSpan.FromSeconds(5)))
        {
            var buffer = new byte[101];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)) > 0)
                total += read;
            Assert.Equal(payload.Length, total);
        }

        Assert.InRange(values.Count, 2, 110);
        Assert.Equal(1.0, values[^1]);
        for (var i = 1; i < values.Count; i++)
            Assert.True(values[i] >= values[i - 1], $"progress decreased at {i}");
    }

    [Fact]
    public async Task ProgressStreamPropagatesCallerCancellationRatherThanTimeout()
    {
        var inner = new ScriptedReadStream("x"u8.ToArray()) { ReadDelay = TimeSpan.FromSeconds(10) };
        await using var stream = new ProgressStream(inner, 1, _ => { }, TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var read = await stream.ReadAsync(new byte[1], cts.Token);
            Assert.Fail($"Unexpected read: {read}");
        });
    }

    [Fact]
    public async Task SafeCopyStillEnforcesByteCeilingAndCopiesFullPayload()
    {
        var payload = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7)).ToArray();
        using (var source = new MemoryStream(payload))
        using (var destination = new MemoryStream())
        {
            Assert.False(await SafeCopy.TryCopyAsync(source, destination, 100_000));
            Assert.InRange(destination.Length, 1, 100_000);
            Assert.Equal(payload[..(int)destination.Length], destination.ToArray());
        }

        using (var source = new MemoryStream(payload))
        using (var destination = new MemoryStream())
        {
            Assert.True(await SafeCopy.TryCopyAsync(source, destination, payload.Length));
            Assert.Equal(payload, destination.ToArray());
        }

        using (var source = new MemoryStream(payload))
        using (var destination = new MemoryStream())
        {
            Assert.True(await SafeCopy.TryCopyAsync(source, destination, 0));
            Assert.Equal(payload, destination.ToArray());
        }
    }

    [Fact]
    public async Task HtmlEscapedUrlsStillNormalizeInSinglePass()
    {
        const string html = """
            <html><head><title>Escaped</title></head><body>
            <script>
            var a = "https:\u002F\u002Fcdn.example\u002Fclip.mp4";
            var b = "https:\/\/cdn.example\/other.mp4";
            var c = "https:\u0026x=1\u003D2";
            </script>
            </body></html>
            """;
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        });
        var resolver = new NativeMediaResolver(new HttpClient(handler));

        var media = await resolver.ResolveAsync("https://example.com/page", UrlType.Other, "escaped");

        Assert.NotNull(media);
        Assert.Equal("https://cdn.example/clip.mp4", media.DirectUrl);
        Assert.Contains(media.Formats, format => format.Url == "https://cdn.example/other.mp4");
    }

    [Fact]
    public async Task NicoHandlerParsesIdsWithQueryAndRejectsLookalikeHosts()
    {
        var handler = new NicoVideoHandler();
        Assert.False(handler.CanHandle(new Uri("https://evil-nicovideo.jp/watch/sm9")));
        Assert.True(handler.CanHandle(new Uri("https://live.nicovideo.jp/watch/lv123")));

        const string url = "https://www.nicovideo.jp/watch/sm9?foo=bar#hash";
        var info = await handler.GetVideoInfo(url, new Uri(url), false);
        Assert.Equal("sm9", info!.VideoId);

        const string shortUrl = "https://nico.ms/sm10?x=1#y";
        var shortInfo = await handler.GetVideoInfo(shortUrl, new Uri(shortUrl), false);
        Assert.Equal("sm10", shortInfo!.VideoId);
    }

    [Fact]
    public async Task RewritersReparseOnlyWhenTheUrlChanges()
    {
        const string url =
            "https://ksync.arcanescripts.com/custom/redir-url?Paste%20the%20YouTube%20Link%20after%20the%20colon:" +
            "https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3Dabc123";
        Assert.Equal("https://www.youtube.com/watch?v=abc123", await SiteHandlerRegistry.ApplyRewrites(url));
    }

    private static byte[] Encrypt(byte[] plaintext, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        return encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
    }

    private static HttpResponseMessage Text(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/vnd.apple.mpegurl") };

    private static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class FakeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public FakeHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
            : this((request, ct) => Task.FromResult(handler(request, ct)))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class ByteCountingStream(byte[] data, Action<int> onRead) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_position >= data.Length || buffer.Length == 0)
                return 0;
            buffer.Span[0] = data[_position++];
            onRead(1);
            return 1;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ScriptedReadStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public TimeSpan ReadDelay { get; set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (ReadDelay > TimeSpan.Zero)
                await Task.Delay(ReadDelay, cancellationToken);
            return await _inner.ReadAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
