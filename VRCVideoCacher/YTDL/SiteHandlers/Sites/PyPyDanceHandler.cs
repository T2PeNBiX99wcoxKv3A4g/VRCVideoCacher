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
            // HttpClient refuses to follow the api.pypy.dance https -> http CDN redirect, so walk it
            // manually and validate every hop before using it.
            var finalUri = await FollowRedirectsAsync(url);
            if (finalUri is null)
            {
                Log.Error("Failed to get video ID from PypyDance URL: {Url}", url);
                return null;
            }

            var canonical = finalUri.AbsoluteUri;
            var fileName = Path.GetFileName(finalUri.LocalPath);
            var dot = fileName.IndexOf('.');
            var videoId = dot >= 0 ? fileName[..dot] : fileName;

            var query = HttpUtility.ParseQueryString(uri.Query);
            if (int.TryParse(query.Get("id"), out var idInt))
                _ = Task.Run(() => PyPyDanceApiService.Instance.DownloadMetadata(idInt, videoId));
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

    private async Task<Uri?> FollowRedirectsAsync(string url)
    {
        var current = new Uri(url);
        for (var hop = 0; hop <= 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var result = await HttpUtil.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if ((int)result.StatusCode is >= 300 and < 400 && result.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!ProcessArgs.TryCanonicalizeUrl(next.OriginalString, out var canonical) ||
                    !Uri.TryCreate(canonical, UriKind.Absolute, out var nextUri) ||
                    (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps) ||
                    !string.IsNullOrEmpty(nextUri.UserInfo))
                {
                    Log.Warning("Ignoring unsafe PypyDance redirect target from {Url}", current);
                    return null;
                }

                current = nextUri;
                continue;
            }

            return result.IsSuccessStatusCode ? current : null;
        }

        Log.Warning("Too many redirects while resolving PypyDance URL {Url}", url);
        return null;
    }
}
