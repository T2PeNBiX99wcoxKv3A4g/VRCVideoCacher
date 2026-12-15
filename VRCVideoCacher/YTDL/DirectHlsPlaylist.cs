using System.Globalization;
using System.Text;

namespace VRCVideoCacher.YTDL;

public sealed record HlsVariant(Uri Uri, long Bandwidth, string? Codecs, int? Height, string? AudioGroup = null);

public sealed record HlsAudioRendition(
    string GroupId,
    string? Name,
    string? Language,
    bool Default,
    bool AutoSelect,
    Uri? Uri);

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

public sealed record HlsMediaPlaylist(
    IReadOnlyList<HlsSegment> Segments,
    bool IsEndList,
    string? PlaylistType,
    int? TargetDuration)
{
    public bool IsVod => IsEndList || string.Equals(PlaylistType, "VOD", StringComparison.OrdinalIgnoreCase);

    public bool HasInitMap => Segments.Any(segment => segment.MapUri is not null);
}

/// <summary>
/// Parser and selector for HLS (m3u8) playlists. Kept free of HTTP and ffmpeg so the playlist rules
/// (variant selection, audio renditions, live flags, byte ranges, AES-128 key/IV) can be unit tested
/// without a server.
/// </summary>
public static class DirectHlsPlaylist
{
    public static bool LooksLikePlaylist(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            data = data[3..];

        var i = 0;
        while (i < data.Length && data[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0x0B or 0x0C)
            i++;

        if (i < data.Length && data[i] >= 0x80)
            return LooksLikePlaylist(Encoding.UTF8.GetString(data));

        return data[i..].StartsWith("#EXTM3U"u8);
    }

    public static bool LooksLikePlaylist(string content)
    {
        var span = content.AsSpan();
        if (span.StartsWith("\uFEFF", StringComparison.Ordinal))
            span = span[1..];
        return span.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal);
    }

    public static bool IsMasterPlaylist(string content) =>
        content.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static bool UsesFragmentedMp4(string content) =>
        content.Contains("#EXT-X-MAP:", StringComparison.Ordinal);

    public static IReadOnlyList<HlsVariant> ParseMasterPlaylist(string content, Uri baseUri)
    {
        var variants = new List<HlsVariant>();
        Dictionary<string, string>? pending = null;

        var remaining = content.AsSpan();
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            var rawLine = newline >= 0 ? remaining[..newline] : remaining;
            remaining = newline >= 0 ? remaining[(newline + 1)..] : ReadOnlySpan<char>.Empty;

            var line = rawLine.Trim();
            if (line.IsEmpty) continue;

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pending = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
                continue;
            }

            if (line[0] == '#' || pending is null) continue;

