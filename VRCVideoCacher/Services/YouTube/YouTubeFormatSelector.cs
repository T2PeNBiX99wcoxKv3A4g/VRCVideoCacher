using System.Text.RegularExpressions;

namespace VRCVideoCacher.Services.YouTube;

/// <summary>
/// Small yt-dlp-compatible subset of format selector syntax used by YouTubeHandler:
/// <c>(mp4/best)[height&lt;=?1080][vcodec!^=av01][language=en]</c>.
/// </summary>
public static partial class YouTubeFormatSelector
{
    public static YouTubeFormat? Select(IEnumerable<YouTubeFormat> formats, string selector)
    {
        var list = formats.ToList();
        return Evaluate(list, selector, []);
    }

    public static string BuildAvProSelector(int maxHeight, bool allowAv1, bool allowVp9, string? dubLanguage)
    {
        var baseSelector = $"(mp4/best)[height<=?{maxHeight}][height>=?64][width>=?64]";
        var filters = string.Empty;
        if (!allowAv1)
            filters += "[vcodec!^=av01]";
        if (!allowVp9)
            filters += "[vcodec!~='(vp9|vp09)']";
        var selector = !string.IsNullOrEmpty(dubLanguage)
            ? $"({baseSelector}[language={dubLanguage}]/{baseSelector})"
            : baseSelector;
        return selector + filters;
    }

    public static string BuildUnitySelector(int maxHeight) =>
        $"(mp4/best)[vcodec!^=av01][vcodec!^=vp09][vcodec!^=vp9][height<=?{maxHeight}][height>=?64][width>=?64][protocol^=http]";

    /// <summary>
    /// Maps the YouTube download settings onto separate video/audio selector strings, matching the
    /// format preferences of the old yt-dlp <c>-f</c> arguments: MKV prefers AV1 then VP9 then H.264
    /// with m4a/opus audio; MP4 (potato mode) prefers H.264 then AV1 with m4a audio.
    /// </summary>
    public static (string Video, string Audio) BuildDownloadSelectors(bool mkv, int maxHeight, bool allowAv1,
        bool allowVp9, string? dubLanguage)
    {
        if (mkv)
        {
            var alternatives = new List<string>();
            if (allowAv1)
                alternatives.Add($"bestvideo*[height<=?{maxHeight}][vcodec~='^av01'][dynamic_range=SDR]");
            if (allowVp9)
                alternatives.Add($"bestvideo*[height<=?{maxHeight}][vcodec~='^(vp9|vp09)'][dynamic_range=SDR]");
            alternatives.Add($"bestvideo*[height<=?{maxHeight}][vcodec~='^(h264|avc1)'][dynamic_range=SDR]");
            var audio = "bestaudio[acodec~='^(mp4a|opus)']";
            if (!string.IsNullOrEmpty(dubLanguage))
                audio = $"(bestaudio[language={dubLanguage}][acodec~='^(mp4a|opus)']/{audio})";
            return ($"({string.Join('/', alternatives)})", audio);
        }

        var potatoHeight = Math.Clamp(maxHeight, 360, 1080);
        var video = $"bestvideo*[height<=?{potatoHeight}][vcodec~='^(avc|h264)']/" +
                    $"bestvideo*[height<=?{potatoHeight}][vcodec~='^av01'][dynamic_range=SDR]";
        var potatoAudio = "bestaudio[ext=m4a]";
        if (!string.IsNullOrEmpty(dubLanguage))
            potatoAudio = $"(bestaudio[ext=m4a][language={dubLanguage}]/{potatoAudio})";
        return ($"({video})", potatoAudio);
    }

    private static YouTubeFormat? Evaluate(List<YouTubeFormat> formats, string expression,
        IReadOnlyList<string> inheritedFilters)
    {
        var (body, ownFilters) = ExtractTrailingFilters(expression.Trim());
        var filters = inheritedFilters.Concat(ownFilters).ToList();

        if (body.StartsWith('(') && FindMatchingParen(body, 0) == body.Length - 1)
        {
            var inner = body[1..^1];
            foreach (var alternative in SplitTopLevel(inner, '/'))
            {
                var result = Evaluate(formats, alternative, filters);
                if (result is not null)
                    return result;
            }

            return null;
        }

        var alternatives = SplitTopLevel(body, '/');
        if (alternatives.Count > 1)
        {
            foreach (var alternative in alternatives)
            {
                var result = Evaluate(formats, alternative, filters);
                if (result is not null)
                    return result;
            }

            return null;
        }

        var candidates = ApplyBase(formats, body.Trim()).ToList();
        candidates = ApplyFilters(candidates, filters);
        return body.Trim() == "worst"
            ? candidates.OrderBy(QualityHeight).ThenBy(f => f.Tbr ?? 0).FirstOrDefault()
            : candidates.OrderByDescending(QualityHeight).ThenByDescending(f => f.Tbr ?? 0)
                .ThenByDescending(f => f.Filesize ?? 0).FirstOrDefault();
    }

    private static IEnumerable<YouTubeFormat> ApplyBase(List<YouTubeFormat> formats, string selector) =>
        selector switch
        {
            "best" => formats.Where(f => f.IsCombined),
            "worst" => formats.Where(f => f.IsCombined),
            "best*" => formats,
            "bestvideo" => formats.Where(f => f.HasVideo && !f.HasAudio),
            "bestvideo*" => formats.Where(f => f.HasVideo),
            "bestaudio" => formats.Where(f => f.HasAudio && !f.HasVideo),
            "bestaudio*" => formats.Where(f => f.HasAudio),
            _ when int.TryParse(selector, out var itag) => formats.Where(f => f.Itag == itag),
            _ => formats.Where(f => f.IsCombined && string.Equals(f.Ext, selector, StringComparison.OrdinalIgnoreCase))
        };

