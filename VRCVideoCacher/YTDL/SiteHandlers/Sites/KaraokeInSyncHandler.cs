using System.Net;
using VRCVideoCacher.Models;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public class KaraokeInSyncHandler : Handler<KaraokeInSyncHandler>
{
    public override bool CanHandle(Uri uri) => false; // rewrite only

    public override Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro) => Task.FromResult<VideoInfo?>(null);

    public override Task<string> RewriteUrl(string url, Uri uri)
    {
        if (!url.StartsWith("https://ksync.arcanescripts.com/custom/redir-url"))
            return Task.FromResult(url);

        var query = uri.Query;
        var colon = query.IndexOf(':');
        if (!url.Contains("Paste%20the%20YouTube%20Link%20after%20the%20colon:") || colon < 0)
        {
            Log.Warning("Unknown Karaoke in Sync Custom URL {Url} detected, passing through", url);
            return Task.FromResult(url);
        }

        var newUrl = WebUtility.UrlDecode(query[(colon + 1)..]);
        Log.Information("Karaoke in Sync Custom URL detected, stripped to: {Url}", newUrl);
        return Task.FromResult(newUrl);
    }
}