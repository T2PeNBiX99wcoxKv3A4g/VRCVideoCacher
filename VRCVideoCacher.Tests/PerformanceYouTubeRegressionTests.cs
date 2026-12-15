using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Services.YouTube;

namespace VRCVideoCacher.Tests;

public class PerformanceYouTubeRegressionTests
{
    [Fact]
    public void GetQueryValueMatchesParseQueryOnEdgeCases()
    {
        var cases = new (string? Url, string Name, string? Expected)[]
        {
            (null, "n", null),
            ("https://example.test/watch", "n", null),
            ("https://example.test/watch?n=abc", "n", "abc"),
            ("https://example.test/watch?a=1&n=solved%20x+1&n=last", "n", "last"),
            ("https://example.test/watch?na=1&n=first&n=second#frag", "n", "second"),
            ("https://example.test/watch?n#frag", "n", ""),
            ("https://example.test/watch?&&a=1&&", "a", "1"),
            ("https://example.test/watch?%6e=encoded", "n", "encoded"),
            ("https://example.test/watch?na&n", "n", ""),
            ("https://example.test/watch?na=1", "n", null)
        };

        foreach (var (url, name, expected) in cases)
        {
            Assert.Equal(expected, YouTubeUrlHelpers.GetQueryValue(url, name));
            if (string.IsNullOrEmpty(url))
                continue;
            var question = url.IndexOf('?');
            if (question < 0)
                continue;
            var query = url[(question + 1)..];
            var hash = query.IndexOf('#');
            if (hash >= 0)
                query = query[..hash];
            Assert.Equal(YouTubeUrlHelpers.ParseQuery(query).GetValueOrDefault(name),
                YouTubeUrlHelpers.GetQueryValue(url, name));
        }
    }

    [Fact]
    public void SegmentIndexLookupsMatchLinearPrefixSumBehavior()
    {
        var durations = new long[] { 5000, 6000, 2000 };
        var index = new SegmentIndex { DurationsMs = durations };

        Assert.Equal(13000, index.TotalDurationMs);
        Assert.Equal(3, index.Count);
        Assert.Equal(4.5, index.FfmpegSegmentSeconds);
        Assert.Equal(0, index.StartMsOf(-1));
        Assert.Equal(0, index.StartMsOf(0));
        Assert.Equal(5000, index.StartMsOf(1));
        Assert.Equal(11000, index.StartMsOf(2));
        Assert.Equal(13000, index.StartMsOf(3));
        Assert.Equal(13000, index.StartMsOf(99));

        var samples = new long[] { -100, 0, 1, 4999, 5000, 5001, 10999, 11000, 11001, 12999, 13000, 999999 };
        foreach (var sample in samples)
            Assert.Equal(NaiveIndexAt(durations, sample), index.IndexAt(sample));

        var empty = new SegmentIndex { DurationsMs = [] };
        Assert.Equal(0, empty.TotalDurationMs);
        Assert.Equal(0, empty.IndexAt(0));
        Assert.Equal(0, empty.StartMsOf(5));
    }

