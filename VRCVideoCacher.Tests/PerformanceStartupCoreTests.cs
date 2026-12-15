using System.Security.Cryptography;
using System.Text;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Tests;

public sealed class PerformanceStartupCoreTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), $"vvc-perf-tests-{Guid.NewGuid():N}");

    public PerformanceStartupCoreTests()
    {
        Directory.CreateDirectory(_root);
    }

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
    public void StubHashMatchesEmbeddedResourceAndIsCached()
    {
        foreach (var linuxStub in new[] { false, true })
        {
            using var stream = Program.GetYtDlpStub(linuxStub);
            var expected = Convert.ToBase64String(SHA256.HashData(stream));
            var first = Program.GetYtdlpHash(linuxStub);
            var second = Program.GetYtdlpHash(linuxStub);
            Assert.Equal(expected, first);
            Assert.Same(first, second);
        }
    }

    [Fact]
    public void StreamedFileHashMatchesInMemoryHash()
    {
        var bytes = new byte[128 * 1024];
        Random.Shared.NextBytes(bytes);
        var path = Path.Join(_root, "hash.bin");
        File.WriteAllBytes(path, bytes);
        Assert.Equal(Program.ComputeBinaryContentHash(bytes), Program.ComputeFileContentHash(path));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.1", false)]
    [InlineData("", "", false)]
    [InlineData("1.0.0", "", false)]
    [InlineData("1.0.0", null, false)]
    [InlineData(null, "1.0.0", false)]
    public void InstalledBinaryVerificationOnlyNeededWhenRecordedMatchesLatest(string? recorded, string? latest, bool expected) =>
        Assert.Equal(expected, ToolManager.ShouldVerifyInstalledBinary(recorded, latest));

    [Fact]
    public void SafePreCacheFileNameRejectsTraversalAndSeparators()
    {
        var root = Path.Join(_root, "cache");
        Assert.True(BulkPreCache.IsSafeFileName("video.mp4", root));
        Assert.False(BulkPreCache.IsSafeFileName(Path.Join("..", "video.mp4"), root));
        Assert.False(BulkPreCache.IsSafeFileName(Path.Join("sub", "video.mp4"), root));
        Assert.False(BulkPreCache.IsSafeFileName("..", root));
        Assert.False(BulkPreCache.IsSafeFileName(".", root));
        Assert.False(BulkPreCache.IsSafeFileName("", root));
    }

    [Fact]
    public async Task LargeCookieStoreRoundTripsAndNoOpLoadOrFlushDoesNotRewrite()
    {
        var storePath = Path.Join(_root, "cookies.dat");
        var legacyPath = Path.Join(_root, "youtube_cookies.txt");
        var lines = new StringBuilder("# Netscape HTTP Cookie File\n");
        for (var i = 0; i < 200; i++)
            lines.Append($".youtube.com\tTRUE\t/\tTRUE\t{1893456000 + i}\tname{i}\tvalue{i}=x\n");
        lines.Append("#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t0\tLOGIN_INFO\ttoken=with=equals\n");
        lines.Append("www.youtube.com\tFALSE\t/watch\tFALSE\t4102444800\tSAPISID\tvalue\twith\ttabs\n");

        await using (var store = new CookieStore(storePath, legacyPath, TimeSpan.FromHours(1)))
        {
            await store.ReplaceFromNetscapeAsync(lines.ToString());
            Assert.True(await store.FlushAsync());
            Assert.Equal(202, store.Cookies.Length);
            Assert.True(store.IsValid);
            var tabs = Assert.Single(store.Cookies, cookie => cookie.Name == "SAPISID");
            Assert.Equal("value\twith\ttabs", tabs.Value);
        }

        var before = await File.ReadAllBytesAsync(storePath);
        await using (var reader = new CookieStore(storePath, legacyPath, TimeSpan.FromHours(1)))
        {
            Assert.True(await reader.LoadAsync());
            Assert.Equal(202, reader.Cookies.Length);
            Assert.False(reader.IsDirty);
            Assert.True(await reader.FlushAsync());
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(storePath));
    }
}
