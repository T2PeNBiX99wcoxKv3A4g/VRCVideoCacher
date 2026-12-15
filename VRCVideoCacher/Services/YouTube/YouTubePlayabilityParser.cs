using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.YouTube;

public static class YouTubePlayabilityParser
{
    private static readonly string[] BotCheckMarkers =
    [
        "not a bot",
        "confirm you're not a bot",
        "confirm you’re not a bot",
        "captcha",
        "unusual traffic"
    ];

    private static readonly string[] AgeMarkers =
    [
        "confirm your age",
        "age-restricted",
        "age restricted",
        "inappropriate",
        "age_verification_required",
        "age_check_required",
        "age verification"
    ];

    public static YouTubePlayability Parse(JObject playerResponse)
    {
        var statusToken = playerResponse["playabilityStatus"];
        if (statusToken is not JObject statusObject)
            return new();

        var status = statusObject["status"]?.Value<string>() ?? "OK";
        var reason = TextOf(statusObject["reason"]);
        var subreason = TextOf(statusObject["subreason"]);
        var combined = $"{status} {reason} {subreason}".ToLowerInvariant();
        var hasLegacyAgeGate = statusObject["desktopLegacyAgeGateReason"] is not null;

        if (hasLegacyAgeGate || AgeMarkers.Any(combined.Contains))
            return new()
            {
                Kind = YouTubePlayabilityKind.AgeRestricted,
                Status = status,
                Reason = reason,
                Subreason = subreason
            };

        if (status.Equals("OK", StringComparison.OrdinalIgnoreCase))
            return new()
            {
                Kind = YouTubePlayabilityKind.Ok,
                Status = status,
                Reason = reason,
                Subreason = subreason
            };

        if (BotCheckMarkers.Any(combined.Contains))
            return new()
            {
                Kind = YouTubePlayabilityKind.BotCheck,
                Status = status,
                Reason = reason,
                Subreason = subreason
            };

        if (status.Equals("UNPLAYABLE", StringComparison.OrdinalIgnoreCase))
            return new()
            {
                Kind = YouTubePlayabilityKind.Unavailable,
                Status = status,
                Reason = reason,
                Subreason = subreason
            };

        if (status.Equals("LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase))
            return new()
            {
                Kind = YouTubePlayabilityKind.LoginRequired,
                Status = status,
                Reason = reason,
                Subreason = subreason
            };

        return new()
        {
            Kind = YouTubePlayabilityKind.Error,
            Status = status,
            Reason = reason,
            Subreason = subreason
        };
    }

    public static string? TextOf(JToken? token) => token switch
    {
        null => null,
        JValue { Type: JTokenType.String } value => value.Value<string>(),
        JObject obj when obj["simpleText"] is { } simple => simple.Value<string>(),
        JObject obj when obj["runs"] is JArray runs => string.Concat(
            runs.Select(run => run["text"]?.Value<string>()).Where(text => text is not null)),
        _ => token.ToString()
    };
}
