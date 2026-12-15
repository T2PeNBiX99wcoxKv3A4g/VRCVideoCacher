using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Tests;

public class HlsLiveAudioTests
{
    private const string MasterWithAudio = """
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English, US",LANGUAGE="en",DEFAULT=NO,AUTOSELECT=YES,URI="audio/en.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Japanese",LANGUAGE="ja",DEFAULT=YES,AUTOSELECT=YES,URI="audio/ja.m3u8"
        #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="English",LANGUAGE="en",URI="subs/en.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="alt",NAME="Commentary",DEFAULT=NO,AUTOSELECT=NO,URI="alt/commentary.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud"
        video/index.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.64001f,mp4a.40.2",AUDIO="alt"
        low/index.m3u8
        """;

    [Fact]
    public void ParsesAudioRenditionsAndSelectsByPreference()
    {
        var playlist = MasterWithAudio.ReplaceLineEndings("\r\n");
        var baseUri = new Uri("https://example.com/hls/master.m3u8");

        var variants = DirectHlsPlaylist.ParseMasterPlaylist(playlist, baseUri);
        var renditions = DirectHlsPlaylist.ParseAudioRenditions(playlist, baseUri);

        Assert.Equal(2, variants.Count);
        Assert.Equal("aud", variants[0].AudioGroup);
        Assert.Equal("alt", variants[1].AudioGroup);
        Assert.Equal(3, renditions.Count);
        Assert.Equal("English, US", renditions[0].Name);
        Assert.Equal("https://example.com/hls/audio/en.m3u8", renditions[0].Uri!.AbsoluteUri);
        Assert.True(renditions[1].Default);

        var preferred = DirectHlsPlaylist.SelectAudioRendition(renditions, "aud", "en");
        Assert.Equal("Japanese", preferred!.Name);

        var noPreferred = DirectHlsPlaylist.SelectAudioRendition(renditions, "aud");
        Assert.Equal("Japanese", noPreferred!.Name);

        var alt = DirectHlsPlaylist.SelectAudioRendition(renditions, "alt");
        Assert.Equal("Commentary", alt!.Name);
        Assert.Equal("https://example.com/hls/alt/commentary.m3u8", alt.Uri!.AbsoluteUri);
    }

