using VRCVideoCacher.Models;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

/// <summary>
/// Twitter / X video handler. Behaves like the generic handler (no caching, hashed id); the native
/// resolver selects the highest-bitrate pre-muxed progressive MP4 rather than the split HLS stream.
///
/// Twitter serves each video both as an HLS manifest (separate video + audio) and as pre-muxed
/// progressive MP4 variants. The muxed MP4 is directly playable by VRChat/AVPro without restreaming.
/// See https://github.com/EllyVR/VRCVideoCacher/issues/200
/// </summary>
public class TwitterHandler : Handler<TwitterHandler>
{
    private static readonly string[] Hosts =
        ["twitter.com", "www.twitter.com", "mobile.twitter.com", "x.com", "www.x.com", "mobile.x.com"];

    public override bool CanHandle(Uri uri) => Hosts.Contains(uri.Host);

    public override Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        var videoId = VideoId.HashUrl(url);
        Log.Information("Handling Twitter/X URL: {Url}", url);
        return Task.FromResult<VideoInfo?>(new()
        {
            VideoUrl = url,
            VideoId = videoId,
            UrlType = UrlType.Other,
            DownloadFormat = DownloadFormat.MP4
        });
    }
}
