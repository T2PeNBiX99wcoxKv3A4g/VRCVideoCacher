namespace VRCVideoCacher.Tests;

internal static class YouTubeTestFixtures
{
    public const string VideoId = "dQw4w9WgXcQ";
    public const string VisitorData = "CgtWaXNpdG9yLTEyMyIs";

    public const string WatchPageHtml =
        """
        <!DOCTYPE html>
        <html><head><script>
        ytcfg.set({"INNERTUBE_API_KEY":"TEST_API_KEY","INNERTUBE_CLIENT_VERSION":"2.20260101.00.00","VISITOR_DATA":"CgtWaXNpdG9yLTEyMyIs","PLAYER_JS_URL":"\/s\/player\/abc123\/player_ias.vflset\/en_US\/base.js"});
        </script><script>
        var ytInitialPlayerResponse = {"playabilityStatus":{"status":"OK"},"videoDetails":{"videoId":"dQw4w9WgXcQ","title":"Initial"}};
        </script></head><body></body></html>
        """;

    public const string PlayerJs = "var player=function(){return {}};";

    public const string PlayerResponseJson =
        """
        {
          "responseContext": { "visitorData": "CgtWaXNpdG9yLTEyMyIs" },
          "playabilityStatus": { "status": "OK" },
          "videoDetails": {
            "videoId": "dQw4w9WgXcQ",
            "title": "Test Video",
            "author": "Test Author",
            "channelId": "UC1234567890",
            "lengthSeconds": "212",
            "isLive": false,
            "isLiveContent": false,
            "shortDescription": "A test description",
            "thumbnail": {
              "thumbnails": [
                { "url": "https://i.ytimg.com/vi/dQw4w9WgXcQ/default.jpg", "width": 120, "height": 90 },
                { "url": "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", "width": 480, "height": 360 }
              ]
            }
          },
          "streamingData": {
            "expiresInSeconds": "21540",
            "formats": [
              {
                "itag": 18,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=18&n=formatN&expire=1",
                "mimeType": "video/mp4; codecs=\"avc1.42001E, mp4a.40.2\"",
                "bitrate": 500000,
                "width": 640,
                "height": 360,
                "fps": 30,
                "quality": "medium",
                "qualityLabel": "360p",
                "audioQuality": "AUDIO_QUALITY_LOW",
                "audioSampleRate": "44100",
                "audioChannels": 2,
                "contentLength": "1234567",
                "vcodec": "avc1.42001E",
                "acodec": "mp4a.40.2"
              },
              {
                "itag": 22,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=22&n=formatN2&expire=1",
                "mimeType": "video/mp4; codecs=\"avc1.64001F, mp4a.40.2\"",
                "bitrate": 2000000,
                "width": 1280,
                "height": 720,
                "fps": 30,
                "quality": "hd720",
                "qualityLabel": "720p",
                "audioQuality": "AUDIO_QUALITY_MEDIUM",
                "vcodec": "avc1.64001F",
                "acodec": "mp4a.40.2"
              }
            ],
            "adaptiveFormats": [
              {
                "itag": 137,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=137&n=adaptiveN&expire=1",
                "mimeType": "video/mp4; codecs=\"avc1.640028\"",
                "bitrate": 4600000,
                "averageBitrate": 4200000,
                "width": 1920,
                "height": 1080,
                "fps": 30,
                "quality": "hd1080",
                "qualityLabel": "1080p",
                "contentLength": "50000000",
                "vcodec": "avc1.640028",
                "acodec": "none",
                "lastModified": "1700000000000000",
                "xtags": "CgA="
              },
              {
                "itag": 140,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=140&n=adaptiveN&expire=1",
                "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"",
                "bitrate": 130000,
                "averageBitrate": 128000,
                "quality": "tiny",
                "audioQuality": "AUDIO_QUALITY_MEDIUM",
                "audioSampleRate": "44100",
                "audioChannels": 2,
                "contentLength": "3000000",
                "vcodec": "none",
                "acodec": "mp4a.40.2",
                "audioTrack": { "id": "en.4", "displayName": "English original", "audioIsDefault": true }
              },
              {
                "itag": 251,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=251&n=adaptiveN&expire=1",
                "mimeType": "audio/webm; codecs=\"opus\"",
                "bitrate": 160000,
                "averageBitrate": 150000,
                "quality": "tiny",
                "audioQuality": "AUDIO_QUALITY_MEDIUM",
                "contentLength": "3500000",
                "vcodec": "none",
                "acodec": "opus",
                "isDrc": true,
                "audioTrack": { "id": "en.5", "displayName": "English original", "audioIsDefault": false }
              },
              {
                "itag": 299,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=299&n=adaptiveN&expire=1",
                "mimeType": "video/mp4; codecs=\"avc1.64002A\"",
                "bitrate": 6500000,
                "averageBitrate": 6000000,
                "width": 1920,
                "height": 1080,
                "fps": 60,
                "quality": "hd1080",
                "qualityLabel": "1080p60",
                "contentLength": "70000000",
                "vcodec": "avc1.64002A",
                "acodec": "none"
              },
              {
                "itag": 401,
                "signatureCipher": "url=https%3A%2F%2Frr1---sn.googlevideo.com%2Fvideoplayback%3Fitag%3D401%26n%3DsigN%26expire%3D1&s=ABCDEF&sp=sig",
                "mimeType": "video/mp4; codecs=\"av01.0.08M.08\"",
                "bitrate": 3000000,
                "width": 1920,
                "height": 1080,
                "fps": 60,
                "quality": "hd1080",
                "qualityLabel": "1080p60",
                "vcodec": "av01.0.08M.08",
                "acodec": "none"
              }
            ],
            "hlsManifestUrl": "https://manifest.googlevideo.com/api/manifest/hls_variant/itag/0/n/manifestN/index.m3u8",
            "dashManifestUrl": "https://manifest.googlevideo.com/api/manifest/dash/id/1/n/dashN/index.mpd",
            "serverAbrStreamingUrl": "https://rr1---sn.googlevideo.com/videoplayback?itag=0&n=sabrN&expire=1"
          },
          "playerConfig": {
            "mediaCommonConfig": {
              "mediaUstreamerRequestConfig": {
                "videoPlaybackUstreamerConfig": "BASE64USTREAMER"
              }
            }
          }
        }
        """;