    [Fact]
    public async Task UmpReaderReadsVarintsAndPayloadsAcrossSingleByteReads()
    {
        var payload300 = Enumerable.Range(0, 300).Select(i => (byte)(i % 251)).ToArray();
        var parts = new (int Id, byte[] Payload)[]
        {
            (20, [1, 2, 3]),
            (21, payload300),
            (500, [9, 8, 7, 6])
        };
        var wire = parts.SelectMany(part => EncodeUmpPart(part.Id, part.Payload)).ToArray();

        var decoded = new List<(int Id, byte[] Payload)>();
        await foreach (var part in UmpReader.ReadPartsAsync(new OneByteReadStream(wire), CancellationToken.None))
            decoded.Add((part.PartId, part.Payload));

        Assert.Equal(parts.Length, decoded.Count);
        for (var i = 0; i < parts.Length; i++)
        {
            Assert.Equal(parts[i].Id, decoded[i].Id);
            Assert.Equal(parts[i].Payload, decoded[i].Payload);
        }

        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
        {
            await foreach (var _ in UmpReader.ReadPartsAsync(new MemoryStream([20, 5, 1, 2]), CancellationToken.None))
            {
            }
        });
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
        {
            await foreach (var _ in UmpReader.ReadPartsAsync(new MemoryStream([20]), CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public void SplitMediaPayloadParsesHeaderVarintAndPayloadSlice()
    {
        var payload = new byte[] { 0xAC, 0x02, 9, 8, 7 };
        var (headerId, data) = UmpReader.SplitMediaPayload(payload);
        Assert.Equal(300u, headerId);
        Assert.Equal(new byte[] { 9, 8, 7 }, data.ToArray());

        var (emptyId, emptyData) = UmpReader.SplitMediaPayload([1]);
        Assert.Equal(1u, emptyId);
        Assert.True(emptyData.IsEmpty);

        Assert.Throws<InvalidDataException>(() => UmpReader.SplitMediaPayload([0x80]));
    }

    [Fact]
    public async Task SabrClientStreamsFragmentsToOutputsAndCallbacksWithoutLoss()
    {
        const int videoItag = 137;
        const int audioItag = 140;
        var videoSidx = CreateSidxBox(5000);
        var audioSidx = CreateSidxBox(5000);
        byte[] videoMedia = [0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4];
        byte[] audioMedia = [0xAA, 0xBB, 0xCC];

        var wire = new List<byte>();
        AddPart(wire, 42, EncodeFormatInit(videoItag, 1, 5000, 5000, 1000));
        AddPart(wire, 42, EncodeFormatInit(audioItag, 1, 5000, 5000, 1000));
        AddPart(wire, 20, EncodeMediaHeader(10, true, 0, 0, 0, videoItag, videoSidx.Length));
        AddPart(wire, 21, EncodeMediaPayload(10, videoSidx));
        AddPart(wire, 22, EncodeProtobufVarint(10));
        AddPart(wire, 20, EncodeMediaHeader(11, false, 1, 0, 5000, videoItag, videoMedia.Length));
        AddPart(wire, 21, EncodeMediaPayload(11, videoMedia));
        AddPart(wire, 22, EncodeProtobufVarint(11));
        AddPart(wire, 20, EncodeMediaHeader(12, true, 0, 0, 0, audioItag, audioSidx.Length));
        AddPart(wire, 21, EncodeMediaPayload(12, audioSidx));
        AddPart(wire, 22, EncodeProtobufVarint(12));
        AddPart(wire, 20, EncodeMediaHeader(13, false, 1, 0, 5000, audioItag, audioMedia.Length));
        AddPart(wire, 21, EncodeMediaPayload(13, audioMedia));
        AddPart(wire, 22, EncodeProtobufVarint(13));

        var responseBytes = wire.ToArray();
        var handler = new FakeHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(responseBytes)
            }));
        var source = new SabrSource
        {
            VideoId = YouTubeTestFixtures.VideoId,
            AbrStreamingUrl = "https://example.test/videoplayback",
            UstreamerConfig = "VVM",
            PoToken = "UE9U",
            ClientInfo = new() { ClientName = 1, ClientVersion = "2.20260101.00.00" },
            AudioFormat = new() { Itag = audioItag },
            VideoFormat = new() { Itag = videoItag }
        };
        var fragments = new List<(SabrSegment Segment, byte[] Data)>();
        var client = new SabrClient(new HttpClient(handler), source,
            new Serilog.LoggerConfiguration().CreateLogger())
        {
            OnFragment = (segment, data) =>
            {
                fragments.Add((segment, data.ToArray()));
                return Task.CompletedTask;
            }
        };
        await using var audioOut = new MemoryStream();
        await using var videoOut = new MemoryStream();

        await client.DownloadAsync(audioOut, videoOut, 0);

        var videoIndex = await client.SegmentIndexAsync;
        var audioIndex = await client.AudioSegmentIndexAsync;
        Assert.Equal(1, videoIndex.Count);
        Assert.Equal(5000, videoIndex.TotalDurationMs);
        Assert.Equal(1, audioIndex.Count);
        Assert.Equal(videoSidx.Concat(videoMedia).ToArray(), videoOut.ToArray());
        Assert.Equal(audioSidx.Concat(audioMedia).ToArray(), audioOut.ToArray());
        Assert.Equal(4, fragments.Count);
        Assert.Equal((true, true, 0L), (fragments[0].Segment.IsVideo,
            fragments[0].Segment.IsInit, fragments[0].Segment.SequenceNumber));
        Assert.Equal(videoSidx, fragments[0].Data);
        Assert.Equal((true, false, 1L), (fragments[1].Segment.IsVideo,
            fragments[1].Segment.IsInit, fragments[1].Segment.SequenceNumber));
        Assert.Equal(videoMedia, fragments[1].Data);
        Assert.Equal((false, true, 0L), (fragments[2].Segment.IsVideo,
            fragments[2].Segment.IsInit, fragments[2].Segment.SequenceNumber));
        Assert.Equal(audioSidx, fragments[2].Data);
        Assert.Equal((false, false, 1L), (fragments[3].Segment.IsVideo,
            fragments[3].Segment.IsInit, fragments[3].Segment.SequenceNumber));
        Assert.Equal(audioMedia, fragments[3].Data);
    }

