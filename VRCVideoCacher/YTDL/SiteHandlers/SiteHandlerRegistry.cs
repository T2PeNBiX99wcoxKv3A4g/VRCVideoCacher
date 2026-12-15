using VRCVideoCacher.YTDL.SiteHandlers.Sites;

namespace VRCVideoCacher.YTDL.SiteHandlers;

public static class SiteHandlerRegistry
{
    private static readonly List<ISiteHandler> Handlers =
    [
        new YouTubeHandler(),
        new PyPyDanceHandler(),
        new VRDancingHandler(),
        new TwitterHandler(),
        new NicoVideoHandler(),
        // fallthrough last
        new GenericHandler()
    ];

    // Rewriters run first, in order, before handler resolution
    private static readonly List<ISiteHandler> Rewriters =
    [
        new YTSHandler(), // rewrites /sr/ → /yt/
        new KaraokeInSyncHandler(), // skips the Karaoke in Sync youtube workaround
        new ThirdPartyYTResolver() // dmn.moe, u2b.cx etc → real YT url
    ];

    public static async Task<string> ApplyRewrites(string url)
    {
        var uri = VideoId.ToUri(url);
        if (uri == null) return url;
        foreach (var rewriter in Rewriters)
        {
            var rewritten = await rewriter.RewriteUrl(url, uri);
            if (rewritten == url) continue;
            url = rewritten;
            uri = VideoId.ToUri(url);
            if (uri == null) return url;
        }

        return url;
    }

    public static ISiteHandler? Resolve(Uri uri) => Handlers.FirstOrDefault(h => h.CanHandle(uri));

    public static bool HasSpecificHandler(Uri uri) =>
        Handlers.Any(h => h is not GenericHandler && h.CanHandle(uri));
}