            var bandwidth = ParseLong(pending, "BANDWIDTH") ?? ParseLong(pending, "AVERAGE-BANDWIDTH") ?? 0;
            var height = ParseResolutionHeight(pending.GetValueOrDefault("RESOLUTION"));
            var codecs = pending.GetValueOrDefault("CODECS");
            var audioGroup = pending.GetValueOrDefault("AUDIO") is { Length: > 0 } group ? group : null;
            variants.Add(new(new(baseUri, line.ToString()), bandwidth, codecs, height, audioGroup));
            pending = null;
        }

        return variants;
    }

    public static IReadOnlyList<HlsAudioRendition> ParseAudioRenditions(string content, Uri baseUri)
    {
        var renditions = new List<HlsAudioRendition>();

        var remaining = content.AsSpan();
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            var rawLine = newline >= 0 ? remaining[..newline] : remaining;
            remaining = newline >= 0 ? remaining[(newline + 1)..] : ReadOnlySpan<char>.Empty;

            var line = rawLine.Trim();
            if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)) continue;

            var attrs = ParseAttributes(line["#EXT-X-MEDIA:".Length..]);
            if (!string.Equals(attrs.GetValueOrDefault("TYPE"), "AUDIO", StringComparison.OrdinalIgnoreCase)) continue;
            if (attrs.GetValueOrDefault("GROUP-ID") is not { Length: > 0 } groupId) continue;

            var uri = attrs.GetValueOrDefault("URI") is { Length: > 0 } uriValue ? new Uri(baseUri, uriValue) : null;
            renditions.Add(new(
                groupId,
                attrs.GetValueOrDefault("NAME"),
                attrs.GetValueOrDefault("LANGUAGE"),
                IsYes(attrs.GetValueOrDefault("DEFAULT")),
                IsYes(attrs.GetValueOrDefault("AUTOSELECT")),
                uri));
        }

        return renditions;
    }

    public static HlsAudioRendition? SelectAudioRendition(
        IReadOnlyList<HlsAudioRendition> renditions,
        string? groupId,
        string? preferredLanguage = null)
    {
        if (renditions.Count == 0) return null;

        var group = string.IsNullOrEmpty(groupId)
            ? renditions
            : renditions.Where(r => string.Equals(r.GroupId, groupId, StringComparison.Ordinal)).ToList();
        if (group.Count == 0) return null;

        var defaults = group.Where(r => r.Default).ToList();
        if (defaults.Count > 0) return PickAudio(defaults, preferredLanguage);

        var autoSelect = group.Where(r => r.AutoSelect).ToList();
        if (autoSelect.Count > 0) return PickAudio(autoSelect, preferredLanguage);

        if (!string.IsNullOrWhiteSpace(preferredLanguage))
        {
            var languageMatch = group
                .Where(r => MatchesLanguage(r, preferredLanguage) && r.Uri is not null)
                .ToList();
            if (languageMatch.Count > 0) return PickAudio(languageMatch, preferredLanguage);
        }

        return group.FirstOrDefault(r => r.Uri is not null) ?? group[0];
    }

    public static HlsVariant? SelectBestVariant(
        IReadOnlyList<HlsVariant> variants,
        int? maxHeight = null,
        bool allowAv1 = true,
        bool allowVp9 = true)
    {
        if (variants.Count == 0) return null;

        var hasCodecAllowed = false;
        foreach (var variant in variants)
            if (IsCodecAllowed(variant.Codecs, allowAv1, allowVp9))
            {
                hasCodecAllowed = true;
                break;
            }

        // When no variant passes the codec filter, fall back to all variants — and still apply the
        // height filter to that widened set, matching the original two-stage selection.
        var hasHeightAllowed = false;
        foreach (var variant in variants)
        {
            if (hasCodecAllowed && !IsCodecAllowed(variant.Codecs, allowAv1, allowVp9)) continue;
            if (maxHeight is not { } max || variant.Height is not { } height || height <= max)
            {
                hasHeightAllowed = true;
                break;
            }
        }

        HlsVariant? best = null;
        foreach (var variant in variants)
        {
            if (hasCodecAllowed && !IsCodecAllowed(variant.Codecs, allowAv1, allowVp9)) continue;
            if (hasHeightAllowed && maxHeight is { } max && variant.Height is { } height && height > max) continue;
            if (best is null || variant.Bandwidth > best.Bandwidth)
                best = variant;
        }

        return best;
    }

    public static IReadOnlyList<HlsSegment> ParseMediaPlaylist(string content, Uri baseUri) =>
        ParseMediaPlaylistInfo(content, baseUri).Segments;

    public static HlsMediaPlaylist ParseMediaPlaylistInfo(string content, Uri baseUri)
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
        var isEndList = false;
        string? playlistType = null;
        int? targetDuration = null;

        var remaining = content.AsSpan();
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            var rawLine = newline >= 0 ? remaining[..newline] : remaining;
            remaining = newline >= 0 ? remaining[(newline + 1)..] : ReadOnlySpan<char>.Empty;

            var line = rawLine.Trim();
            if (line.IsEmpty) continue;

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                if (long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var sequence))
                    mediaSequence = sequence;
                continue;
            }

            if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                isEndList = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-PLAYLIST-TYPE:", StringComparison.Ordinal))
            {
                playlistType = line["#EXT-X-PLAYLIST-TYPE:".Length..].Trim().ToString();
                continue;
            }

            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                if (int.TryParse(line["#EXT-X-TARGETDURATION:".Length..].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var target))
                    targetDuration = target;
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
                    if (long.TryParse(range[(at + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                            out var offset))
                        pendingRangeOffset = offset;
                }
                else if (long.TryParse(range, NumberStyles.Integer, CultureInfo.InvariantCulture, out var length))
                {
                    pendingRangeLength = length;
                }
                continue;
            }

            if (line[0] == '#') continue;

            var segmentUri = new Uri(baseUri, line.ToString());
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

        return new(segments, isEndList, playlistType, targetDuration);
    }

    public static TimeSpan GetLiveRefreshInterval(int? targetDuration) =>
        TimeSpan.FromSeconds(Math.Clamp(targetDuration ?? 1, 1, 60));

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

    private static HlsAudioRendition PickAudio(List<HlsAudioRendition> candidates, string? preferredLanguage) =>
        (preferredLanguage is { Length: > 0 } ? candidates.FirstOrDefault(r => MatchesLanguage(r, preferredLanguage)) : null)
        ?? candidates.FirstOrDefault(r => r.Uri is not null)
        ?? candidates[0];

    private static bool MatchesLanguage(HlsAudioRendition rendition, string preferred)
    {
        var value = preferred.Trim();
        if (value.Length == 0) return false;

        var language = rendition.Language?.Trim();
        if (language is { Length: > 0 } &&
            (language.Equals(value, StringComparison.OrdinalIgnoreCase) ||
             language.StartsWith(value + "-", StringComparison.OrdinalIgnoreCase) ||
             value.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase)))
            return true;

        return rendition.Name?.Trim().Equals(value, StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsYes(string? value) =>
        string.Equals(value?.Trim(), "YES", StringComparison.OrdinalIgnoreCase);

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

    private static Dictionary<string, string> ParseAttributes(ReadOnlySpan<char> text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (text[i] == ',' || char.IsWhiteSpace(text[i]))) i++;
            if (i >= text.Length) break;

            var eqRel = text[i..].IndexOf('=');
            if (eqRel < 0) break;
            var eq = i + eqRel;
            var key = text[i..eq].Trim();
            i = eq + 1;

            string value;
            if (i < text.Length && text[i] == '"')
            {
                i++;
                var start = i;
                while (i < text.Length && text[i] != '"') i++;
                value = text[start..i].ToString();
                if (i < text.Length) i++;
                var commaRel = text[i..].IndexOf(',');
                i = commaRel < 0 ? text.Length : i + commaRel + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && text[i] != ',') i++;
                value = text[start..i].Trim().ToString();
                if (i < text.Length) i++;
            }

            if (key.Length > 0) result[key.ToString()] = value;
        }
        return result;
    }
}
