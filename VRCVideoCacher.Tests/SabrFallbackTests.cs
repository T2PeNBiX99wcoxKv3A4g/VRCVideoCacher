using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Tests;

public class SabrFallbackTests
{
    [Fact]
    public async Task FailedSabrFetchQueuesNormalDownload()
    {
        var config = ConfigManager.Instance.Config;
        var previousRestream = config.SabrRestreamEnabled;
        var previousCache = config.CacheYouTube;
        config.SabrRestreamEnabled = true;
        config.CacheYouTube = true;

        var started = new TaskCompletionSource<VideoInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<VideoInfo> onStarted = video =>
        {
            if (video.VideoId == "fallbackVid") started.TrySetResult(video);
        };
        Action<VideoInfo, bool> onCompleted = (video, success) =>
        {
            if (video.VideoId == "fallbackVid") completed.TrySetResult(success);
        };
        VideoDownloader.OnDownloadStarted += onStarted;
        VideoDownloader.OnDownloadCompleted += onCompleted;
        try
        {
            var video = new VideoInfo
            {
                VideoUrl = "not a url",
                VideoId = "fallbackVid",
                UrlType = UrlType.Other,
                DownloadFormat = DownloadFormat.MP4
            };

            SabrRestreamService.EnsureCached(video, "SABR fetch failed: test");

            var winner = await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(started.Task, winner);
            await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            VideoDownloader.OnDownloadStarted -= onStarted;
            VideoDownloader.OnDownloadCompleted -= onCompleted;
            config.SabrRestreamEnabled = previousRestream;
            config.CacheYouTube = previousCache;
        }
    }
}