    public const string LivePlayerResponseJson =
        """
        {
          "playabilityStatus": { "status": "OK" },
          "videoDetails": {
            "videoId": "dQw4w9WgXcQ",
            "title": "Live Test",
            "author": "Live Author",
            "lengthSeconds": "0",
            "isLive": true,
            "isLiveContent": true
          },
          "streamingData": {
            "adaptiveFormats": [
              {
                "itag": 140,
                "url": "https://rr1---sn.googlevideo.com/videoplayback?itag=140&n=liveN&expire=1",
                "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"",
                "averageBitrate": 128000,
                "vcodec": "none",
                "acodec": "mp4a.40.2",
                "lastModified": "1700000000000001",
                "targetDurationSec": 2
              }
            ],
            "serverAbrStreamingUrl": "https://rr1---sn.googlevideo.com/videoplayback?itag=0&n=liveN&expire=1"
          },
          "playerConfig": {
            "mediaCommonConfig": {
              "mediaUstreamerRequestConfig": {
                "videoPlaybackUstreamerConfig": "LIVEUSTREAMER"
              }
            }
          }
        }
        """;

    public const string UnavailableJson =
        """{"playabilityStatus":{"status":"UNPLAYABLE","reason":"Video unavailable"}}""";

    public const string BotCheckJson =
        """{"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm you’re not a bot"}}""";

    public const string AgeRestrictedJson =
        """{"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm your age","subreason":{"runs":[{"text":"This video may be inappropriate for some users."}]}}}""";

    public const string LegacyAgeGateJson =
        """{"playabilityStatus":{"status":"OK","desktopLegacyAgeGateReason":1}}""";

    public const string LoginRequiredJson =
        """{"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Please sign in"}}""";

    public const string GenericErrorJson =
        """{"playabilityStatus":{"status":"ERROR","reason":"Something went wrong"}}""";

    public const string HlsMasterPlaylist =
        """
        #EXTM3U
        #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,FRAME-RATE=30.000,CODECS="avc1.64001F,mp4a.40.2"
        https://manifest.googlevideo.com/api/manifest/hls_variant/itag/22/index.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,FRAME-RATE=60.000,CODECS="avc1.640028,mp4a.40.2"
        https://manifest.googlevideo.com/api/manifest/hls_variant/itag/299/index.m3u8
        """;
}
