using System.Globalization;
using System.Text;

namespace VRCVideoCacher.YTDL;

public sealed record HlsVariant(Uri Uri, long Bandwidth, string? Codecs, int? Height);

public sealed record HlsByteRange(long Length, long Offset);

public sealed record HlsKey(string Method, Uri? Uri, byte[]? Iv);

public sealed record HlsSegment(
    Uri Uri,
    double Duration,
    long MediaSequence,
    HlsByteRange? ByteRange = null,
    HlsKey? Key = null,
    Uri? MapUri = null,
    HlsByteRange? MapByteRange = null);

/// <summary>
/// Parser and selector for HLS (m3u8) playlists. Kept free of HTTP and ffmpeg so the playlist rules
/// (variant selection, byte ranges, AES-128 key/IV) can be unit tested without a server.
/// </summary>
public static class DirectHlsPlaylist
{
    public static bool LooksLikePlaylist(ReadOnlySpan<byte> data) => LooksLikePlaylist(Encoding.UTF8.GetString(data));

    public static bool LooksLikePlaylist(string content)
    {
        var trimmed = content.StartsWith('\uFEFF') ? content[1..] : content;
        return trimmed.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal);
    }

    public static bool IsMasterPlaylist(string content) =>
        content.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static IReadOnlyList<HlsVariant> ParseMasterPlaylist(string content, Uri baseUri)
    {
        var variants = new List<HlsVariant>();
        Dictionary<string, string>? pending = null;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pending = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
                continue;
            }

            if (line.StartsWith('#')) continue;
            if (pending is null) continue;

            var bandwidth = ParseLong(pending, "BANDWIDTH") ?? ParseLong(pending, "AVERAGE-BANDWIDTH") ?? 0;
            var height = ParseResolutionHeight(pending.GetValueOrDefault("RESOLUTION"));
            var codecs = pending.GetValueOrDefault("CODECS");
            variants.Add(new(new(baseUri, line.Trim()), bandwidth, codecs, height));
            pending = null;
        }

        return variants;
    }

    public static HlsVariant? SelectBestVariant(
        IReadOnlyList<HlsVariant> variants,
        int? maxHeight = null,
        bool allowAv1 = true,
        bool allowVp9 = true)
    {
        if (variants.Count == 0) return null;

        var codecAllowed = variants.Where(v => IsCodecAllowed(v.Codecs, allowAv1, allowVp9)).ToList();
        if (codecAllowed.Count == 0) codecAllowed = [.. variants];

        var heightAllowed = codecAllowed
            .Where(v => maxHeight is not { } max || v.Height is not { } height || height <= max)
            .ToList();
        if (heightAllowed.Count == 0) heightAllowed = codecAllowed;

        return heightAllowed.OrderByDescending(v => v.Bandwidth).First();
    }

    public static IReadOnlyList<HlsSegment> ParseMediaPlaylist(string content, Uri baseUri)
    {
        var segments = new List<HlsSegment>();
        HlsKey? currentKey = null;
        Uri? currentMapUri = null;
        HlsByteRange? currentMapRange = null;
        long mediaSequence = 0;
        double duration = 0;
        long? pendingRangeLength = null;
        long? pendingRangeOffset = null;
        var lastRangeUri = string.Empty;
        long lastRangeEnd = 0;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                if (long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var sequence))
                    mediaSequence = sequence;
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line["#EXTINF:".Length..];
                var comma = value.IndexOf(',');
                if (comma >= 0) value = value[..comma];
                if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                    duration = parsed;
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(line["#EXT-X-KEY:".Length..]);
                var method = attrs.GetValueOrDefault("METHOD") ?? "NONE";
                if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                {
                    currentKey = null;
                }
                else
                {
                    Uri? keyUri = attrs.GetValueOrDefault("URI") is { Length: > 0 } keyUriValue
                        ? new(baseUri, keyUriValue)
                        : null;
                    byte[]? iv = null;
                    if (attrs.GetValueOrDefault("IV") is { Length: > 0 } ivHex && !TryParseIv(ivHex, out iv))
                        throw new FormatException($"Invalid HLS IV: {ivHex}");
                    currentKey = new(method, keyUri, iv);
                }
                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(line["#EXT-X-MAP:".Length..]);
                currentMapUri = attrs.GetValueOrDefault("URI") is { Length: > 0 } mapUriValue
                    ? new(baseUri, mapUriValue)
                    : null;
                currentMapRange = attrs.GetValueOrDefault("BYTERANGE") is { Length: > 0 } range
                    ? ParseByteRange(range, 0)
                    : null;
                continue;
            }

            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                var range = line["#EXT-X-BYTERANGE:".Length..].Trim();
                var at = range.IndexOf('@');
                if (at >= 0)
                {
                    if (long.TryParse(range[..at], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length))
                        pendingRangeLength = length;
                    if (long.TryParse(range[(at + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
                        pendingRangeOffset = offset;
                }
                else if (long.TryParse(range, NumberStyles.Integer, CultureInfo.InvariantCulture, out var length))
                {
                    pendingRangeLength = length;
                }
                continue;
            }

            if (line.StartsWith('#')) continue;

            var segmentUri = new Uri(baseUri, line);
            HlsByteRange? byteRange = null;
            if (pendingRangeLength is { } rangeLength)
            {
                var start = pendingRangeOffset ?? (lastRangeUri == segmentUri.AbsoluteUri ? lastRangeEnd : 0);
                byteRange = new(rangeLength, start);
                lastRangeUri = segmentUri.AbsoluteUri;
                lastRangeEnd = start + rangeLength;
            }

            segments.Add(new(segmentUri, duration, mediaSequence + segments.Count, byteRange, currentKey,
                currentMapUri, currentMapRange));

            duration = 0;
            pendingRangeLength = null;
            pendingRangeOffset = null;
        }

        return segments;
    }

    public static bool TryParseIv(string value, out byte[]? iv)
    {
        iv = null;
        var hex = value.Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (hex.Length is 0 or > 32) return false;

        foreach (var c in hex)
            if (!Uri.IsHexDigit(c)) return false;

        iv = Convert.FromHexString(hex.PadLeft(32, '0'));
        return true;
    }

    public static byte[] ResolveIv(HlsKey? key, long mediaSequence)
    {
        if (key?.Iv is { Length: 16 } iv) return iv;
        var result = new byte[16];
        var sequence = (ulong)mediaSequence;
        for (var i = 0; i < 8; i++)
            result[15 - i] = (byte)(sequence >> (i * 8));
        return result;
    }

    private static bool IsCodecAllowed(string? codecs, bool allowAv1, bool allowVp9)
    {
        if (string.IsNullOrWhiteSpace(codecs)) return true;
        foreach (var codec in codecs.Split(','))
        {
            var name = codec.Trim().ToLowerInvariant();
            if (name.StartsWith("av01", StringComparison.Ordinal) && !allowAv1) return false;
            if ((name.StartsWith("vp09", StringComparison.Ordinal) || name.StartsWith("vp9", StringComparison.Ordinal)) &&
                !allowVp9) return false;
        }
        return true;
    }

    private static long? ParseLong(Dictionary<string, string> attrs, string key) =>
        attrs.GetValueOrDefault(key) is { } value &&
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static int? ParseResolutionHeight(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution)) return null;
        var x = resolution.IndexOf('x');
        return x >= 0 && int.TryParse(resolution[(x + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
            ? height
            : null;
    }

    private static HlsByteRange ParseByteRange(string value, long defaultOffset)
    {
        var at = value.IndexOf('@');
        var lengthPart = at >= 0 ? value[..at] : value;
        var offsetPart = at >= 0 ? value[(at + 1)..] : null;
        long.TryParse(lengthPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var length);
        var offset = offsetPart is not null &&
                     long.TryParse(offsetPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : defaultOffset;
        return new(length, offset);
    }

    private static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (text[i] == ',' || char.IsWhiteSpace(text[i]))) i++;
            if (i >= text.Length) break;

            var eq = text.IndexOf('=', i);
            if (eq < 0) break;
            var key = text[i..eq].Trim();
            i = eq + 1;

            string value;
            if (i < text.Length && text[i] == '"')
            {
                i++;
                var start = i;
                while (i < text.Length && text[i] != '"') i++;
                value = text[start..i];
                if (i < text.Length) i++;
                var comma = text.IndexOf(',', i);
                i = comma < 0 ? text.Length : comma + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && text[i] != ',') i++;
                value = text[start..i].Trim();
                if (i < text.Length) i++;
            }

            if (key.Length > 0) result[key] = value;
        }
        return result;
    }
}
