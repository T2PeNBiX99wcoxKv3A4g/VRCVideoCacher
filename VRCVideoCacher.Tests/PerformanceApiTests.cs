using VRCVideoCacher.API;
using VRCVideoCacher.Database;
using VRCVideoCacher.Database.Models;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.ViewModels;

namespace VRCVideoCacher.Tests;

public class PerformanceApiTests
{
    [Fact]
    public void FilterCookiesKeepsOrdinaryAndShortLinesAndDropsStLines()
    {
        var input = string.Join('\n',
            "domain\tTRUE\t/\tFALSE\t0\tLOGIN_INFO\tvalue",
            ".youtube.com\tTRUE\t/\tTRUE\t0\tST-something\tvalue",
            "short\tline",
            "domain\tTRUE\t/\tFALSE\t0\tlower-st\tvalue",
            "");

        var expected = string.Join('\n',
            "domain\tTRUE\t/\tFALSE\t0\tLOGIN_INFO\tvalue",
            "short\tline",
            "domain\tTRUE\t/\tFALSE\t0\tlower-st\tvalue",
            "");

        Assert.Equal(expected, ApiController.FilterCookies(input));
        Assert.Equal(string.Empty, ApiController.FilterCookies(string.Empty));
        Assert.Equal(string.Empty,
            ApiController.FilterCookies("a\tb\tc\td\te\tST-only\tvalue"));
        Assert.Equal("a\tb\tc\td\te\tf\tg\r\nh",
            ApiController.FilterCookies("a\tb\tc\td\te\tf\tg\r\nh"));
    }

    [Theory]
    [InlineData("[id] hello", "hello")]
    [InlineData("[]hello", "hello")]
    [InlineData("[id]\t  hello", "hello")]
    [InlineData("[id] ", "")]
    [InlineData("[id]", "")]
    [InlineData("plain", "plain")]
    [InlineData("", "")]
    [InlineData("[broken\n] hello", "[broken\n] hello")]
    public void StripRequestIdPrefixMatchesLeadingBracketPrefixRemoval(string input, string expected) =>
        Assert.Equal(expected, WebServerLogger.StripRequestIdPrefix(input));

    [Theory]
    [InlineData("/hls/session/seg.ts 200 OK", true)]
    [InlineData("/nico/id/seg.ts 206 Partial Content", true)]
    [InlineData("/hls/x 304", true)]
    [InlineData("/hls/x 404", true)]
    [InlineData("/hls/x 500", false)]
    [InlineData("/api/getvideo 200 OK", false)]
    [InlineData("/hls/x", false)]
    public void HlsStreamFetchClassificationIsUnchanged(string message, bool expected) =>
        Assert.Equal(expected, WebServerLogger.IsHlsStreamFetch(message));

    [Theory]
    [InlineData("sm9", true)]
    [InlineData("SM9", true)]
    [InlineData("nm123", true)]
    [InlineData("so123", true)]
    [InlineData("lv123", true)]
    [InlineData("LV123", true)]
    [InlineData("yt123", false)]
    [InlineData("", false)]
    public void NicoIdPrefixValidationIsCaseInsensitive(string id, bool expected) =>
        Assert.Equal(expected, NicoVideoApiService.Instance.IsValidVideoId(id));

    [Theory]
    [InlineData("lv123", true)]
    [InlineData("LV123", true)]
    [InlineData("sm123", false)]
    [InlineData("", false)]
    public void NicoLiveIdValidationIsCaseInsensitive(string id, bool expected) =>
        Assert.Equal(expected, NicoVideoApiService.Instance.IsValidLiveId(id));

    [Fact]
    public async Task VideoInfoCacheWritePreservesExistingValuesAndFillsMissingOnes()
    {
        var id = $"perf-{Guid.NewGuid():N}";
        await DatabaseManager.AddVideoInfoCacheAsync(new VideoInfoCache
        {
            Id = id,
            Title = "Original Title",
            Author = null,
            Type = UrlType.YouTube
        });

        var first = await DatabaseManager.GetVideoInfoCacheAsync(id);
        Assert.NotNull(first);
        Assert.Equal("Original Title", first.Title);
        Assert.Null(first.Author);

        await DatabaseManager.AddVideoInfoCacheAsync(new VideoInfoCache
        {
            Id = id,
            Title = "Replacement Title",
            Author = "Author",
            Duration = 42,
            Type = UrlType.YouTube
        });

        var second = await DatabaseManager.GetVideoInfoCacheAsync(id);
        Assert.NotNull(second);
        Assert.Equal("Original Title", second.Title);
        Assert.Equal("Author", second.Author);
        Assert.Equal(42, second.Duration);

        // A no-op duplicate write must leave the row intact.
        await DatabaseManager.AddVideoInfoCacheAsync(new VideoInfoCache
        {
            Id = id,
            Title = "Ignored",
            Author = "Ignored",
            Type = UrlType.YouTube
        });
        var third = await DatabaseManager.GetVideoInfoCacheAsync(id);
        Assert.NotNull(third);
        Assert.Equal("Original Title", third.Title);
        Assert.Equal("Author", third.Author);
    }

    [Fact]
    public async Task BatchVideoInfoCacheLookupSkipsMissingIdsAndEmptyInput()
    {
        var id1 = $"perf-{Guid.NewGuid():N}";
        var id2 = $"perf-{Guid.NewGuid():N}";
        await DatabaseManager.AddVideoInfoCacheAsync(new VideoInfoCache
        {
            Id = id1,
            Title = "One",
            Author = "A",
            Type = UrlType.YouTube
        });
        await DatabaseManager.AddVideoInfoCacheAsync(new VideoInfoCache
        {
            Id = id2,
            Title = "Two",
            Author = "B",
            Type = UrlType.NicoVideo
        });

        var batch = await DatabaseManager.GetVideoInfoCachesAsync([id1, id2, id1, "", "missing-perf-id"]);
        Assert.Equal(2, batch.Count);
        Assert.Equal("One", batch[id1].Title);
        Assert.Equal("Two", batch[id2].Title);
        Assert.Empty(await DatabaseManager.GetVideoInfoCachesAsync([]));
    }

    [Fact]
    public void HistoryItemBadgeColorsAreSharedStaticBrushes()
    {
        var item = new HistoryItemViewModel(new History
        {
            Key = 1,
            Timestamp = DateTime.UtcNow,
            Url = "https://example.com",
            Id = "abc",
            Type = UrlType.YouTube
        }, null);

        Assert.Equal("YouTube", item.TypeBadge);
        Assert.NotNull(item.TypeBadgeColor);
        Assert.Same(item.TypeBadgeColor, new HistoryItemViewModel(new History
        {
            Key = 2,
            Timestamp = DateTime.UtcNow,
            Url = "https://example.com",
            Id = "def",
            Type = UrlType.YouTube
        }, null).TypeBadgeColor);
    }
}
