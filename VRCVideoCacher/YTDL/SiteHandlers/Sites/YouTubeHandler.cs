using System.Text.RegularExpressions;
using VRCVideoCacher.Models;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public partial class YouTubeHandler : Handler<YouTubeHandler>
{
    private static readonly string[] Hosts =
        ["youtube.com", "youtu.be", "www.youtube.com", "m.youtube.com", "music.youtube.com"];

    public override bool CanHandle(Uri uri) => Hosts.Contains(uri.Host);

    public override Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        string? videoId = null;

        var match = IDRegex().Match(url);
        if (match.Success)
            videoId = match.Groups[1].Value;
        else if (uri.AbsolutePath.StartsWith("/shorts/"))
        {
            var path = uri.AbsolutePath;
            videoId = path[(path.LastIndexOf('/') + 1)..];
        }
        else if (uri.AbsolutePath.TrimEnd('/').EndsWith("/live"))
            videoId = "live";

        if (string.IsNullOrEmpty(videoId))
        {
            Log.Warning("Failed to parse video ID from YouTube URL: {Url}", url);
            return Task.FromResult<VideoInfo?>(null);
        }

        videoId = videoId.Length > 11 ? videoId[..11] : videoId;

        return Task.FromResult<VideoInfo?>(new()
        {
            VideoUrl = url,
            VideoId = videoId,
            UrlType = UrlType.YouTube,
            DownloadFormat = avPro ? DownloadFormat.MKV : DownloadFormat.MP4
        });
    }

    [GeneratedRegex(
        @"(?:youtube\.com\/(?:[^\/\n\s]+\/\S+\/|(?:v|e(?:mbed)?)\/|live\/|\S*?[?&]v=)|youtu\.be\/)([a-zA-Z0-9_-]{11})")]
    private static partial Regex IDRegex();
}
