using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.YouTube;

public enum YouTubePlayabilityKind
{
    Ok,
    Unavailable,
    LoginRequired,
    AgeRestricted,
    BotCheck,
    Error
}

public sealed class YouTubePlayability
{
    public YouTubePlayabilityKind Kind { get; init; } = YouTubePlayabilityKind.Ok;
    public string Status { get; init; } = "OK";
    public string? Reason { get; init; }
    public string? Subreason { get; init; }
    public bool IsError => Kind != YouTubePlayabilityKind.Ok;
    public string Message => Reason ?? Subreason ?? Status;
}

public sealed class YouTubePlayabilityException(string videoId, YouTubePlayability playability)
    : Exception($"[{playability.Kind}] {videoId}: {playability.Message}")
{
    public string VideoId { get; } = videoId;
    public YouTubePlayability Playability { get; } = playability;
}

public sealed class YouTubeExtractionException(string message) : Exception(message);

public sealed class YouTubeClientProfile
{
    /// <summary>Internal extractor profile name, e.g. "web" or "android_vr".</summary>
    public required string Name { get; init; }

    /// <summary>Innertube clientName, e.g. "WEB" or "ANDROID_VR".</summary>
    public required string ClientName { get; init; }

    public required int ClientNameId { get; init; }
    public required string ClientVersion { get; init; }
    public string? UserAgent { get; init; }
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? DeviceMake { get; init; }
    public string? DeviceModel { get; init; }
    public int? AndroidSdkVersion { get; init; }
    public bool FetchWatchPage { get; init; }
    public bool SupportsSabr { get; init; }
    public bool UsePot { get; init; }
    public bool UsePageClientVersion { get; init; }

    public static YouTubeClientProfile Web { get; } = new()
    {
        Name = "web",
        ClientName = "WEB",
        ClientNameId = 1,
        ClientVersion = "2.20260708.00.00",
        FetchWatchPage = true,
        SupportsSabr = true,
        UsePot = true,
        UsePageClientVersion = true
    };

    /// <summary>
    /// Downgraded TVHTML5 client. Matches the traditional default authenticated client (<c>tv_downgraded</c>):
    /// with cookies it returns direct HTTPS formats without needing a GVS PO token, as long as the
    /// request carries the cookie auth headers and the player's signatureTimestamp.
    /// </summary>
    public static YouTubeClientProfile TvDowngraded { get; } = new()
    {
        Name = "tv_downgraded",
        ClientName = "TVHTML5",
        ClientNameId = 7,
        ClientVersion = "5.20260707",
        UserAgent = "Mozilla/5.0 (ChromiumStylePlatform) Cobalt/Version",
        FetchWatchPage = true,
        SupportsSabr = false,
        UsePot = false
    };

    public static YouTubeClientProfile AndroidVr { get; } = new()
    {
        Name = "android_vr",
        ClientName = "ANDROID_VR",
        ClientNameId = 28,
        ClientVersion = "1.65.10",
        OsName = "Android",
        OsVersion = "12L",
        DeviceMake = "Oculus",
        DeviceModel = "Quest 3",
        AndroidSdkVersion = 32,
        UserAgent = "com.google.android.apps.youtube.vr.oculus/1.65.10 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip",
        FetchWatchPage = false,
        SupportsSabr = false,
        UsePot = false
    };

    public YouTubeClientProfile WithClientVersion(string version) =>
        ClientVersion == version
            ? this
            : new()
            {
                Name = Name,
                ClientName = ClientName,
                ClientNameId = ClientNameId,
                ClientVersion = version,
                UserAgent = UserAgent,
                OsName = OsName,
                OsVersion = OsVersion,
                DeviceMake = DeviceMake,
                DeviceModel = DeviceModel,
                AndroidSdkVersion = AndroidSdkVersion,
                FetchWatchPage = FetchWatchPage,
                SupportsSabr = SupportsSabr,
                UsePot = UsePot,
                UsePageClientVersion = UsePageClientVersion
            };

