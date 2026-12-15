using System.Text.RegularExpressions;

namespace VRCVideoCacher.Utils;

/// <summary>
/// Validates untrusted input (URLs, ids) and builds command-line arguments for child processes.
///
/// Any value that can contain a <c>"</c> can break out of a quoted argument and inject options of its
/// own. External URLs are NOT trustworthy: the third-party redirect resolver copies a remote server's
/// <c>Location</c> header into them verbatim. Every URL or id handed to a child process must be
/// validated here first.
/// </summary>
public static partial class ProcessArgs
{
    /// <summary>
    /// Canonicalises <paramref name="url"/> to its fully percent-escaped form and verifies it can be
    /// wrapped in double quotes without any way to break out of them. Returns false for anything that
    /// isn't an absolute URL, is a <c>file:</c> URL, or still contains a quote, backslash, whitespace
    /// or control character after escaping (fail closed).
    /// </summary>
    public static bool TryCanonicalizeUrl(string? url, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        // Never hand a file:// URL to a child process.
        if (uri.IsFile || uri.IsUnc || uri.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
            return false;

        // AbsoluteUri is the escaped form: '"' -> %22, ' ' -> %20, etc.
        var candidate = uri.AbsoluteUri;
        foreach (var c in candidate)
        {
            if (c == '"' || c == '\\' || char.IsWhiteSpace(c) || char.IsControl(c))
                return false;
        }

        canonical = candidate;
        return true;
    }

    /// <summary>
    /// The positional URL argument: <c>-- "&lt;canonical url&gt;"</c>. The <c>--</c> ends
    /// option parsing, so even a value starting with <c>-</c> can never be read as an option.
    /// Throws <see cref="ArgumentException"/> if the URL is unsafe; prefer
    /// <see cref="TryUrlArg"/> where a failure should be handled gracefully.
    /// </summary>
    public static string UrlArg(string url) =>
        TryUrlArg(url, out var arg)
            ? arg
            : throw new ArgumentException("Refusing to pass an unsafe URL to a child process.", nameof(url));

    public static bool TryUrlArg(string? url, out string arg)
    {
        arg = string.Empty;
        if (!TryCanonicalizeUrl(url, out var canonical))
            return false;
        arg = $"-- \"{canonical}\"";
        return true;
    }

    /// <summary>True if <paramref name="id"/> is a plain video id (letters, digits, '_' and '-').</summary>
    public static bool IsSafeId(string? id) => !string.IsNullOrEmpty(id) && SafeIdRegex().IsMatch(id);

    /// <summary>
    /// True if <paramref name="value"/> is a short plain token (letters, digits, '_' and '-'), i.e. safe to
    /// embed inside an already-quoted argument without escaping. Used for values such as a language tag.
    /// </summary>
    public static bool IsSafeToken(string? value, int maxLength = 32) =>
        value is { Length: > 0 } && value.Length <= maxLength && SafeIdRegex().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex SafeIdRegex();
}
