using VRCVideoCacher.Models;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public class VRDancingHandler : Handler<VRDancingHandler>
{
    private static readonly string[] Hosts = ["na2.vrdancing.club", "eu2.vrdancing.club", "mpegts-beta.vrdancing.club"];

    // Match on the parsed host, never a string prefix: "https://eu2.vrdancing.club@evil.example/..." starts
    // with our prefix but its host is evil.example (the part before '@' is userinfo). Reject userinfo outright.
    public override bool CanHandle(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(uri.UserInfo)
        && Hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    public override Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        var code = url.TrimEnd('/').Split('/').Last();
        var videoId = VideoId.HashUrl(url);
        if (url.Contains("weekend"))
            // Strip weekend session custom urls from caching. 
            return Task.FromResult<VideoInfo?>(new()
            {
                VideoUrl = url,
                VideoId = videoId,
                UrlType = UrlType.Other,
                DownloadFormat = DownloadFormat.MP4
            });


        // _ = Task.Run(async () =>
        // {
        //     await VRDancingAPIService.Instance.DownloadMetadata(code, videoId);
        // });

        return Task.FromResult<VideoInfo?>(new()
        {
            VideoUrl = url,
            VideoId = videoId,
            UrlType = UrlType.VRDancing,
            DownloadFormat = DownloadFormat.MP4
        });
    }
}