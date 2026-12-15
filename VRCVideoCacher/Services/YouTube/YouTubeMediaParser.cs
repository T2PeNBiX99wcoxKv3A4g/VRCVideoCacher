using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.YouTube;

public static class YouTubeMediaParser
{
    public static YouTubeMedia Parse(string videoId, JObject playerResponse, YouTubeFormatParseOptions? options = null)
    {
        options ??= new();
        var playability = YouTubePlayabilityParser.Parse(playerResponse);
        var videoDetails = playerResponse["videoDetails"] as JObject;
        var microformat = playerResponse["microformat"]?["playerMicroformatRenderer"] as JObject;
        var liveDetails = microformat?["liveBroadcastDetails"] as JObject;

        var isLive = ParseBool(videoDetails?["isLive"]) ?? ParseBool(liveDetails?["isLiveNow"]);
        var liveContent = ParseBool(videoDetails?["isLiveContent"]);
        var isUpcoming = ParseBool(videoDetails?["isUpcoming"]);
        var isPostLive = ParseBool(videoDetails?["isPostLiveDvr"]);
        var liveStatus = isPostLive == true ? "post_live"
            : isLive == true ? "is_live"
            : isUpcoming == true ? "is_upcoming"
            : liveContent == true ? "was_live"
            : isLive == false || liveContent == false ? "not_live"
            : null;
        var isActuallyLive = isLive == true || liveStatus == "is_live";

        var streamingData = playerResponse["streamingData"] as JObject;
        var hls = ResolveManifestUrl(streamingData?["hlsManifestUrl"]?.Value<string>(), options.NSolutions);
        var dash = ResolveManifestUrl(streamingData?["dashManifestUrl"]?.Value<string>(), options.NSolutions);
        var rawSabrUrl = streamingData?["serverAbrStreamingUrl"]?.Value<string>();
        if (!string.IsNullOrEmpty(rawSabrUrl))
            rawSabrUrl = rawSabrUrl.Replace(".c.youtube.com/videoplayback", ".googlevideo.com/videoplayback");
        var sabrUrl = rawSabrUrl is null
            ? null
            : ResolveUrlQueries(rawSabrUrl, options.NSolutions, potToken: null);

        var ustreamerConfig = playerResponse["playerConfig"]?["mediaCommonConfig"]
            ?["mediaUstreamerRequestConfig"]?["videoPlaybackUstreamerConfig"]?.Value<string>();

        var formats = new List<YouTubeFormat>();
        foreach (var raw in EnumerateRawFormats(streamingData))
        {
            if (raw is not JObject stream || stream["itag"] is null)
                continue;

            var hasDrm = stream["drmFamilies"] is JObject or JArray || stream["drmFamilies"] is JValue { Type: JTokenType.Boolean } drm && drm.Value<bool>();
            if (hasDrm)
                continue;

            var url = ResolveFormatUrl(stream, options);
            if (!string.IsNullOrEmpty(url))
                formats.Add(CreateFormat(stream, options, url, "https", null));

            if (!options.IncludeSabr || !options.Profile.SupportsSabr || string.IsNullOrEmpty(sabrUrl) ||
                string.IsNullOrEmpty(ustreamerConfig))
                continue;
            if (stream["captionTrack"] is not null)
                continue;

            var acodec = stream["acodec"]?.Value<string>() ?? MimeCodecs(stream["mimeType"]?.Value<string>()).Audio ?? "none";
            var vcodec = stream["vcodec"]?.Value<string>() ?? MimeCodecs(stream["mimeType"]?.Value<string>()).Video ?? "none";
            var hasVideo = !string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(vcodec);
            var hasAudio = !string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(acodec);
            if (hasVideo && hasAudio)
                continue;

            var itag = ParseInt(stream["itag"]) ?? 0;
            var sabr = new YouTubeSabrConfig
            {
                ClientName = options.Profile.Name,
                ClientVersion = options.Profile.ClientVersion,
                OsName = options.Profile.OsName,
                OsVersion = options.Profile.OsVersion,
                DeviceMake = options.Profile.DeviceMake,
                DeviceModel = options.Profile.DeviceModel,
                AndroidSdkVersion = options.Profile.AndroidSdkVersion,
                ClientInfoClientName = options.Profile.ClientName,
                Xtags = stream["xtags"]?.Value<string>(),
                LastModified = ParseLong(stream["lastModified"]),
                Itag = itag,
                TargetDurationSec = ParseDouble(stream["targetDurationSec"]),
                VideoPlaybackUstreamerConfig = ustreamerConfig,
                PoToken = string.IsNullOrEmpty(options.PoToken) ? null : options.PoToken,
                LiveStatus = liveStatus,
                VideoId = videoId
            };
            formats.Add(CreateFormat(stream, options, sabrUrl, "sabr", sabr));
        }

        var thumbnails = videoDetails?["thumbnail"]?["thumbnails"] as JArray;
        var thumbnail = thumbnails?.LastOrDefault()?["url"]?.Value<string>();

        return new()
        {
            Id = videoId,
            Title = videoDetails?["title"]?.Value<string>(),
            Author = videoDetails?["author"]?.Value<string>(),
            ChannelId = videoDetails?["channelId"]?.Value<string>(),
            Duration = ParseDouble(videoDetails?["lengthSeconds"]),
            IsLive = isActuallyLive,
            LiveStatus = liveStatus,
            Description = videoDetails?["shortDescription"]?.Value<string>(),
            ThumbnailUrl = thumbnail,
            WebpageUrl = $"https://www.youtube.com/watch?v={videoId}",
            Playability = playability,
            HlsManifestUrl = hls,
            DashManifestUrl = dash,
            ServerAbrStreamingUrl = sabrUrl,
            Formats = formats,
            PoToken = string.IsNullOrEmpty(options.PoToken) ? null : options.PoToken,
            VisitorData = options.VisitorData,
            PlayerUrl = options.PlayerUrl,
            ClientName = options.Profile.Name,
            RawPlayerResponse = playerResponse
        };
    }