    private static List<YouTubeFormat> ApplyFilters(List<YouTubeFormat> formats, IReadOnlyList<string> filters)
    {
        foreach (var rawFilter in filters)
        {
            var filter = ParseFilter(rawFilter);
            if (filter is null)
                continue;
            formats = formats.Where(f => Matches(f, filter.Value)).ToList();
        }

        return formats;
    }

    private static bool Matches(YouTubeFormat format, Filter filter)
    {
        var key = filter.Key.ToLowerInvariant();
        var actual = key switch
        {
            "ext" => format.Ext ?? format.Container,
            "vcodec" => format.VCodec ?? string.Empty,
            "acodec" => format.ACodec ?? string.Empty,
            "format_id" => format.FormatId,
            "protocol" => format.Protocol,
            "language" => format.Language ?? string.Empty,
            "dynamic_range" => format.DynamicRange,
            "height" => format.Height?.ToString(),
            "width" => format.Width?.ToString(),
            "fps" => format.Fps?.ToString(),
            "tbr" => format.Tbr?.ToString(),
            "filesize" => format.Filesize?.ToString(),
            "itag" => format.Itag.ToString(),
            _ => null
        };
        if (actual is null)
            return filter.Lax;

        var isNumeric = key is "height" or "width" or "fps" or "tbr" or "filesize" or "itag";
        if (isNumeric && filter.Operator is "=" or "!=" or "<" or "<=" or ">" or ">=")
        {
            if (!double.TryParse(actual, out var left) || !double.TryParse(filter.Value, out var right))
                return filter.Lax;
            return filter.Operator switch
            {
                "=" => Math.Abs(left - right) < 0.0001,
                "!=" => Math.Abs(left - right) >= 0.0001,
                "<" => left < right,
                "<=" => left <= right,
                ">" => left > right,
                ">=" => left >= right,
                _ => false
            };
        }

        return filter.Operator switch
        {
            "=" when key == "language" => actual.StartsWith(filter.Value, StringComparison.OrdinalIgnoreCase),
            "=" => actual.Equals(filter.Value, StringComparison.OrdinalIgnoreCase),
            "!=" => !actual.Equals(filter.Value, StringComparison.OrdinalIgnoreCase),
            "^=" => actual.StartsWith(filter.Value, StringComparison.OrdinalIgnoreCase),
            "!^=" => !actual.StartsWith(filter.Value, StringComparison.OrdinalIgnoreCase),
            "$=" => actual.EndsWith(filter.Value, StringComparison.OrdinalIgnoreCase),
            "!$=" => !actual.EndsWith(filter.Value, StringComparison.OrdinalIgnoreCase),
            "*=" => actual.Contains(filter.Value, StringComparison.OrdinalIgnoreCase),
            "!*=" => !actual.Contains(filter.Value, StringComparison.OrdinalIgnoreCase),
            "~=" => Regex.IsMatch(actual, filter.Value, RegexOptions.IgnoreCase),
            "!~=" => !Regex.IsMatch(actual, filter.Value, RegexOptions.IgnoreCase),
            _ => false
        };
    }

    private static Filter? ParseFilter(string raw)
    {
        var text = raw.Trim();
        if (!text.StartsWith('[') || !text.EndsWith(']'))
            return null;
        text = text[1..^1];
        var match = FilterRegex().Match(text);
        if (!match.Success)
            return null;
        var op = match.Groups[2].Value;
        var lax = match.Groups[3].Value == "?";
        var value = Unquote(match.Groups[4].Value.Trim());
        return new(match.Groups[1].Value, op, lax, value);
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '\'' && value[^1] == '\'' || value[0] == '"' && value[^1] == '"')
            ? value[1..^1]
            : value;

    private static double QualityHeight(YouTubeFormat format) => format.Height ?? 0;

    private static (string Body, List<string> Filters) ExtractTrailingFilters(string expression)
    {
        var filters = new List<string>();
        var body = expression.Trim();
        while (body.EndsWith(']'))
        {
            var start = FindMatchingOpenBracket(body);
            if (start <= 0)
                break;
            filters.Insert(0, body[start..]);
            body = body[..start].Trim();
        }

        return (body, filters);
    }

    private static int FindMatchingOpenBracket(string text)
    {
        var depth = 0;
        char quote = '\0';
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote && (i == 0 || text[i - 1] != '\\'))
                    quote = '\0';
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c == ']') depth++;
            else if (c == '[' && --depth == 0)
                return i;
        }

        return -1;
    }

    private static int FindMatchingParen(string text, int start)
    {
        var depth = 0;
        char quote = '\0';
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote && (i == 0 || text[i - 1] != '\\'))
                    quote = '\0';
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')' && --depth == 0)
                return i;
        }

        return -1;
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        var start = 0;
        var parens = 0;
        var brackets = 0;
        char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote && (i == 0 || text[i - 1] != '\\'))
                    quote = '\0';
                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case '(':
                    parens++;
                    break;
                case ')':
                    parens--;
                    break;
                case '[':
                    brackets++;
                    break;
                case ']':
                    brackets--;
                    break;
                default:
                    if (c == separator && parens == 0 && brackets == 0)
                    {
                        parts.Add(text[start..i]);
                        start = i + 1;
                    }

                    break;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    private readonly record struct Filter(string Key, string Operator, bool Lax, string Value);

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*)\s*(!?[=~^$*<>]=?|<|>)\s*(\?)?(.*)$")]
    private static partial Regex FilterRegex();
}
