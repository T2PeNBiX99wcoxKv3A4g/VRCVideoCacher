using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.YouTube;

public sealed record YouTubeChallengeSet(
    IReadOnlyList<string> NChallenges,
    IReadOnlyList<int> SignatureLengths);

public static class YouTubeChallengeCollector
{
    public static YouTubeChallengeSet Collect(JObject playerResponse)
    {
        var nChallenges = new SortedSet<string>(StringComparer.Ordinal);
        var sigLengths = new SortedSet<int>();
        var streamingData = playerResponse["streamingData"] as JObject;
        if (streamingData is null)
            return new([], []);

        foreach (var collectionName in new[] { "formats", "adaptiveFormats" })
            if (streamingData[collectionName] is JArray formats)
                foreach (var raw in formats.OfType<JObject>())
                {
                    var url = raw["url"]?.Value<string>();
                    if (string.IsNullOrEmpty(url))
                    {
                        var cipher = raw["signatureCipher"]?.Value<string>() ?? raw["cipher"]?.Value<string>();
                        if (!string.IsNullOrEmpty(cipher))
                        {
                            url = YouTubeUrlHelpers.ParseSignatureCipherUrl(cipher);
                            var encrypted = YouTubeUrlHelpers.ParseSignatureCipherEncryptedSignature(cipher);
                            if (!string.IsNullOrEmpty(encrypted))
                                sigLengths.Add(encrypted.Length);
                        }
                    }

                    if (YouTubeUrlHelpers.GetQueryValue(url, "n") is { Length: > 0 } n)
                        nChallenges.Add(n);
                }

        AddUrlChallenges(streamingData["serverAbrStreamingUrl"]?.Value<string>(), nChallenges);
        AddManifestChallenge(streamingData["hlsManifestUrl"]?.Value<string>(), nChallenges);
        AddManifestChallenge(streamingData["dashManifestUrl"]?.Value<string>(), nChallenges);
        return new(nChallenges.ToList(), sigLengths.ToList());
    }

    private static void AddUrlChallenges(string? url, ISet<string> nChallenges)
    {
        if (YouTubeUrlHelpers.GetQueryValue(url, "n") is { Length: > 0 } n)
            nChallenges.Add(n);
    }

    private static void AddManifestChallenge(string? url, ISet<string> nChallenges)
    {
        if (YouTubeUrlHelpers.GetManifestNChallenge(url) is { Length: > 0 } n)
            nChallenges.Add(n);
    }
}
