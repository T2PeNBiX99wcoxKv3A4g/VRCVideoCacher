using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL.SiteHandlers.Sites;

public partial class ThirdPartyYTResolver : Handler<ThirdPartyYTResolver>
{
    private const int MaxHops = 5;
    private const int MaxHtmlScanBytes = 256 * 1024;

    // AllowAutoRedirect=false so we can check each hop and stop as soon as
    // the destination is a URL a specific handler recognises
    private static readonly HttpClient NoAutoRedirectClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        DefaultRequestHeaders =
        {
            {
                "User-Agent", "VRCVideoCacher"
            }
        }
    };

    private readonly HttpClient _client;

    public ThirdPartyYTResolver() : this(NoAutoRedirectClient)
    {
    }

    /// <summary>Overload so tests can drive the redirect chain with a stub handler.</summary>
    internal ThirdPartyYTResolver(HttpClient client) => _client = client;

    public override bool CanHandle(Uri uri) => false; // rewrite only

    public override Task<VideoInfo?> GetVideoInfo(string url, Uri uri, bool avPro) => Task.FromResult<VideoInfo?>(null);

    public override async Task<string> RewriteUrl(string url, Uri uri)
    {
        if (SiteHandlerRegistry.HasSpecificHandler(uri))
            return url;

        var current = url;

        try
        {
            for (var i = 0; i < MaxHops; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                using var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);

                string? next;
                if (res.Headers.Location is { } location)
                {
                    next = ResolveTarget(current, location.OriginalString, "redirect");
                    if (next is null)
                        break;
                }
                else
                {
                    if (!res.IsSuccessStatusCode)
                        break;

                    var metaTarget = IsHtml(res.Content.Headers.ContentType?.MediaType)
                        ? await TryReadMetaRefreshTargetAsync(res.Content)
                        : null;
                    next = metaTarget is not null
                        ? ResolveTarget(current, metaTarget, "meta refresh")
                        : GetRefreshHeaderTarget(res) is { } headerTarget
                            ? ResolveTarget(current, headerTarget, "refresh header")
                            : null;
                    if (next is null)
                        break;
                }

                if (next == current)
                    break;

                // Stop as soon as the redirect target has a specific handler
                if (SiteHandlerRegistry.HasSpecificHandler(new Uri(next)))
                {
                    Log.Information("Resolved redirect: {Url} -> {Resolved}", url, next);
                    return next;
                }

                current = next;

                var status = (int)res.StatusCode;
                if (res.Headers.Location is not null && status is < 300 or >= 400)
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to resolve redirect for URL: {Url}", url);
            return url;
        }

        if (current != url)
        {
            Log.Information("Resolved redirect: {Url} -> {Resolved}", url, current);
            if (Uri.TryCreate(current, UriKind.Absolute, out var finalUri) &&
                !SiteHandlerRegistry.HasSpecificHandler(finalUri))
                Log.Warning("Resolved URL has no specific handler, will use generic: {Url}", current);
        }

        return current;
    }

    private string? ResolveTarget(string current, string rawTarget, string source)
    {
        if (string.IsNullOrWhiteSpace(rawTarget))
            return null;

        // SECURITY: redirect targets (Location headers / meta refresh) are attacker-controlled.
        // Canonicalise and validate before following so unsafe schemes, userinfo or malformed
        // targets are never handed downstream.
        Uri resolved;
        try
        {
            var target = WebUtility.HtmlDecode(rawTarget.Trim());
            resolved = new Uri(new Uri(current), target);
        }
        catch (UriFormatException)
        {
            return null;
        }

        if (!ProcessArgs.TryCanonicalizeUrl(resolved.OriginalString, out var next)
            || !Uri.TryCreate(next, UriKind.Absolute, out var nextUri)
            || (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(nextUri.UserInfo))
        {
            Log.Warning("Ignoring unsafe {Source} target from {Url}", source, current);
            return null;
        }

        return next;
    }

    private static bool IsHtml(string? mediaType) =>
        string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

    private static async Task<string?> TryReadMetaRefreshTargetAsync(HttpContent content)
    {
        var html = await ReadHtmlPrefixAsync(content);
        return TryExtractMetaRefreshTarget(html, out var target) ? target : null;
    }

    private static string? GetRefreshHeaderTarget(HttpResponseMessage response)
    {
        if (TryGetRefreshHeader(response.Headers, out var target) ||
            TryGetRefreshHeader(response.Content.Headers, out target))
            return target;
        return null;
    }

    private static bool TryGetRefreshHeader(System.Net.Http.Headers.HttpHeaders headers, out string target)
    {
        target = string.Empty;
        if (!headers.TryGetValues("Refresh", out var values))
            return false;
        foreach (var value in values)
            if (TryParseRefreshValue(value, out target))
                return true;
        return false;
    }

    private static async Task<string> ReadHtmlPrefixAsync(HttpContent content)
    {
        await using var stream = await content.ReadAsStreamAsync();
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (ms.Length < MaxHtmlScanBytes)
        {
            var read = await stream.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, MaxHtmlScanBytes - ms.Length)));
            if (read == 0)
                break;
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    internal static bool TryExtractMetaRefreshTarget(string html, out string target)
    {
        target = string.Empty;
        foreach (Match meta in MetaTagRegex().Matches(html))
        {
            var attrs = ParseAttributes(meta.Value);
            if (!attrs.TryGetValue("http-equiv", out var equiv) ||
                !equiv.Equals("refresh", StringComparison.OrdinalIgnoreCase) ||
                !attrs.TryGetValue("content", out var content) ||
                !TryParseRefreshValue(content, out target))
                continue;
            return true;
        }

        return false;
    }

    internal static bool TryParseRefreshValue(string content, out string target)
    {
        target = string.Empty;
        var urlIndex = content.IndexOf("url", StringComparison.OrdinalIgnoreCase);
        if (urlIndex < 0)
            return false;
        var remainder = content[(urlIndex + 3)..].TrimStart();
        if (!remainder.StartsWith('='))
            return false;
        var url = remainder[1..].Trim();
        if (url.Length >= 2 &&
            (url[0] == '"' && url[^1] == '"' || url[0] == '\'' && url[^1] == '\''))
            url = url[1..^1].Trim();
        if (url.Length == 0)
            return false;

        target = WebUtility.HtmlDecode(url);
        return true;
    }

    private static Dictionary<string, string> ParseAttributes(string tag)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex().Matches(tag))
        {
            var name = match.Groups[1].Value;
            var value = match.Groups[2].Success ? match.Groups[2].Value :
                match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value;
            result[name] = value;
        }

        return result;
    }

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AttributeRegex();
}
