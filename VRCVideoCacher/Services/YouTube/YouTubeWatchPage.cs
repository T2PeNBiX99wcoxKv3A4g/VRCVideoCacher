using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.YouTube;

public sealed partial class YouTubeWatchPage
{
    public JObject YtCfg { get; init; } = new();
    public string? ApiKey { get; init; }
    public string? ClientVersion { get; init; }
    public string? VisitorData { get; init; }
    public string? PlayerUrl { get; init; }
    public string? UserSessionId { get; init; }
    public string? DelegatedSessionId { get; init; }
    /// <summary>Account dataSyncId (delegated||user); required to bind the web GVS PO token when logged in.</summary>
    public string? DataSyncId { get; init; }

    /// <summary>
    /// The <c>html5_generate_content_po_token</c> experiment binds the GVS PO token to the video ID,
    /// overriding the session binding (visitorData / dataSyncId). Mirrors yt-dlp's
    /// <c>_gvs_bind_to_video_id</c> detection.
    /// </summary>
    public bool GvsPoTokenBoundToVideoId { get; init; }
    public int? SessionIndex { get; init; }
    public bool LoggedIn { get; init; }
    public int? SignatureTimestamp { get; init; }
    public JObject? InitialPlayerResponse { get; init; }

    public static YouTubeWatchPage Parse(string html)
    {
        var cfg = new JObject();
        foreach (Match match in YtCfgRegex().Matches(html))
        {
            if (TryParseObject(match.Groups[1].Value) is { } part)
                cfg.Merge(part, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        }

        if (cfg.Count == 0 && TryExtractAssignedObject(html, "ytcfg.set(") is { } single)
            cfg.Merge(single);

        var initialPlayer = TryExtractAssignedObject(html, "ytInitialPlayerResponse");

        var apiKey = cfg["INNERTUBE_API_KEY"]?.Value<string>() ?? StringField(html, "INNERTUBE_API_KEY");
        var clientVersion = cfg["INNERTUBE_CLIENT_VERSION"]?.Value<string>()
                            ?? cfg["INNERTUBE_CONTEXT"]?["client"]?["clientVersion"]?.Value<string>()
                            ?? StringField(html, "INNERTUBE_CLIENT_VERSION");
        var visitorData = cfg["VISITOR_DATA"]?.Value<string>()
                          ?? cfg["INNERTUBE_CONTEXT"]?["client"]?["visitorData"]?.Value<string>()
                          ?? StringField(html, "VISITOR_DATA");
        var playerUrl = cfg["PLAYER_JS_URL"]?.Value<string>()
                        ?? FindFirstJsUrl(cfg["WEB_PLAYER_CONTEXT_CONFIGS"] as JObject)
                        ?? StringField(html, "jsUrl");

        var userSessionId = cfg["USER_SESSION_ID"]?.Value<string>();
        var delegatedSessionId = cfg["DELEGATED_SESSION_ID"]?.Value<string>();
        var dataSyncId = cfg["DATASYNC_ID"]?.Value<string>()
                         ?? initialPlayer?["responseContext"]?["mainAppWebResponseContext"]?["datasyncId"]
                             ?.Value<string>();
        if (!string.IsNullOrEmpty(dataSyncId))
        {
            var parts = dataSyncId.Split("||", 2);
            if (parts.Length == 2 && !string.IsNullOrEmpty(parts[1]))
            {
                delegatedSessionId ??= parts[0];
                userSessionId ??= parts[1];
            }
            else
            {
                userSessionId ??= parts[0];
            }
        }

        int? sessionIndex = int.TryParse(cfg["SESSION_INDEX"]?.ToString(), out var parsedSessionIndex)
            ? parsedSessionIndex
            : null;
        int? signatureTimestamp = int.TryParse(cfg["STS"]?.ToString(), out var parsedSts) ? parsedSts : null;

        return new()
        {
            YtCfg = cfg,
            ApiKey = apiKey,
            ClientVersion = clientVersion,
            VisitorData = visitorData,
            PlayerUrl = playerUrl,
            UserSessionId = userSessionId,
            DelegatedSessionId = delegatedSessionId,
            DataSyncId = dataSyncId,
            GvsPoTokenBoundToVideoId = HasExperimentFlag(cfg, "html5_generate_content_po_token"),
            SessionIndex = sessionIndex,
            LoggedIn = cfg["LOGGED_IN"]?.Value<bool?>() ?? false,
            SignatureTimestamp = signatureTimestamp,
            InitialPlayerResponse = initialPlayer
        };
    }

    public static JObject? TryExtractAssignedObject(string text, string marker)
    {
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
            return null;
        var start = text.IndexOf('{', index + marker.Length);
        return start < 0 ? null : TryReadBalancedObject(text, start);
    }

    private static JObject? TryReadBalancedObject(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == '{')
                depth++;
            else if (c == '}' && --depth == 0)
                return TryParseObject(text[start..(i + 1)]);
        }

        return null;
    }

    private static JObject? TryParseObject(string json)
    {
        try
        {
            return JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    private static string? StringField(string html, string name)
    {
        var match = Regex.Match(html, $"\"{Regex.Escape(name)}\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        return match.Success ? Regex.Unescape(match.Groups[1].Value) : null;
    }

    private static bool HasExperimentFlag(JObject cfg, string flag)
    {
        if (cfg["WEB_PLAYER_CONTEXT_CONFIGS"] is not JObject configs)
            return false;
        foreach (var property in configs.Properties())
        {
            if (property.Value is not JObject config ||
                config["serializedExperimentFlags"]?.Value<string>() is not { Length: > 0 } flags)
                continue;
            foreach (var pair in flags.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                var key = DecodeQueryValue(separator >= 0 ? pair[..separator] : pair);
                var value = separator >= 0 ? DecodeQueryValue(pair[(separator + 1)..]) : string.Empty;
                if (key.Equals(flag, StringComparison.Ordinal) && value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static string DecodeQueryValue(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static string? FindFirstJsUrl(JObject? configs)
    {
        if (configs is null)
            return null;
        foreach (var property in configs.Properties())
            if (property.Value is JObject obj && obj["jsUrl"]?.Value<string>() is { } url)
                return url;
        return null;
    }

    [GeneratedRegex(@"ytcfg\.set\s*\(\s*(\{.*?\})\s*\)\s*;", RegexOptions.Singleline)]
    private static partial Regex YtCfgRegex();
}
