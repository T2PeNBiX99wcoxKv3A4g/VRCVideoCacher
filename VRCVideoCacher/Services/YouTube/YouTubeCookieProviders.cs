using VRCVideoCacher.Services;

namespace VRCVideoCacher.Services.YouTube;

public interface IYouTubeCookieProvider
{
    Task<string?> GetCookieHeaderAsync(Uri uri, CancellationToken ct = default);
}

public sealed class NullYouTubeCookieProvider : IYouTubeCookieProvider
{
    public static NullYouTubeCookieProvider Instance { get; } = new();

    public Task<string?> GetCookieHeaderAsync(Uri uri, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
}

/// <summary>Serves <c>Cookie</c> headers straight from the in-memory <see cref="CookieStore" />.</summary>
public sealed class CookieStoreCookieProvider(CookieStore store) : IYouTubeCookieProvider
{
    public Task<string?> GetCookieHeaderAsync(Uri uri, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var header = store.GetCookieHeader(uri);
        return Task.FromResult<string?>(string.IsNullOrEmpty(header) ? null : header);
    }
}

/// <summary>Reads the Netscape cookie jar written by the app's yt-dlp cookie setup.</summary>
public sealed class NetscapeCookieJarCookieProvider(string? cookiesPath) : IYouTubeCookieProvider
{
    public async Task<string?> GetCookieHeaderAsync(Uri uri, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cookiesPath) || !File.Exists(cookiesPath))
            return null;

        string content;
        try
        {
            content = await File.ReadAllTextAsync(cookiesPath, ct);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var host = uri.Host;
        var requestPath = uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath;
        var cookies = new List<string>();
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith("# ", StringComparison.Ordinal))
                continue;
            if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal))
                line = line["#HttpOnly_".Length..];
            else if (line.StartsWith('#'))
                continue;

            var fields = line.Split('\t');
            if (fields.Length < 7)
                continue;
            var domain = fields[0];
            var path = fields[2].Length == 0 ? "/" : fields[2];
            var secure = fields[3].Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            if (secure && uri.Scheme != Uri.UriSchemeHttps)
                continue;
            if (long.TryParse(fields[4], out var expires) && expires > 0 && expires < now)
                continue;
            if (!DomainMatches(host, domain) || !requestPath.StartsWith(path, StringComparison.Ordinal))
                continue;
            cookies.Add($"{fields[5]}={fields[6]}");
        }

        return cookies.Count == 0 ? null : string.Join("; ", cookies);
    }

    private static bool DomainMatches(string host, string domain) =>
        domain.StartsWith('.')
            ? host.Equals(domain[1..], StringComparison.OrdinalIgnoreCase) ||
              host.EndsWith(domain, StringComparison.OrdinalIgnoreCase)
            : host.Equals(domain, StringComparison.OrdinalIgnoreCase);
}