    public JObject CreateClientContext(string? visitorData = null)
    {
        var client = new JObject
        {
            ["clientName"] = ClientName,
            ["clientVersion"] = ClientVersion,
            ["hl"] = "en",
            ["gl"] = "US",
            ["timeZone"] = "UTC",
            ["utcOffsetMinutes"] = 0
        };
        if (!string.IsNullOrEmpty(visitorData))
            client["visitorData"] = visitorData;
        if (!string.IsNullOrEmpty(OsName))
            client["osName"] = OsName;
        if (!string.IsNullOrEmpty(OsVersion))
            client["osVersion"] = OsVersion;
        if (!string.IsNullOrEmpty(DeviceMake))
            client["deviceMake"] = DeviceMake;
        if (!string.IsNullOrEmpty(DeviceModel))
            client["deviceModel"] = DeviceModel;
        if (AndroidSdkVersion is { } sdk)
            client["androidSdkVersion"] = sdk;
        if (!string.IsNullOrEmpty(UserAgent))
            client["userAgent"] = UserAgent;
        return client;
    }
}

public sealed class YouTubeSabrConfig
{
    public string ClientName { get; init; } = "web";
    public string ClientVersion { get; init; } = "";
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? DeviceMake { get; init; }
    public string? DeviceModel { get; init; }
    public int? AndroidSdkVersion { get; init; }
    public string ClientInfoClientName { get; init; } = "WEB";
    public string? Xtags { get; init; }
    public long? LastModified { get; init; }
    public int Itag { get; init; }
    public double? TargetDurationSec { get; init; }
    public string? VideoPlaybackUstreamerConfig { get; init; }
    public string? PoToken { get; init; }
    public string? LiveStatus { get; init; }
    public string? VideoId { get; init; }
}

public sealed class YouTubeFormat
{
    public int Itag { get; init; }
    public string FormatId { get; init; } = string.Empty;
    public string? Url { get; init; }
    public string? MimeType { get; init; }
    public string? Ext { get; init; }
    public string? Container { get; init; }
    public string? VCodec { get; init; }
    public string? ACodec { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? Fps { get; init; }
    public double? Tbr { get; init; }
    public long? Filesize { get; init; }
    public string? Quality { get; init; }
    public string? QualityLabel { get; init; }
    public string? AudioQuality { get; init; }
    public string? Language { get; init; }
    public int? LanguagePreference { get; init; }
    public string DynamicRange { get; init; } = "SDR";
    public string Protocol { get; init; } = "https";
    public string? Xtags { get; init; }
    public long? LastModified { get; init; }
    public double? TargetDurationSec { get; init; }
    public int? AudioChannels { get; init; }
    public int? AudioSampleRate { get; init; }
    public bool IsDrc { get; init; }
    public bool IsVoiceBoosted { get; init; }
    public bool IsSuperResolution { get; init; }
    public bool HasDrm { get; init; }
    public YouTubeSabrConfig? Sabr { get; init; }

    public bool HasVideo =>
        !string.IsNullOrEmpty(VCodec) && !VCodec.Equals("none", StringComparison.OrdinalIgnoreCase);

    public bool HasAudio =>
        !string.IsNullOrEmpty(ACodec) && !ACodec.Equals("none", StringComparison.OrdinalIgnoreCase);

    public bool IsCombined => HasVideo && HasAudio;
}

public sealed class YouTubeMedia
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public string? Author { get; init; }
    public string? ChannelId { get; init; }
    public double? Duration { get; init; }
    public bool IsLive { get; init; }
    public string? LiveStatus { get; init; }
    public string? Description { get; init; }
    public string? ThumbnailUrl { get; init; }
    public string? WebpageUrl { get; init; }
    public YouTubePlayability Playability { get; init; } = new();
    public string? HlsManifestUrl { get; init; }
    public string? DashManifestUrl { get; init; }
    public string? ServerAbrStreamingUrl { get; init; }
    public IReadOnlyList<YouTubeFormat> Formats { get; init; } = [];
    public string? PoToken { get; init; }
    public string? VisitorData { get; init; }
    public string? PlayerUrl { get; init; }
    public string ClientName { get; init; } = "web";
    public JObject? RawPlayerResponse { get; init; }

    public JObject ToExtractorJson() => YouTubeJsonAdapter.ToExtractorJson(this);
}

public sealed record YouTubeMetadata(
    string Id,
    string? Title,
    string? Author,
    double? Duration,
    bool IsLive,
    string? LiveStatus);

public sealed record YouTubeFormatParseOptions
{
    public YouTubeClientProfile Profile { get; init; } = YouTubeClientProfile.Web;
    public string? PlayerUrl { get; init; }
    public string? VisitorData { get; init; }
    public string? PoToken { get; init; }
    public bool IncludeSabr { get; init; } = true;
    public IReadOnlyDictionary<string, string>? NSolutions { get; init; }
    public IReadOnlyDictionary<string, string>? SigSolutions { get; init; }
}