    private static IEnumerable<JToken> EnumerateRawFormats(JObject? streamingData)
    {
        if (streamingData is null)
            yield break;
        if (streamingData["formats"] is JArray formats)
            foreach (var item in formats)
                yield return item;
        if (streamingData["adaptiveFormats"] is JArray adaptive)
            foreach (var item in adaptive)
                yield return item;
    }

    private static YouTubeFormat CreateFormat(JObject raw, YouTubeFormatParseOptions options, string? url,
        string protocol, YouTubeSabrConfig? sabr)
    {
        var itag = ParseInt(raw["itag"]) ?? 0;
        var mime = raw["mimeType"]?.Value<string>();
        var parsedMime = ParseMime(mime);
        var audioTrack = raw["audioTrack"] as JObject;
        var trackId = audioTrack?["id"]?.Value<string>();
        var language = string.IsNullOrEmpty(trackId) ? null : trackId.Split('.')[0];
        var displayName = audioTrack?["displayName"]?.Value<string>() ?? string.Empty;
        var languagePreference = -1;
        if (audioTrack is not null)
        {
            if (displayName.Contains("descriptive", StringComparison.OrdinalIgnoreCase))
            {
                language = string.IsNullOrEmpty(language) ? "desc" : $"{language}-desc";
                languagePreference = -10;
            }
            else if (displayName.Contains("original", StringComparison.OrdinalIgnoreCase))
                languagePreference = 10;
            else if (ParseBool(audioTrack["audioIsDefault"]) == true)
                languagePreference = 5;
        }

        var isDrc = ParseBool(raw["isDrc"]) ?? false;
        var isVb = ParseBool(raw["isVb"]) ?? false;
        var isSr = ParseBool(raw["isSuperResolution"]) ?? false;
        var fps = ParseDouble(raw["fps"]);
        if (fps <= 1)
            fps = null;
        var bitrate = ParseDouble(raw["averageBitrate"]) ?? ParseDouble(raw["bitrate"]);
        double? tbr = bitrate is { } b ? b / 1000 : null;

        var vcodec = raw["vcodec"]?.Value<string>() ?? parsedMime.Video ?? (parsedMime.IsAudioOnly ? "none" : null);
        var acodec = raw["acodec"]?.Value<string>() ?? parsedMime.Audio ?? (parsedMime.IsVideoOnly ? "none" : null);

        var formatId = itag.ToString();
        formatId += isDrc ? "-drc" : isSr ? "-sr" : isVb ? "-vb" : string.Empty;

        return new()
        {
            Itag = itag,
            FormatId = formatId,
            Url = url,
            MimeType = mime,
            Ext = parsedMime.Ext,
            Container = parsedMime.Container,
            VCodec = vcodec,
            ACodec = acodec,
            Width = ParseInt(raw["width"]),
            Height = ParseInt(raw["height"]),
            Fps = fps,
            Tbr = tbr,
            Filesize = ParseLong(raw["contentLength"]),
            Quality = raw["quality"]?.Value<string>(),
            QualityLabel = raw["qualityLabel"]?.Value<string>(),
            AudioQuality = raw["audioQuality"]?.Value<string>(),
            Language = language,
            LanguagePreference = languagePreference,
            DynamicRange = ParseDynamicRange(raw),
            Protocol = protocol,
            Xtags = raw["xtags"]?.Value<string>(),
            LastModified = ParseLong(raw["lastModified"]),
            TargetDurationSec = ParseDouble(raw["targetDurationSec"]),
            AudioChannels = ParseInt(raw["audioChannels"]),
            AudioSampleRate = ParseInt(raw["audioSampleRate"]),
            IsDrc = isDrc,
            IsVoiceBoosted = isVb,
            IsSuperResolution = isSr,
            Sabr = sabr
        };
    }

