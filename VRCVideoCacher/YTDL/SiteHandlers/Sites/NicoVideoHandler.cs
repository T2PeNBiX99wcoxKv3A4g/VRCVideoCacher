using System.Text.RegularExpressions;
using VRCVideoCacher.Models;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public partial class NicoVideoHandler : Handler<NicoVideoHandler>
{
    private static readonly string[] Hosts =
    [
        "nicovideo.jp",
        "nico.ms"
    ];

    private static readonly string[] HostSuffixes = Hosts.Select(host => $".{host}").ToArray();

    // Match the parsed host at a label boundary, never a bare suffix: "evil-nicovideo.jp" also ends with
    // "nicovideo.jp". Subdomains (www., live., sp.) stay valid, and userinfo is rejected outright.
    public override bool CanHandle(Uri uri)
    {
        if ((uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        var host = uri.Host;
        for (var i = 0; i < Hosts.Length; i++)
            if (host.Equals(Hosts[i], StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(HostSuffixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public override Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro)
    {
        var trimmed = url.Trim();
        var cut = trimmed.IndexOfAny('?', '#');
        var cleanUrl = cut >= 0 ? trimmed[..cut] : trimmed;

        var m = NicoID1().Match(cleanUrl);
        var group = 4;
        if (!m.Success)
        {
            m = NicoID2().Match(cleanUrl);
            group = 2;
        }
        if (!m.Success)
        {
            m = NicoID3().Match(cleanUrl);
            group = 2;
        }
        if (!m.Success)
        {
            m = NicoID4().Match(cleanUrl);
            group = 1;
        }

        if (!m.Success)
        {
            Log.Warning("Failed to parse video ID from Nico Nico URL: {Url}", url);
            return Task.FromResult<VideoInfo?>(null);
        }

        var videoId = m.Groups[group].Value;

        return Task.FromResult<VideoInfo?>(new()
        {
            VideoUrl = url,
            VideoId = videoId,
            UrlType = UrlType.NicoVideo,
            DownloadFormat = DownloadFormat.MP4
        });
    }

    // Matches full nicovideo/niconico URLs
    [GeneratedRegex(@"^(https?)://(live|www)\.nicovideo\.jp/(watch|shorts)/(.+)$", RegexOptions.Compiled)]
    private static partial Regex NicoID1();

    [GeneratedRegex(@"^(https?)://nico\.ms/(.+)$", RegexOptions.Compiled)]
    private static partial Regex NicoID2();

    [GeneratedRegex(@"^(https?)://(www\.)?nicovideo\.jp/shorts/(.+)$", RegexOptions.Compiled)]
    private static partial Regex NicoID3();

    // Matches bare Nico video/live IDs
    [GeneratedRegex(
        @"^(sm\d+|nm\d+|am\d+|fz\d+|ut\d+|dm\d+|so\d+|ax\d+|ca\d+|cd\d+|cw\d+|fx\d+|ig\d+|na\d+|om\d+|sd\d+|sk\d+|yk\d+|yo\d+|za\d+|zb\d+|zc\d+|zd\d+|ze\d+|nl\d+|ch\d+|\d+|lv\d+|ss\d+)$",
        RegexOptions.Compiled)]
    private static partial Regex NicoID4();
}
