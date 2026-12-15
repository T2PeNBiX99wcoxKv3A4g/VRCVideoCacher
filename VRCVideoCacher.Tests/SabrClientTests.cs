using System.Net;
using Serilog;
using VRCVideoCacher.Services.Sabr;

namespace VRCVideoCacher.Tests;

public class SabrClientTests
{
    [Fact]
    public async Task StallAfterAttestationRejectionReportsPoTokenCause()
    {
        var requests = 0;
        var handler = new FakeHttpHandler((_, _, _) =>
        {
            requests++;
            // First two responses demand fresh attestation; the next ones carry no media.
            var payload = requests <= 2 ? new byte[] { 58, 2, 8, 3 } : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            });
        });
        var source = new SabrSource
        {
            VideoId = "dQw4w9WgXcQ",
            AbrStreamingUrl = "https://example.test/videoplayback",
            UstreamerConfig = "VVM",
            ClientInfo = new() { ClientName = 1, ClientVersion = "2.20260101.00.00" },
            AudioFormat = new() { Itag = 140 },
            VideoFormat = new() { Itag = 137 },
            PoToken = "UE9U"
        };
        var reloads = 0;
        var client = new SabrClient(new HttpClient(handler), source, new LoggerConfiguration().CreateLogger(),
            _ =>
            {
                reloads++;
                return Task.FromResult(source);
            });

        var error = await Assert.ThrowsAsync<SabrException>(() =>
            client.DownloadAsync(Stream.Null, Stream.Null, 0));

        Assert.Contains("PO token", error.Message);
        Assert.Equal(2, reloads);
        Assert.True(requests >= 3);
    }
}