    [Fact]
    public async Task YouTubeClientDoesNotRepeatPoTokenRequestAfterNullResult()
    {
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson));
            if (request.Method == HttpMethod.Get && url.Contains("/s/player/"))
                return Task.FromResult(FakeHttpHandler.Text(YouTubeTestFixtures.PlayerJs));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var pot = new NullPotProvider();
        var client = new YouTubeClient(new HttpClient(handler), new FakeCookieProvider(), pot,
            new FakeJsSolver());

        var media = await client.GetMediaAsync(YouTubeTestFixtures.VideoId);

        Assert.Null(media.PoToken);
        Assert.Single(pot.Requests);
    }

    [Fact]
    public async Task YouTubeClientFetchesPlayerJsOnceWhenExtractionsOverlap()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredPlayerJs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playerJsRequests = 0;
        var watchRequests = 0;
        var handler = new FakeHttpHandler(async (request, _, ct) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
            {
                Interlocked.Increment(ref watchRequests);
                return FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml);
            }
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return FakeHttpHandler.Json(YouTubeTestFixtures.PlayerResponseJson);
            if (request.Method == HttpMethod.Get && url.EndsWith("/base.js", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref playerJsRequests);
                enteredPlayerJs.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return FakeHttpHandler.Text(YouTubeTestFixtures.PlayerJs);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var client = new YouTubeClient(new HttpClient(handler), jsSolver: new FakeJsSolver());

        var first = client.GetMediaAsync(YouTubeTestFixtures.VideoId);
        var second = client.GetMediaAsync(YouTubeTestFixtures.VideoId);
        await enteredPlayerJs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref watchRequests) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await Task.Delay(100);
        release.TrySetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, Volatile.Read(ref playerJsRequests));
        Assert.All(results, media => Assert.Equal(YouTubeTestFixtures.VideoId, media.Id));
    }

    [Fact]
    public async Task YouTubeClientCachesHlsMasterPlaylistAcrossLegacySelectorFallback()
    {
        const string playerResponse = """
            {
              "responseContext": { "visitorData": "CgtWaXNpdG9yLTEyMyIs" },
              "playabilityStatus": { "status": "OK" },
              "videoDetails": { "videoId": "dQw4w9WgXcQ", "title": "HLS Only" },
              "streamingData": {
                "formats": [
                  {
                    "itag": 137,
                    "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=137&expire=1",
                    "mimeType": "video/mp4; codecs=\"avc1.640028\"",
                    "width": 1920,
                    "height": 1080,
                    "vcodec": "avc1.640028",
                    "acodec": "none"
                  }
                ],
                "hlsManifestUrl": "https://manifest.googlevideo.com/api/manifest/hls_variant/itag/0/index.m3u8"
              }
            }
            """;
        var manifestRequests = 0;
        var handler = new FakeHttpHandler((request, _, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/watch?v="))
                return Task.FromResult(FakeHttpHandler.Html(YouTubeTestFixtures.WatchPageHtml));
            if (request.Method == HttpMethod.Post && url.Contains("/youtubei/v1/player"))
                return Task.FromResult(FakeHttpHandler.Json(playerResponse));
            if (request.Method == HttpMethod.Get && url.Contains("/s/player/"))
                return Task.FromResult(FakeHttpHandler.Text(YouTubeTestFixtures.PlayerJs));
            if (request.Method == HttpMethod.Get && url.Contains("manifest.googlevideo.com"))
            {
                Interlocked.Increment(ref manifestRequests);
                return Task.FromResult(FakeHttpHandler.Text(YouTubeTestFixtures.HlsMasterPlaylist));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var client = new YouTubeClient(new HttpClient(handler));

        var (url, success) = await client.GetLegacyStreamUrlAsync(YouTubeTestFixtures.VideoId,
            avPro: true, maxHeight: 144);

        Assert.False(success);
        Assert.Equal(string.Empty, url);
        Assert.Equal(1, Volatile.Read(ref manifestRequests));
    }

    [Fact]
    public async Task YouTubeJsSolverRunsInParallelAndCleansPerRunDirectories()
    {
        var runtime = new TestJsRuntime();
        var solver = new YouTubeJsChallengeSolver(runtime);
        var requests = new List<YouTubeJsRequest> { new("n", ["challenge-a"]) };

        var results = await Task.WhenAll(
            solver.SolveAsync("player-one", requests),
            solver.SolveAsync("player-two", requests));

        Assert.All(results, result =>
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal("N:challenge-a", result.Responses[0].Data?["challenge-a"]);
        });
        var directories = runtime.ScriptDirectories.Distinct().ToList();
        Assert.Equal(2, directories.Count);
        Assert.All(directories, dir => Assert.False(Directory.Exists(dir)));
    }

    [Fact]
    public void YouTubeMediaParserDerivesCodecsFromMimeType()
    {
        var response = JObject.Parse("""
            {
              "playabilityStatus": { "status": "OK" },
              "videoDetails": { "videoId": "dQw4w9WgXcQ", "title": "Mime Only" },
              "streamingData": {
                "formats": [
                  {
                    "itag": 18,
                    "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=18&expire=1",
                    "mimeType": "video/mp4; codecs=\"avc1.42001E, mp4a.40.2\""
                  }
                ]
              }
            }
            """);
        var media = YouTubeMediaParser.Parse(YouTubeTestFixtures.VideoId, response);
        var format = Assert.Single(media.Formats);

        Assert.Equal("mp4", format.Ext);
        Assert.Equal("avc1.42001E", format.VCodec);
        Assert.Equal("mp4a.40.2", format.ACodec);
        Assert.True(format.IsCombined);
    }

    private static int NaiveIndexAt(IReadOnlyList<long> durations, long timeMs)
    {
        long start = 0;
        for (var i = 0; i < durations.Count; i++)
        {
            start += durations[i];
            if (timeMs < start)
                return i;
        }

        return Math.Max(0, durations.Count - 1);
    }

    private static byte[] EncodeUmpPart(int partId, byte[] payload)
    {
        var result = new List<byte>();
        result.AddRange(EncodeUmpVarint(partId));
        result.AddRange(EncodeUmpVarint(payload.Length));
        result.AddRange(payload);
        return result.ToArray();
    }

    private static byte[] EncodeUmpVarint(long value)
    {
        if (value < 128)
            return [(byte)value];
        if (value < 1L << 14)
            return [(byte)(0x80 | (value & 0x3F)), (byte)(value >> 6)];
        if (value < 1L << 21)
            return [(byte)(0xC0 | (value & 0x1F)), (byte)((value >> 5) & 0xFF), (byte)(value >> 13)];
        if (value < 1L << 28)
            return
            [
                (byte)(0xE0 | (value & 0x0F)), (byte)((value >> 4) & 0xFF), (byte)((value >> 12) & 0xFF),
                (byte)(value >> 20)
            ];
        return
        [
            0xF0, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24), (byte)(value >> 32)
        ];
    }

    private static void AddPart(List<byte> wire, int partId, byte[] payload) =>
        wire.AddRange(EncodeUmpPart(partId, payload));

    private static byte[] EncodeProtobufVarint(ulong value)
    {
        var result = new List<byte>();
        while (value >= 0x80)
        {
            result.Add((byte)(value | 0x80));
            value >>= 7;
        }

        result.Add((byte)value);
        return result.ToArray();
    }

    private static byte[] FieldVarint(int field, ulong value) =>
        [.. EncodeProtobufVarint((ulong)(field << 3)), .. EncodeProtobufVarint(value)];

    private static byte[] FieldBytes(int field, byte[] value) =>
    [
        .. EncodeProtobufVarint((ulong)((field << 3) | 2)), .. EncodeProtobufVarint((ulong)value.Length),
        .. value
    ];

    private static byte[] EncodeFormatId(int itag) => FieldVarint(1, (ulong)itag);

    private static byte[] EncodeFormatInit(int itag, long totalSegments, long endTimeMs, long durationTicks,
        int timescale) =>
    [
        .. FieldBytes(2, EncodeFormatId(itag)),
        .. FieldVarint(3, (ulong)endTimeMs),
        .. FieldVarint(4, (ulong)totalSegments),
        .. FieldVarint(9, (ulong)durationTicks),
        .. FieldVarint(10, (ulong)timescale)
    ];

    private static byte[] EncodeMediaHeader(uint headerId, bool isInit, long sequence, long startMs,
        long durationMs, int itag, int contentLength) =>
    [
        .. FieldVarint(1, headerId),
        .. FieldVarint(8, isInit ? 1UL : 0UL),
        .. FieldVarint(9, (ulong)sequence),
        .. FieldVarint(11, (ulong)startMs),
        .. FieldVarint(12, (ulong)durationMs),
        .. FieldBytes(13, EncodeFormatId(itag)),
        .. FieldVarint(14, (ulong)contentLength)
    ];

    private static byte[] EncodeMediaPayload(uint headerId, byte[] data) =>
        [.. EncodeProtobufVarint(headerId), .. data];

    private static byte[] CreateSidxBox(uint durationMs)
    {
        const int payloadSize = 36;
        var box = new byte[8 + payloadSize];
        BinaryPrimitives.WriteUInt32BigEndian(box, 8 + payloadSize);
        "sidx"u8.CopyTo(box.AsSpan(4));
        box[8] = 0; // version
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(12), 1); // reference_ID
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(16), 1000); // timescale
        BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(30), 1); // reference_count
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(36), durationMs);
        return box;
    }

    private sealed class OneByteReadStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length || count <= 0)
                return 0;
            buffer[offset] = data[_position++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length || buffer.Length <= 0)
                return ValueTask.FromResult(0);
            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NullPotProvider : IYouTubePotProvider
    {
        public List<YouTubePotRequest> Requests { get; } = [];

        public Task<YouTubePotResult?> GetPoTokenAsync(YouTubePotRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult<YouTubePotResult?>(null);
        }
    }

    private sealed class TestJsRuntime : IJsRuntime
    {
        public JsRuntimeInfo Info { get; } = new(JsRuntimeKind.Node, "fake-node");
        public ConcurrentQueue<string> ScriptDirectories { get; } = new();

        public ProcessStartInfo CreateStartInfo(JsRunRequest request) =>
            throw new NotSupportedException();

        public async Task<JsRunResult> RunAsync(JsRunRequest request, CancellationToken ct = default)
        {
            var dir = Path.GetDirectoryName(request.ScriptPath)!;
            ScriptDirectories.Enqueue(dir);
            var script = await File.ReadAllTextAsync(request.ScriptPath, ct);
            if (!script.Contains("jsc.default(JSON.parse(input))", StringComparison.Ordinal))
                return new(1, string.Empty, "unexpected solver script");
            var lib = await File.ReadAllTextAsync(Path.Join(dir, "lib.mjs"), ct);
            var meriyah = await File.ReadAllTextAsync(Path.Join(dir, "meriyah.mjs"), ct);
            var astring = await File.ReadAllTextAsync(Path.Join(dir, "astring.mjs"), ct);
            if (lib.Length == 0 || meriyah.Length == 0 || astring.Length == 0)
                return new(1, string.Empty, "missing solver module");

            var payload = JObject.Parse(request.Stdin!);
            var responses = new JArray();
            foreach (var requestJson in (JArray)payload["requests"]!)
            {
                var type = requestJson["type"]?.Value<string>();
                var data = new JObject();
                foreach (var challenge in (JArray)requestJson["challenges"]!)
                {
                    var value = challenge.Value<string>()!;
                    data[value] = type == "sig" ? "SIG" : $"N:{value}";
                }

                responses.Add(new JObject { ["type"] = "result", ["data"] = data });
            }

            var output = new JObject { ["type"] = "result", ["responses"] = responses };
            return new(0, $"solver log line\n\n   {output.ToString(Newtonsoft.Json.Formatting.None)}   \n\n",
                string.Empty);
        }
    }
}