    [Fact]
    public void SelectsAutoSelectLanguageFirstWithUriAndInBandAudio()
    {
        var baseUri = new Uri("https://example.com/hls/master.m3u8");
        const string autoPlaylist = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="g",NAME="English",LANGUAGE="en",DEFAULT=NO,AUTOSELECT=YES,URI="en.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="g",NAME="French",LANGUAGE="fr",DEFAULT=NO,AUTOSELECT=YES,URI="fr.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="g",NAME="German",LANGUAGE="de",DEFAULT=NO,AUTOSELECT=NO,URI="de.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=1000,AUDIO="g"
            video.m3u8
            """;
        var autoRenditions = DirectHlsPlaylist.ParseAudioRenditions(autoPlaylist, baseUri);
        Assert.Equal("French",
            DirectHlsPlaylist.SelectAudioRendition(autoRenditions, "g", "fr")!.Name);
        Assert.Equal("English",
            DirectHlsPlaylist.SelectAudioRendition(autoRenditions, "g")!.Name);

        const string languagePlaylist = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="g",NAME="English",LANGUAGE="en",DEFAULT=NO,AUTOSELECT=NO,URI="en.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="g",NAME="French",LANGUAGE="fr-FR",DEFAULT=NO,AUTOSELECT=NO,URI="fr.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=1000,AUDIO="g"
            video.m3u8
            """;
        var languageRenditions = DirectHlsPlaylist.ParseAudioRenditions(languagePlaylist, baseUri);
        Assert.Equal("French",
            DirectHlsPlaylist.SelectAudioRendition(languageRenditions, "g", "fr")!.Name);

        const string inBandPlaylist = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="mux",NAME="Muxed",DEFAULT=YES,AUTOSELECT=YES
            #EXT-X-STREAM-INF:BANDWIDTH=1000,AUDIO="mux"
            video.m3u8
            """;
        var inBand = DirectHlsPlaylist.SelectAudioRendition(
            DirectHlsPlaylist.ParseAudioRenditions(inBandPlaylist, baseUri), "mux");
        Assert.NotNull(inBand);
        Assert.Null(inBand.Uri);

        HlsAudioRendition[] skipNoUri =
        [
            new("g", "Muxed", "en", false, false, null),
            new("g", "English", "en", false, false, new Uri("https://example.com/en.m3u8"))
        ];
        Assert.Equal("English", DirectHlsPlaylist.SelectAudioRendition(skipNoUri, "g")!.Name);
    }

    [Fact]
    public void ParsesMediaPlaylistLiveFlags()
    {
        var baseUri = new Uri("https://example.com/live/index.m3u8");
        var live = DirectHlsPlaylist.ParseMediaPlaylistInfo("""
            #EXTM3U
            #EXT-X-TARGETDURATION:4
            #EXT-X-MEDIA-SEQUENCE:5
            #EXTINF:4.0,
            a.ts
            """, baseUri);
        Assert.False(live.IsVod);
        Assert.False(live.IsEndList);
        Assert.Equal(4, live.TargetDuration);
        Assert.Equal(TimeSpan.FromSeconds(4), DirectHlsPlaylist.GetLiveRefreshInterval(live.TargetDuration));

        var ended = DirectHlsPlaylist.ParseMediaPlaylistInfo("""
            #EXTM3U
            #EXTINF:1.0,
            a.ts
            #EXT-X-ENDLIST
            """, baseUri);
        Assert.True(ended.IsVod);
        Assert.True(ended.IsEndList);

        var vod = DirectHlsPlaylist.ParseMediaPlaylistInfo("""
            #EXTM3U
            #EXT-X-PLAYLIST-TYPE:VOD
            #EXTINF:1.0,
            a.ts
            """, baseUri);
        Assert.True(vod.IsVod);
        Assert.True(DirectHlsPlaylist.ParseMediaPlaylistInfo("#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:1,\na.m4s",
            baseUri).HasInitMap);
    }

    [Fact]
    public void BuildsMultiInputMergeArguments()
    {
        var args = DirectMediaDownloader.BuildMergeArgs(
            ["video.mp4", "audio.m4a", "extra.m4a"], "out file.mp4");
        Assert.Equal(
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", "video.mp4", "-i", "audio.m4a", "-i", "extra.m4a",
                "-c", "copy", "out file.mp4"
            ],
            args);
    }

    [Fact]
    public async Task MergesSeparateAudioRendition()
    {
        var videoBytes = "video-segments"u8.ToArray();
        var audioBytes = "audio-segments"u8.ToArray();
        var requests = new ConcurrentQueue<string>();
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue(path);
            return path switch
            {
                "/hls/master.m3u8" => Text(MasterWithAudio),
                "/hls/video/index.m3u8" => Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    v1.ts
                    #EXTINF:1.0,
                    v2.ts
                    #EXT-X-ENDLIST
                    """),
                "/hls/audio/ja.m3u8" => Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    a1.aac
                    #EXTINF:1.0,
                    a2.aac
                    #EXT-X-ENDLIST
                    """),
                "/hls/video/v1.ts" => Bytes(videoBytes[..5]),
                "/hls/video/v2.ts" => Bytes(videoBytes[5..]),
                "/hls/audio/a1.aac" => Bytes(audioBytes[..5]),
                "/hls/audio/a2.aac" => Bytes(audioBytes[5..]),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var dir = new TempDir();
        var stub = CreateStubFfmpeg(dir.FullName, out var logPath);
        var output = Path.Join(dir.FullName, "merged.mp4");

        var result = await new DirectMediaDownloader(new HttpClient(handler), stub)
            .DownloadAsync([new("https://example.com/hls/master.m3u8")], output,
                new() { LiveRefreshInterval = TimeSpan.Zero });

        Assert.True(result.Success, result.Error);
        Assert.Equal(videoBytes.Length + audioBytes.Length, result.BytesWritten);
        Assert.Equal(videoBytes.Concat(audioBytes).ToArray(), await File.ReadAllBytesAsync(output));
        Assert.Contains("/hls/video/index.m3u8", requests);
        Assert.Contains("/hls/audio/ja.m3u8", requests);
        Assert.Contains("/hls/video/v1.ts", requests);
        Assert.Contains("/hls/audio/a1.aac", requests);
        Assert.Contains("/hls/audio/a2.aac", requests);

        var log = await File.ReadAllTextAsync(logPath);
        var videoIndex = log.IndexOf("source_0.ts", StringComparison.Ordinal);
        var audioIndex = log.IndexOf("source_0.audio.aac", StringComparison.Ordinal);
        Assert.True(videoIndex >= 0, log);
        Assert.True(audioIndex > videoIndex, log);
        Assert.Contains("copy", log);
    }

    [Fact]
    public async Task SeparateAudioHonorsPreferredLanguageAndInBandHasNoMerge()
    {
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/hls/master.m3u8" => Text("""
                    #EXTM3U
                    #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",LANGUAGE="en",DEFAULT=NO,AUTOSELECT=YES,URI="audio/en.m3u8"
                    #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Japanese",LANGUAGE="ja",DEFAULT=NO,AUTOSELECT=YES,URI="audio/ja.m3u8"
                    #EXT-X-STREAM-INF:BANDWIDTH=2000000,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud"
                    video/index.m3u8
                    """),
                "/hls/video/index.m3u8" or "/hls/audio/en.m3u8" => Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    s.ts
                    #EXT-X-ENDLIST
                    """),
                "/hls/video/s.ts" => Bytes("video"u8.ToArray()),
                "/hls/audio/s.ts" => Bytes("audio"u8.ToArray()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var dir = new TempDir();
        var stub = CreateStubFfmpeg(dir.FullName, out _);
        var output = Path.Join(dir.FullName, "en.mp4");
        var result = await new DirectMediaDownloader(new HttpClient(handler), stub)
            .DownloadAsync([new("https://example.com/hls/master.m3u8")], output,
                new() { DubLanguage = "en", LiveRefreshInterval = TimeSpan.Zero });
        Assert.True(result.Success, result.Error);
        Assert.Equal("videoaudio"u8.ToArray(), await File.ReadAllBytesAsync(output));

        var inBandRequests = new ConcurrentQueue<string>();
        var inBandHandler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            inBandRequests.Enqueue(path);
            return path switch
            {
                "/mux.m3u8" => Text("""
                    #EXTM3U
                    #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="mux",NAME="Muxed",DEFAULT=YES,AUTOSELECT=YES
                    #EXT-X-STREAM-INF:BANDWIDTH=1000,AUDIO="mux"
                    video.m3u8
                    """),
                "/video.m3u8" => Text("""
                    #EXTM3U
                    #EXTINF:1.0,
                    only.ts
                    #EXT-X-ENDLIST
                    """),
                "/only.ts" => Bytes("muxed"u8.ToArray()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var muxedOutput = Path.Join(dir.FullName, "muxed.ts");
        var muxed = await new DirectMediaDownloader(new HttpClient(inBandHandler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/mux.m3u8")], muxedOutput,
                new() { Remux = false });
        Assert.True(muxed.Success, muxed.Error);
        Assert.Equal("muxed"u8.ToArray(), await File.ReadAllBytesAsync(muxedOutput));
        Assert.DoesNotContain(inBandRequests, path => path.Contains("audio", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SeparateFmp4AudioWithMapAndAes128Decrypts()
    {
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var iv = new byte[16];
        iv[15] = 9;
        var audioPlain = "fmp4-audio-plain"u8.ToArray();
        byte[] audioEncrypted;
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var encryptor = aes.CreateEncryptor();
            audioEncrypted = encryptor.TransformFinalBlock(audioPlain, 0, audioPlain.Length);
        }

        long? mapRange = null;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/hls/video/init-v.mp4")
                mapRange = request.Headers.Range?.Ranges.FirstOrDefault()?.From;
            return path switch
            {
                "/hls/master.m3u8" => Text("""
                    #EXTM3U
                    #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",LANGUAGE="en",DEFAULT=YES,AUTOSELECT=YES,URI="audio/en.m3u8"
                    #EXT-X-STREAM-INF:BANDWIDTH=2000000,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud"
                    video/index.m3u8
                    """),
                "/hls/video/index.m3u8" => Text("""
                    #EXTM3U
                    #EXT-X-MAP:URI="init-v.mp4",BYTERANGE="4@0"
                    #EXTINF:1.0,
                    v1.m4s
                    #EXT-X-ENDLIST
                    """),
                "/hls/audio/en.m3u8" => Text("""
                    #EXTM3U
                    #EXT-X-MAP:URI="init-a.mp4"
                    #EXT-X-KEY:METHOD=AES-128,URI="key.bin",IV=0x00000000000000000000000000000009
                    #EXTINF:1.0,
                    a1.m4s
                    #EXT-X-ENDLIST
                    """),
                "/hls/video/init-v.mp4" => Bytes("VINI"u8.ToArray()),
                "/hls/video/v1.m4s" => Bytes("VSEG"u8.ToArray()),
                "/hls/audio/init-a.mp4" => Bytes("AINI"u8.ToArray()),
                "/hls/audio/key.bin" => Bytes(key),
                "/hls/audio/a1.m4s" => Bytes(audioEncrypted),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var dir = new TempDir();
        var stub = CreateStubFfmpeg(dir.FullName, out var logPath);
        var output = Path.Join(dir.FullName, "fmp4.mp4");

        var result = await new DirectMediaDownloader(new HttpClient(handler), stub)
            .DownloadAsync([new("https://example.com/hls/master.m3u8")], output,
                new() { LiveRefreshInterval = TimeSpan.Zero });

        var expected = "VINIVSEGAINI"u8.ToArray().Concat(audioPlain).ToArray();
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(0, mapRange);

        var log = await File.ReadAllTextAsync(logPath);
        Assert.Contains("source_0.mp4", log);
        Assert.Contains("source_0.audio.m4a", log);
    }

    [Fact]
    public async Task ReloadsLivePlaylistAcrossPollsDeduplicatesAndStopsAtEndList()
    {
        const string poll1 = """
            #EXTM3U
            #EXT-X-TARGETDURATION:1
            #EXT-X-MEDIA-SEQUENCE:10
            #EXTINF:1.0,
            seg10.ts
            #EXTINF:1.0,
            seg11.ts
            """;
        const string poll2Same = poll1;
        const string poll3Ended = """
            #EXTM3U
            #EXT-X-TARGETDURATION:1
            #EXT-X-MEDIA-SEQUENCE:11
            #EXTINF:1.0,
            seg11.ts
            #EXTINF:1.0,
            seg12.ts
            #EXT-X-ENDLIST
            """;
        string[] polls = [poll1, poll2Same, poll3Ended];
        var playlistRequests = 0;
        var segmentRequests = new ConcurrentDictionary<string, int>();
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/live.m3u8")
            {
                var index = Interlocked.Increment(ref playlistRequests) - 1;
                return Text(polls[Math.Min(index, polls.Length - 1)]);
            }
            segmentRequests.AddOrUpdate(path, 1, (_, count) => count + 1);
            return path switch
            {
                "/seg10.ts" => Bytes("10"u8.ToArray()),
                "/seg11.ts" => Bytes("11"u8.ToArray()),
                "/seg12.ts" => Bytes("12"u8.ToArray()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "live.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/live.m3u8")], output,
                new() { Remux = false, LiveRefreshInterval = TimeSpan.Zero, MaxLiveDuration = TimeSpan.FromSeconds(30) });

        Assert.True(result.Success, result.Error);
        Assert.Equal("101112"u8.ToArray(), await File.ReadAllBytesAsync(output));
        Assert.Equal(3, playlistRequests);
        Assert.Equal(1, segmentRequests["/seg10.ts"]);
        Assert.Equal(1, segmentRequests["/seg11.ts"]);
        Assert.Equal(1, segmentRequests["/seg12.ts"]);
    }

    [Fact]
    public async Task LivePlaylistSkipsMissingSegmentAndUsesSlidingWindow()
    {
        const string poll1 = """
            #EXTM3U
            #EXT-X-TARGETDURATION:1
            #EXT-X-MEDIA-SEQUENCE:1
            #EXTINF:1.0,
            seg1.ts
            #EXTINF:1.0,
            seg2.ts
            """;
        const string poll2 = """
            #EXTM3U
            #EXT-X-TARGETDURATION:1
            #EXT-X-MEDIA-SEQUENCE:2
            #EXTINF:1.0,
            seg2.ts
            #EXTINF:1.0,
            seg3.ts
            #EXT-X-ENDLIST
            """;
        var polls = 0;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/live.m3u8" => Text(Interlocked.Increment(ref polls) == 1 ? poll1 : poll2),
                "/seg1.ts" => Bytes("one"u8.ToArray()),
                "/seg2.ts" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "/seg3.ts" => Bytes("three"u8.ToArray()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "live.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/live.m3u8")], output,
                new() { Remux = false, LiveRefreshInterval = TimeSpan.Zero, MaxLiveDuration = TimeSpan.FromSeconds(30) });

        Assert.True(result.Success, result.Error);
        Assert.Equal("onethree"u8.ToArray(), await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task LivePlaylistStopsAtMaxLiveDurationWithoutEndList()
    {
        var playlistRequests = 0;
        var segmentRequests = 0;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/live.m3u8")
            {
                Interlocked.Increment(ref playlistRequests);
                return Text("""
                    #EXTM3U
                    #EXT-X-TARGETDURATION:1
                    #EXT-X-MEDIA-SEQUENCE:1
                    #EXTINF:1.0,
                    only.ts
                    """);
            }
            Interlocked.Increment(ref segmentRequests);
            return Bytes("only"u8.ToArray());
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "bounded.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/live.m3u8")], output,
                new()
                {
                    Remux = false,
                    LiveRefreshInterval = TimeSpan.FromMilliseconds(5),
                    MaxLiveDuration = TimeSpan.FromMilliseconds(60)
                });

        Assert.True(result.Success, result.Error);
        Assert.Equal("only"u8.ToArray(), await File.ReadAllBytesAsync(output));
        Assert.Equal(1, segmentRequests);
        Assert.InRange(playlistRequests, 2, 100);
    }

    [Fact]
    public async Task LivePlaylistZeroDurationOnlyDownloadsInitialPlaylist()
    {
        var playlistRequests = 0;
        var handler = new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/live.m3u8")
            {
                Interlocked.Increment(ref playlistRequests);
                return Text("""
                    #EXTM3U
                    #EXT-X-TARGETDURATION:1
                    #EXTINF:1.0,
                    only.ts
                    """);
            }
            return Bytes("initial"u8.ToArray());
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "initial.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/live.m3u8")], output,
                new() { Remux = false, MaxLiveDuration = TimeSpan.Zero });

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, playlistRequests);
        Assert.Equal("initial"u8.ToArray(), await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task LivePlaylistStopsOnVodPlaylistTypeWithoutEndList()
    {
        var playlistRequests = 0;
        var handler = new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/vod.m3u8")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            playlistRequests++;
            return Text("""
                #EXTM3U
                #EXT-X-PLAYLIST-TYPE:VOD
                #EXTINF:1.0,
                only.ts
                """);
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "vod.ts");
        var result = await new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
            .DownloadAsync([new("https://example.com/vod.m3u8")], output,
                new() { Remux = false, LiveRefreshInterval = TimeSpan.Zero });
        // Segment request is intentionally unhandled (404) because VOD must not skip missing segments.
        Assert.False(result.Success);
        Assert.Equal(1, playlistRequests);
    }

    [Fact]
    public async Task LivePlaylistStopsOnCancellation()
    {
        using var cts = new CancellationTokenSource();
        var playlistRequests = 0;
        var handler = new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/live.m3u8")
            {
                if (Interlocked.Increment(ref playlistRequests) == 2) cts.Cancel();
                return Text("""
                    #EXTM3U
                    #EXT-X-TARGETDURATION:1
                    #EXTINF:1.0,
                    only.ts
                    """);
            }
            return Bytes("only"u8.ToArray());
        });

        using var dir = new TempDir();
        var output = Path.Join(dir.FullName, "cancelled.ts");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DirectMediaDownloader(new HttpClient(handler), "missing-ffmpeg")
                .DownloadAsync([new("https://example.com/live.m3u8")], output,
                    new()
                    {
                        Remux = false,
                        LiveRefreshInterval = TimeSpan.FromMilliseconds(10),
                        MaxLiveDuration = TimeSpan.FromMinutes(1)
                    }, ct: cts.Token));

        Assert.False(File.Exists(output));
        Assert.Equal(2, playlistRequests);
    }

    [Fact]
    public async Task TwoLiveSourcesDownloadConcurrentlyAndRespectMaxBytes()
    {
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var handler = new FakeHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is "/video.m3u8" or "/audio.m3u8")
            {
                if (Interlocked.Increment(ref started) == 2) handshake.TrySetResult();
                await handshake.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return Text(path == "/video.m3u8"
                    ? """
                      #EXTM3U
                      #EXTINF:1.0,
                      v.bin
                      #EXT-X-ENDLIST
                      """
                    : """
                      #EXTM3U
                      #EXTINF:1.0,
                      a.bin
                      #EXT-X-ENDLIST
                      """);
            }
            return path switch
            {
                "/v.bin" => Bytes("v-seg"u8.ToArray()),
                "/a.bin" => Bytes("a-seg"u8.ToArray()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var dir = new TempDir();
        var stub = CreateStubFfmpeg(dir.FullName, out _);
        var output = Path.Join(dir.FullName, "concurrent.mp4");
        var result = await new DirectMediaDownloader(new HttpClient(handler), stub)
            .DownloadAsync(
                [new("https://example.com/video.m3u8"), new("https://example.com/audio.m3u8")],
                output,
                new() { LiveRefreshInterval = TimeSpan.Zero, MaxLiveDuration = TimeSpan.FromSeconds(30) });

        Assert.True(result.Success, result.Error);
        Assert.Equal("v-sega-seg"u8.ToArray(), await File.ReadAllBytesAsync(output));

        var tooBigOutput = Path.Join(dir.FullName, "too-big.mp4");
        var tooBig = await new DirectMediaDownloader(new HttpClient(handler), stub)
            .DownloadAsync(
                [new("https://example.com/video.m3u8"), new("https://example.com/audio.m3u8")],
                tooBigOutput,
                new()
                {
                    MaxBytes = 8,
                    LiveRefreshInterval = TimeSpan.Zero,
                    MaxLiveDuration = TimeSpan.FromSeconds(30)
                });
        Assert.False(tooBig.Success);
        Assert.Contains("size limit", tooBig.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(tooBigOutput));
    }

    private static HttpResponseMessage Text(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/vnd.apple.mpegurl") };

    private static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static string CreateStubFfmpeg(string dir, out string logPath)
    {
        logPath = Path.Join(dir, "ffmpeg-args.txt");
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Join(dir, "stub-ffmpeg.cmd");
            File.WriteAllText(path, $"""
                @echo off
                setlocal
                set "src1=%~6"
                set "src2=%~8"
                for %%a in (%*) do set "last=%%~a"
                copy /b "%src1%"+"%src2%" "%last%" >nul
                >>"{logPath}" echo %*
                exit /b 0
                """.ReplaceLineEndings("\r\n"));
            return path;
        }

        var script = Path.Join(dir, "stub-ffmpeg.sh");
        File.WriteAllText(script, $"""
            #!/bin/sh
            printf '%s\n' "$*" >> "{logPath}"
            out=
            in1=
            in2=
            prev=
            for a in "$@"; do
                if [ "$prev" = "-i" ]; then
                    if [ -z "$in1" ]; then in1="$a"; else in2="$a"; fi
                fi
                prev="$a"
                out="$a"
            done
            if [ -n "$in2" ]; then cat "$in1" "$in2" > "$out"; else cat "$in1" > "$out"; fi
            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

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
}
