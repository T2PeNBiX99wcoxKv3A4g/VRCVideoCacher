using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.YouTube;

/// <summary>
/// Produces a legacy extractor-shaped JSON object from the typed media model so existing consumers
/// (SabrExtractor, VideoId metadata readers) can consume it unchanged.
/// </summary>
public static class YouTubeJsonAdapter
{
    public static JObject ToExtractorJson(YouTubeMedia media)
    {
        var root = new JObject();
        Set(root, "_type", "video");
        Set(root, "id", media.Id);
        Set(root, "title", media.Title);
        Set(root, "author", media.Author);
        Set(root, "author_name", media.Author);
        Set(root, "uploader", media.Author);
        Set(root, "channel", media.Author);
        Set(root, "channel_id", media.ChannelId);
        Set(root, "duration", media.Duration);
        Set(root, "is_live", media.IsLive);
        Set(root, "live_status", media.LiveStatus);
        Set(root, "description", media.Description);
        Set(root, "thumbnail", media.ThumbnailUrl);
        Set(root, "webpage_url", media.WebpageUrl);
        Set(root, "extractor", "youtube");
        Set(root, "extractor_key", "Youtube");
        Set(root, "po_token", media.PoToken);
        Set(root, "hls_manifest_url", media.HlsManifestUrl);
        Set(root, "dash_manifest_url", media.DashManifestUrl);
        Set(root, "formats", new JArray(media.Formats.Select(FormatToJson)));
        return root;
    }

    private static JObject FormatToJson(YouTubeFormat format)
    {
        var json = new JObject();
        Set(json, "format_id", format.FormatId);
        Set(json, "url", format.Url);
        Set(json, "ext", format.Ext);
        Set(json, "container", format.Container);
        Set(json, "vcodec", format.VCodec);
        Set(json, "acodec", format.ACodec);
        Set(json, "width", format.Width);
        Set(json, "height", format.Height);
        Set(json, "fps", format.Fps is { } fps ? (long)Math.Round(fps) : null);
        Set(json, "tbr", format.Tbr);
        Set(json, "filesize", format.Filesize);
        Set(json, "language", format.Language);
        Set(json, "language_preference", format.LanguagePreference);
        Set(json, "dynamic_range", format.DynamicRange);
        Set(json, "protocol", format.Protocol);
        Set(json, "quality", format.Quality);
        Set(json, "format_note", format.QualityLabel);
        if (format.Sabr is not { } sabr)
            return json;

        var config = new JObject();
        Set(config, "client_name", sabr.ClientName);
        Set(config, "client_version", sabr.ClientVersion);
        Set(config, "os_name", sabr.OsName);
        Set(config, "os_version", sabr.OsVersion);
        Set(config, "device_make", sabr.DeviceMake);
        Set(config, "device_model", sabr.DeviceModel);
        Set(config, "android_sdk_version", sabr.AndroidSdkVersion);
        Set(config, "xtags", sabr.Xtags);
        Set(config, "itag", sabr.Itag);
        Set(config, "last_modified", sabr.LastModified);
        Set(config, "target_duration_sec", sabr.TargetDurationSec);
        Set(config, "video_id", sabr.VideoId);
        Set(config, "live_status", sabr.LiveStatus);
        Set(config, "video_playback_ustreamer_config", sabr.VideoPlaybackUstreamerConfig);
        Set(config, "po_token", sabr.PoToken);

        var clientInfo = new JObject();
        Set(clientInfo, "client_name", sabr.ClientInfoClientName);
        Set(clientInfo, "client_version", sabr.ClientVersion);
        Set(clientInfo, "os_name", sabr.OsName);
        Set(clientInfo, "os_version", sabr.OsVersion);
        Set(clientInfo, "device_make", sabr.DeviceMake);
        Set(clientInfo, "device_model", sabr.DeviceModel);
        Set(clientInfo, "android_sdk_version", sabr.AndroidSdkVersion);
        config["client_info"] = clientInfo;
        json["_sabr_config"] = config;
        return json;
    }

    private static void Set(JObject obj, string key, object? value) =>
        obj[key] = value switch
        {
            null => JValue.CreateNull(),
            JToken token => token,
            string text => new JValue(text),
            bool flag => new JValue(flag),
            int number => new JValue(number),
            long number => new JValue(number),
            double number => new JValue(number),
            _ => JToken.FromObject(value)
        };
}