    private static string? ResolveFormatUrl(JObject raw, YouTubeFormatParseOptions options)
    {
        var url = raw["url"]?.Value<string>();
        if (string.IsNullOrEmpty(url))
        {
            var cipher = raw["signatureCipher"]?.Value<string>() ?? raw["cipher"]?.Value<string>();
            if (string.IsNullOrEmpty(cipher))
                return null;
            var cipherUrl = YouTubeUrlHelpers.ParseSignatureCipherUrl(cipher);
            var encrypted = YouTubeUrlHelpers.ParseSignatureCipherEncryptedSignature(cipher);
            if (string.IsNullOrEmpty(cipherUrl) || string.IsNullOrEmpty(encrypted))
                return null;

            var challenge = YouTubeUrlHelpers.BuildSignatureChallenge(encrypted.Length);
            string? sigFunction = null;
            options.SigSolutions?.TryGetValue(challenge, out sigFunction);
            var signature = YouTubeUrlHelpers.SolveSignature(encrypted, sigFunction);
            if (signature is null)
                return null;
            var sp = YouTubeUrlHelpers.ParseSignatureCipherParameter(cipher);
            url = cipherUrl + (cipherUrl.Contains('?') ? "&" : "?") + $"{sp}={signature}";
        }

        return ResolveUrlQueries(url, options.NSolutions, options.PoToken);
    }

    private static string ResolveUrlQueries(string url, IReadOnlyDictionary<string, string>? nSolutions,
        string? potToken)
    {
        if (YouTubeUrlHelpers.GetQueryValue(url, "n") is { } n &&
            nSolutions?.TryGetValue(n, out var solved) == true)
            url = YouTubeUrlHelpers.SetQueryValue(url, "n", solved);
        if (!string.IsNullOrEmpty(potToken))
            url = YouTubeUrlHelpers.SetQueryValue(url, "pot", potToken);
        return url;
    }

