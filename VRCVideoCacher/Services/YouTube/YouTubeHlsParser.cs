using System.Text.RegularExpressions;

namespace VRCVideoCacher.Services.YouTube;

public static partial class YouTubeHlsParser
{
    public static IReadOnlyList<YouTubeFormat> ParseMasterPlaylist(string playlistUrl, string content,
        string? poToken = null)
    {
        var formats = new List<YouTubeFormat>();
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;
            var attributes = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
            string? variantLine = null;
            for (var j = i + 1; j < lines.Length; j++)
            {
                var candidate = lines[j].Trim();
                if (candidate.Length == 0)
                    continue;
                if (candidate.StartsWith('#'))
                    continue;
                variantLine = candidate;
                break;
            }

            if (variantLine is null)
                continue;

            var url = Uri.TryCreate(new Uri(playlistUrl), variantLine, out var resolved)
                ? resolved.AbsoluteUri
                : variantLine;
            if (!string.IsNullOrEmpty(poToken))
                url = YouTubeUrlHelpers.SetQueryValue(url, "pot", poToken);

            var bandwidth = attributes.TryGetValue("BANDWIDTH", out var bw) && double.TryParse(bw, out var parsedBw)
                ? parsedBw
                : (double?)null;
            int? width = null;
            int? height = null;
            if (attributes.TryGetValue("RESOLUTION", out var resolution))
            {
                var parts = resolution.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                {
                    width = w;
                    height = h;
                }
            }

            var codecs = attributes.GetValueOrDefault("CODECS") ?? string.Empty;
            var (vcodec, acodec) = ParseCodecs(codecs);
            var fps = attributes.TryGetValue("FRAME-RATE", out var frameRate) &&
                      double.TryParse(frameRate, System.Globalization.CultureInfo.InvariantCulture, out var parsedFps)
                ? parsedFps
                : (double?)null;

            formats.Add(new()
            {
                FormatId = bandwidth is { } value ? $"hls-{value:0}" : $"hls-{formats.Count}",
                Url = url,
                Ext = "mp4",
                Container = "video/mp4",
                VCodec = vcodec,
                ACodec = acodec,
                Width = width,
                Height = height,
                Fps = fps,
                Tbr = bandwidth / 1000,
                Quality = height is { } h2 ? $"hd{h2}" : "medium",
                QualityLabel = height is { } h3 ? $"{h3}p" : null,
                DynamicRange = "SDR",
                Protocol = "m3u8_native"
            });
        }

        return formats;
    }

    private static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex().Matches(text))
        {
            var value = match.Groups[2].Value.Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1];
            result[match.Groups[1].Value] = value;
        }

        return result;
    }

    private static (string VCodec, string ACodec) ParseCodecs(string codecs)
    {
        if (string.IsNullOrWhiteSpace(codecs))
            return ("avc1", "mp4a");

        string? video = null;
        string? audio = null;
        foreach (var codec in codecs.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ||
                codec.StartsWith("opus", StringComparison.OrdinalIgnoreCase) ||
                codec.StartsWith("ac-3", StringComparison.OrdinalIgnoreCase) ||
                codec.StartsWith("ec-3", StringComparison.OrdinalIgnoreCase))
                audio ??= codec;
            else
                video ??= codec;
        }

        return (video ?? "none", audio ?? "none");
    }

    [GeneratedRegex(@"([A-Z0-9-]+)=(""[^""]*""|[^,]*)")]
    private static partial Regex AttributeRegex();
}
