using System.Text.RegularExpressions;

namespace VRCVideoCacher.Services.YouTube;

public static partial class YouTubeUrl
{
    public static bool TryGetVideoId(string? input, out string videoId)
    {
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (IdRegex().IsMatch(trimmed))
        {
            videoId = trimmed;
            return true;
        }

        var match = UrlRegex().Match(trimmed);
        if (!match.Success)
            return false;
        videoId = match.Groups[1].Value;
        return true;
    }

    public static string GetRequiredVideoId(string input) =>
        TryGetVideoId(input, out var videoId)
            ? videoId
            : throw new ArgumentException($"Not a YouTube video URL or id: {input}", nameof(input));

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex IdRegex();

    [GeneratedRegex(
        @"(?:youtube\.com\/(?:[^\/\n\s]+\/\S+\/|(?:v|e(?:mbed)?)\/|shorts\/|live\/|\S*?[?&]v=)|youtu\.be\/)([a-zA-Z0-9_-]{11})")]
    private static partial Regex UrlRegex();
}
