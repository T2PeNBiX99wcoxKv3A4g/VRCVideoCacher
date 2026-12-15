using System.Web;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public class PyPyDanceHandler : Handler<PyPyDanceHandler>
{
    // Match on the parsed host + path, never a string prefix (a userinfo "api.pypy.dance@evil.example" would pass).
    public override bool CanHandle(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Host.Equals("api.pypy.dance", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/video", StringComparison.Ordinal);

    public override async Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var result = await HttpUtil.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var videoUrl = result.RequestMessage?.RequestUri?.ToString();
            if (!result.IsSuccessStatusCode || string.IsNullOrEmpty(videoUrl) ||
                !ProcessArgs.TryCanonicalizeUrl(videoUrl, out var canonical) ||
                !Uri.TryCreate(canonical, UriKind.Absolute, out var finalUri) ||
                (finalUri.Scheme != Uri.UriSchemeHttp && finalUri.Scheme != Uri.UriSchemeHttps))
            {
                Log.Error("Failed to get video ID from PypyDance URL: {Url} Response: {Response}", url,
                    result.StatusCode);
                return null;
            }

            var fileName = Path.GetFileName(finalUri.LocalPath);
            var videoId = !fileName.Contains('.') ? fileName : fileName.Split('.')[0];

            var query = HttpUtility.ParseQueryString(uri.Query);
            if (int.TryParse(query.Get("id"), out var idInt))
                _ = Task.Run(async () => await PyPyDanceApiService.Instance.DownloadMetadata(idInt, videoId));
            else
                Log.Warning("Failed to parse numeric ID from PypyDance URL query for metadata: {Url}", url);

            return new()
            {
                VideoUrl = canonical,
                VideoId = videoId,
                UrlType = UrlType.PyPyDance,
                DownloadFormat = DownloadFormat.MP4
            };
        }
        catch
        {
            Log.Error("Failed to get video ID from PypyDance URL: {Url}", url);
            return null;
        }
    }
}
