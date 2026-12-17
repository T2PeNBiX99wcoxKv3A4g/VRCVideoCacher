using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.ViewModels;

public partial class DownloadItemViewModel : ViewModelBase
{
    public string VideoUrl { get; init; } = string.Empty;
    public string VideoId { get; init; } = string.Empty;
    public string UrlType { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;

    [RelayCommand]
    private async Task CopyUrl()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var clipboard = desktop.MainWindow?.Clipboard;
            if (clipboard != null && !string.IsNullOrEmpty(VideoUrl))
                await clipboard.SetTextAsync(VideoUrl);
        }
    }
}

public partial class DownloadQueueViewModel : ViewModelBase
{
    [ObservableProperty] public partial DownloadItemViewModel? CurrentDownload { get; set; }

    [ObservableProperty] public partial string CurrentStatus { get; set; } = "Idle";

    [ObservableProperty] public partial string ManualUrl { get; set; } = string.Empty;

    [ObservableProperty] public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty] public partial double CurrentProgress { get; set; }

    [ObservableProperty] public partial bool CurrentProgressIndeterminate { get; set; } = true;

    public ObservableCollection<DownloadItemViewModel> QueuedDownloads { get; } = [];

    private int _progressUpdateScheduled;

    public DownloadQueueViewModel()
    {
        RefreshQueue();

        VideoDownloader.OnDownloadStarted += OnDownloadStarted;
        VideoDownloader.OnDownloadCompleted += OnDownloadCompleted;
        VideoDownloader.OnQueueChanged += OnQueueChanged;
        SabrRestreamService.OnStreamsChanged += OnStreamsChanged;
        StatusService.Changed += OnProgressChanged;
    }

    private void OnProgressChanged()
    {
        // StatusService fires for every progress report; coalesce to one pending UI update.
        if (Interlocked.Exchange(ref _progressUpdateScheduled, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _progressUpdateScheduled, 0);
            double? progress;
            if (VideoDownloader.Instance.GetCurrentDownload() != null)
            {
                progress = VideoDownloader.Instance.GetCurrentDownloadProgress();
            }
            else
            {
                var streams = SabrRestreamService.GetActiveStreams();
                progress = streams.Count > 0 ? streams[0].Progress : null;
            }
            ApplyProgress(progress);
        });
    }

    private void OnStreamsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            RefreshActive();
            if (CurrentDownload is null && QueuedDownloads.Count == 0)
                CurrentStatus = "Idle";
        });
    }

    private void OnDownloadStarted(VideoInfo video)
    {
        Dispatcher.UIThread.InvokeAsync(RefreshQueue);
    }

    private void OnDownloadCompleted(VideoInfo video, bool success)
    {
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            CurrentDownload = null;
            CurrentStatus = success ? "Completed" : "Failed";
            StatusMessage = success
                ? $"Downloaded: {video.VideoId}"
                : $"Failed to download: {video.VideoId}";
            RefreshQueue();
        });
    }

    private void OnQueueChanged()
    {
        Dispatcher.UIThread.InvokeAsync(RefreshQueue);
    }

    [RelayCommand]
    private void RefreshQueue()
    {
        QueuedDownloads.Clear();

        var queue = VideoDownloader.Instance.GetQueueSnapshot();
        foreach (var video in queue)
            QueuedDownloads.Add(CreateItem(video.VideoUrl, video.VideoId, video.UrlType.ToString(),
                video.DownloadFormat.ToString()));

        RefreshActive();
        if (CurrentDownload == null && QueuedDownloads.Count == 0)
            CurrentStatus = "Idle";
    }

    private void RefreshActive()
    {
        var current = VideoDownloader.Instance.GetCurrentDownload();
        if (current != null)
        {
            CurrentDownload = CreateItem(current.VideoUrl, current.VideoId, current.UrlType.ToString(),
                current.DownloadFormat.ToString());
            CurrentStatus = $"Downloading {current.VideoId}...";
            ApplyProgress(VideoDownloader.Instance.GetCurrentDownloadProgress());
            return;
        }

        var streams = SabrRestreamService.GetActiveStreams();
        if (streams.Count > 0)
        {
            var stream = streams[0];
            CurrentDownload = CreateItem(stream.VideoUrl, stream.VideoId, "YouTube",
                stream.IsLive ? "SABR Live" : "SABR");
            CurrentStatus = string.Format(Localizer.Get("StatusStreaming"), stream.VideoId);
            ApplyProgress(stream.Progress);
            return;
        }

        CurrentDownload = null;
        ApplyProgress(null);
    }

    private void ApplyProgress(double? progress)
    {
        CurrentProgress = progress ?? 0;
        CurrentProgressIndeterminate = progress is null;
    }

    private static DownloadItemViewModel CreateItem(string videoUrl, string videoId, string urlType, string format) =>
        new()
        {
            VideoUrl = videoUrl,
            VideoId = videoId,
            UrlType = urlType,
            Format = format
        };

    [RelayCommand]
    private async Task AddManualDownload()
    {
        if (string.IsNullOrWhiteSpace(ManualUrl))
        {
            StatusMessage = "Please enter a URL";
            return;
        }

        await Try.Run(async () =>
        {
            var videoInfo = await VideoId.Instance.GetVideoId(ManualUrl, true);
            if (videoInfo != null)
            {
                VideoDownloader.Instance.QueueDownload(videoInfo);
                StatusMessage = $"Added to queue: {videoInfo.VideoId}";
                ManualUrl = string.Empty;
            }
            else
                StatusMessage = "Could not parse URL";
        }).OnFailure(ex =>
        {
            StatusMessage = $"Error: {ex}";
            return Unit.TaskValue;
        });
    }

    [RelayCommand]
    private void ClearQueue()
    {
        VideoDownloader.Instance.ClearQueue();
        StatusMessage = "Download queue cleared";
    }
}