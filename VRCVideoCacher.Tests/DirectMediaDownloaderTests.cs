using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Tests;

public class DirectMediaDownloaderTests
{
    [Fact]
    public async Task DownloadsDirectFileReportsProgressAndSendsHeaders()
    {
        var payload = Enumerable.Range(0, 100_000).Select(i => (byte)(i % 251)).ToArray();
        string? seenHeader = null;
        string? seenCookie = null;

        await using var server = new LocalHttpServer(async (request, response) =>
        {
            if (request.Url!.AbsolutePath == "/video.mp4")
            {
                seenHeader = request.Headers["X-Test-Header"];
                seenCookie = request.Headers["Cookie"];
                response.ContentType = "video/mp4";
                response.ContentLength64 = payload.Length;
                await response.OutputStream.WriteAsync(payload);
                return;
            }
            response.StatusCode = 404;
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "nested", "video.mp4");
        var progress = new ProgressRecorder();
        var source = new MediaSource(
            $"{server.BaseUrl}video.mp4",
            new Dictionary<string, string> { ["X-Test-Header"] = "hello" },
            _ => Task.FromResult<string?>("cookie=value"));

        var result = await new DirectMediaDownloader(ffmpegPath: "missing-ffmpeg")
            .DownloadAsync([source], output, new() { Remux = false }, progress);

        Assert.True(result.Success, result.Error);
        Assert.Equal(payload.Length, result.BytesWritten);
        Assert.Equal("hello", seenHeader);
        Assert.Contains("cookie=value", seenCookie);
        Assert.Equal(payload, await File.ReadAllBytesAsync(output));
        Assert.Contains(progress.Values, p => p is > 0 and <= 1);
        Assert.Equal(1, progress.Values.Last(), 3);
    }

    [Fact]
    public async Task RefusesContentLengthOverLimitAndCleansUp()
    {
        var payload = new byte[1000];
        await using var server = new LocalHttpServer(async (_, response) =>
        {
            response.ContentLength64 = payload.Length;
            await response.OutputStream.WriteAsync(payload);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "too-big.mp4");
        var result = await new DirectMediaDownloader(ffmpegPath: "missing-ffmpeg")
            .DownloadAsync([new($"{server.BaseUrl}big.mp4")], output, new() { Remux = false, MaxBytes = 500 });

        Assert.False(result.Success);
        Assert.Contains("size limit", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
    }

    [Fact]
    public async Task RefusesStreamingResponseOverLimitWithoutContentLength()
    {
        var payload = new byte[1000];
        await using var server = new LocalHttpServer(async (_, response) =>
        {
            response.SendChunked = true;
            await response.OutputStream.WriteAsync(payload);
            await response.OutputStream.FlushAsync();
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "too-big.mp4");
        var result = await new DirectMediaDownloader(ffmpegPath: "missing-ffmpeg")
            .DownloadAsync([new($"{server.BaseUrl}stream.mp4")], output, new() { Remux = false, MaxBytes = 500 });

        Assert.False(result.Success);
        Assert.Contains("size limit", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
    }

    [Fact]
    public async Task CleansUpTempOutputWhenServerFails()
    {
        await using var server = new LocalHttpServer((_, response) =>
        {
            response.StatusCode = 404;
            return Task.CompletedTask;
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "missing.mp4");
        var result = await new DirectMediaDownloader(ffmpegPath: "missing-ffmpeg")
            .DownloadAsync([new($"{server.BaseUrl}missing.mp4")], output, new() { Remux = false });

        Assert.False(result.Success);
        Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
    }

    [Fact]
    public async Task TwoSourcesFailCleanlyWhenFfmpegIsMissing()
    {
        await using var server = new LocalHttpServer(async (request, response) =>
        {
            var data = request.Url!.AbsolutePath == "/video.mp4" ? new byte[3456] : new byte[1234];
            response.ContentLength64 = data.Length;
            await response.OutputStream.WriteAsync(data);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "merged.mp4");
        var result = await new DirectMediaDownloader(ffmpegPath: Path.Join(dir.FullName, "no-ffmpeg.exe"))
            .DownloadAsync(
                [new($"{server.BaseUrl}video.mp4"), new($"{server.BaseUrl}audio.m4a")],
                output,
                new());

        Assert.False(result.Success);
        Assert.Contains("ffmpeg", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFileSystemEntries(dir.FullName));
    }

    [Fact]
    public void BuildsRemuxAndMergeArgumentsAsSingleArguments()
    {
        var weirdOutput = "out \"quoted\" & spaced.mp4";
        var remux = DirectMediaDownloader.BuildRemuxArgs("input file.mp4", weirdOutput);
        Assert.Equal(
            ["-y", "-hide_banner", "-loglevel", "error", "-i", "input file.mp4", "-c", "copy", weirdOutput],
            remux);

        var merge = DirectMediaDownloader.BuildMergeArgs("video.mp4", "audio.m4a", weirdOutput);
        Assert.Equal(
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", "video.mp4", "-i", "audio.m4a", "-c", "copy", weirdOutput
            ],
            merge);
        Assert.Contains(weirdOutput, merge);
    }

    [Fact]
    public void ParsesMasterPlaylistAndSelectsBestVariant()
    {
        const string playlist = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1280x720,CODECS="avc1.64001f,mp4a.40.2"
            low/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=9000000,RESOLUTION=1920x1080,CODECS="av01.0.08M.08,mp4a.40.2"
            high-av1/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS="avc1.640028,mp4a.40.2"
            high-h264/index.m3u8
            """;
        var baseUri = new Uri("https://example.com/hls/master.m3u8");

        var variants = DirectHlsPlaylist.ParseMasterPlaylist(playlist, baseUri);

        Assert.Equal(3, variants.Count);
        Assert.Equal("https://example.com/hls/high-h264/index.m3u8",
            DirectHlsPlaylist.SelectBestVariant(variants, allowAv1: false)!.Uri.AbsoluteUri);
        Assert.Equal("https://example.com/hls/high-av1/index.m3u8",
            DirectHlsPlaylist.SelectBestVariant(variants)!.Uri.AbsoluteUri);
        var capped = DirectHlsPlaylist.SelectBestVariant(variants, maxHeight: 720);
        Assert.Equal(720, capped!.Height);
        Assert.Equal(4000000, capped.Bandwidth);
    }

    [Fact]
    public void ParsesMediaPlaylistWithKeyMapAndByteRanges()
    {
        const string playlist = """
            #EXTM3U
            #EXT-X-MEDIA-SEQUENCE:10
            #EXT-X-KEY:METHOD=AES-128,URI="keys/1.key",IV=0x0000000000000000000000000000000A
            #EXT-X-MAP:URI="init.mp4",BYTERANGE="100@0"
            #EXTINF:4.5,
            seg/a.ts
            #EXT-X-BYTERANGE:50@200
            #EXTINF:3.0,
            seg/a.ts
            #EXT-X-BYTERANGE:50
            #EXTINF:2.0,
            seg/a.ts
            #EXT-X-KEY:METHOD=NONE
            #EXTINF:1.0,
            seg/b.ts
            """;
        var baseUri = new Uri("https://example.com/hls/media/index.m3u8");

        var segments = DirectHlsPlaylist.ParseMediaPlaylist(playlist, baseUri);

        Assert.Equal(4, segments.Count);
        Assert.Equal(10, segments[0].MediaSequence);
        Assert.Equal(13, segments[3].MediaSequence);
        Assert.Equal(4.5, segments[0].Duration);
        Assert.Equal("https://example.com/hls/media/seg/a.ts", segments[0].Uri.AbsoluteUri);
        Assert.Equal("https://example.com/hls/media/init.mp4", segments[0].MapUri!.AbsoluteUri);
        Assert.Equal(new HlsByteRange(100, 0), segments[0].MapByteRange);
        Assert.Equal("https://example.com/hls/media/keys/1.key", segments[0].Key!.Uri!.AbsoluteUri);
        Assert.Equal("AES-128", segments[0].Key!.Method);
        Assert.Equal(10, segments[0].Key!.Iv![15]);
        Assert.Equal(new HlsByteRange(50, 200), segments[1].ByteRange);
        Assert.Equal(new HlsByteRange(50, 250), segments[2].ByteRange);
        Assert.Null(segments[3].Key);
    }

    [Fact]
    public void ParsesIvAndBuildsDefaultIvFromSequence()
    {
        Assert.True(DirectHlsPlaylist.TryParseIv("0x0102", out var iv));
        Assert.Equal(16, iv!.Length);
        Assert.Equal(0x01, iv[14]);
        Assert.Equal(0x02, iv[15]);
        Assert.False(DirectHlsPlaylist.TryParseIv("0xZZ", out _));
        Assert.False(DirectHlsPlaylist.TryParseIv("not-hex", out _));

        var defaultIv = DirectHlsPlaylist.ResolveIv(null, 0x0102030405060708);
        Assert.Equal(16, defaultIv.Length);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, defaultIv[8..]);
    }

    [Fact]
    public async Task DownloadsClearHlsPlaylistAndConcatenatesSegments()
    {
        var first = "first-segment"u8.ToArray();
        var second = "second-segment"u8.ToArray();
        await using var server = new LocalHttpServer(async (request, response) =>
        {
            switch (request.Url!.AbsolutePath)
            {
                case "/master.m3u8":
                    await WriteTextAsync(response,
                        """
                        #EXTM3U
                        #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.64001f"
                        low/index.m3u8
                        #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,CODECS="avc1.640028"
                        high/index.m3u8
                        """);
                    return;
                case "/low/index.m3u8":
                    await WriteTextAsync(response,
                        """
                        #EXTM3U
                        #EXTINF:1.0,
                        seg1.ts
                        #EXTINF:1.0,
                        seg2.ts
                        #EXT-X-ENDLIST
                        """);
                    return;
                case "/low/seg1.ts":
                    await WriteBytesAsync(response, first);
                    return;
                case "/low/seg2.ts":
                    await WriteBytesAsync(response, second);
                    return;
                default:
                    response.StatusCode = 404;
                    return;
            }
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "hls.mp4");
        var result = await new DirectMediaDownloader(ffmpegPath: "missing-ffmpeg")
            .DownloadAsync([new($"{server.BaseUrl}master.m3u8")], output,
                new() { Remux = false, MaxHeight = 720 });

        Assert.True(result.Success, result.Error);
        Assert.Equal(second.Length + first.Length, result.BytesWritten);
        var expected = first.Concat(second).ToArray();
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task DownloadsAes128EncryptedHlsSegment()
    {
        var plaintext = Encoding.UTF8.GetBytes(new string('x', 1000));
        var key = new byte[16];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
        var iv = new byte[16];
        iv[15] = 7;

        byte[] encrypted;
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var encryptor = aes.CreateEncryptor();
            encrypted = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
        }

        await using var server = new LocalHttpServer(async (request, response) =>
        {
            switch (request.Url!.AbsolutePath)
            {
                case "/enc.m3u8":
                    await WriteTextAsync(response,
                        """
                        #EXTM3U
                        #EXT-X-MEDIA-SEQUENCE:0
                        #EXT-X-KEY:METHOD=AES-128,URI="key.bin",IV=0x00000000000000000000000000000007
                        #EXTINF:1.0,
                        seg.ts
                        #EXT-X-ENDLIST
                        """);
                    return;
                case "/key.bin":
                    await WriteBytesAsync(response, key);
                    return;
                case "/seg.ts":
                    await WriteBytesAsync(response, encrypted);
                    return;
                default:
                    response.StatusCode = 404;
                    return;
            }
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "decrypted.ts");
        var result = await new DirectMediaDownloader(ffmpegPath: "missing-ffmpeg")
            .DownloadAsync([new($"{server.BaseUrl}enc.m3u8")], output, new() { Remux = false });

        Assert.True(result.Success, result.Error);
        Assert.Equal(plaintext, await File.ReadAllBytesAsync(output));
    }

    private static async Task WriteTextAsync(HttpListenerResponse response, string text) =>
        await WriteBytesAsync(response, Encoding.UTF8.GetBytes(text));

    private static async Task WriteBytesAsync(HttpListenerResponse response, byte[] bytes)
    {
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    private sealed class ProgressRecorder : IProgress<double>
    {
        public ConcurrentQueue<double> Values { get; } = new();

        public void Report(double value) => Values.Enqueue(value);
    }

    private sealed class LocalHttpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public LocalHttpServer(Func<HttpListenerRequest, HttpListenerResponse, Task> handler)
        {
            var port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync();
                    }
                    catch (Exception) when (_cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await handler(context.Request, context.Response);
                        }
                        catch
                        {
                            try
                            {
                                context.Response.Abort();
                            }
                            catch
                            {
                                // The response is already gone.
                            }
                        }
                        finally
                        {
                            try
                            {
                                context.Response.Close();
                            }
                            catch
                            {
                                // The response is already closed.
                            }
                        }
                    });
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            _listener.Close();
            await _loop;
            _cts.Dispose();
        }

        private static int GetFreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }
    }
}