    private static string? ResolveManifestUrl(string? url, IReadOnlyDictionary<string, string>? nSolutions)
    {
        if (string.IsNullOrEmpty(url))
            return url;
        var challenge = YouTubeUrlHelpers.GetManifestNChallenge(url);
        if (challenge is null || nSolutions?.TryGetValue(challenge, out var solved) != true ||
            string.IsNullOrEmpty(solved))
            return url;
        return YouTubeUrlHelpers.ReplaceManifestNChallenge(url, challenge, solved);
    }

    private static string ParseDynamicRange(JObject raw)
    {
        if (raw["dynamic_range"]?.Value<string>() is { Length: > 0 } explicitRange)
            return explicitRange;
        var color = raw["colorInfo"] as JObject;
        var transfer = color?["transferCharacteristics"]?.Value<string>() ?? string.Empty;
        if (transfer.Contains("2084", StringComparison.OrdinalIgnoreCase) ||
            transfer.Contains("PQ", StringComparison.OrdinalIgnoreCase))
            return "HDR10";
        if (transfer.Contains("B67", StringComparison.OrdinalIgnoreCase) ||
            transfer.Contains("HLG", StringComparison.OrdinalIgnoreCase))
            return "HLG";
        return "SDR";
    }

    private static (string? Ext, string? Container, string? Video, string? Audio, bool IsVideoOnly, bool IsAudioOnly)
        ParseMime(string? mime)
    {
        if (string.IsNullOrEmpty(mime))
            return (null, null, null, null, false, false);
        var parts = mime.Split(';', 2);
        var container = parts[0].Trim();
        var ext = container switch
        {
            "video/mp4" => "mp4",
            "audio/mp4" => "m4a",
            "video/webm" => "webm",
            "audio/webm" => "webm",
            "video/3gpp" => "3gp",
            "audio/3gpp" => "3gp",
            _ => container.Contains('/') ? container[(container.IndexOf('/') + 1)..] : container
        };
        string? video = null;
        string? audio = null;
        if (parts.Length > 1)
        {
            var codecsIndex = parts[1].IndexOf("codecs=", StringComparison.OrdinalIgnoreCase);
            if (codecsIndex >= 0)
            {
                var codecs = parts[1][(codecsIndex + "codecs=".Length)..].Trim().Trim('"');
                foreach (var codec in codecs.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (IsAudioCodec(codec)) audio ??= codec;
                    else video ??= codec;
                }
            }
        }

        return (ext, container.StartsWith("video/") || container.StartsWith("audio/") ? container : null,
            video, audio, video is not null && audio is null, audio is not null && video is null);
    }

    private static (string? Video, string? Audio) MimeCodecs(string? mime)
    {
        var parsed = ParseMime(mime);
        return (parsed.Video, parsed.Audio);
    }

    private static bool IsAudioCodec(string codec) =>
        codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("opus", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("vorbis", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("ac-3", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("ec-3", StringComparison.OrdinalIgnoreCase);

    private static bool? ParseBool(JToken? token) => token switch
    {
        JValue { Type: JTokenType.Boolean } value => value.Value<bool>(),
        JValue { Type: JTokenType.String } value when bool.TryParse(value.Value<string>(), out var parsed) => parsed,
        _ => null
    };

    private static int? ParseInt(JToken? token)
    {
        if (token is null || token.Type == JTokenType.Null)
            return null;
        if (int.TryParse(token.ToString(), out var parsed))
            return parsed;
        return double.TryParse(token.ToString(), out var d) ? (int)d : null;
    }

    private static long? ParseLong(JToken? token)
    {
        if (token is null || token.Type == JTokenType.Null)
            return null;
        if (long.TryParse(token.ToString(), out var parsed))
            return parsed;
        return double.TryParse(token.ToString(), out var d) ? (long)d : null;
    }

    private static double? ParseDouble(JToken? token)
    {
        if (token is null || token.Type == JTokenType.Null)
            return null;
        return double.TryParse(token.ToString(), out var parsed) ? parsed : null;
    }
}
