using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JetBrains.Annotations;
using Swan;
using VRCVideoCacher.Database;
using VRCVideoCacher.Database.Models;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;
using VRCVideoCacher.Views;

namespace VRCVideoCacher.ViewModels;

public partial class HistoryItemViewModel(History history, VideoInfoCache? meta) : ViewModelBase
{
    private static readonly IBrush YouTubeBrush = new SolidColorBrush(Color.Parse("#CC0000"));
    private static readonly IBrush PyPyDanceBrush = new SolidColorBrush(Color.Parse("#4A90D9"));
    private static readonly IBrush VRDancingBrush = new SolidColorBrush(Color.Parse("#7B68EE"));
    private static readonly IBrush NicoVideoBrush = new SolidColorBrush(Color.Parse("#252525"));
    private static readonly IBrush OtherBrush = new SolidColorBrush(Color.Parse("#555555"));

    public int Key { get; init; } = history.Key;
    public DateTime Timestamp { get; init; } = history.Timestamp.ToLocalTime();
    public string Url { get; init; } = history.Url;
    public string? Id { get; init; } = history.Id;
    [PublicAPI] public UrlType Type { get; init; } = history.Type;
    public string? Author { get; private set; } = meta?.Author;
    public bool HasAuthor => !string.IsNullOrEmpty(Author);

    private readonly VideoInfoCache? _meta = meta;
    private string? _title = meta?.Title;

    public string DisplayTitle => !string.IsNullOrEmpty(_title) ? _title : Url.Truncate(60, "...")!;

    public string TypeBadge => Type switch
    {
        UrlType.YouTube => "YouTube",
        UrlType.PyPyDance => "PyPyDance",
        UrlType.VRDancing => "VRDancing",
        UrlType.NicoVideo => "NicoNico",
        _ => "Other"
    };

    public IBrush TypeBadgeColor => Type switch
    {
        UrlType.YouTube => YouTubeBrush,
        UrlType.PyPyDance => PyPyDanceBrush,
        UrlType.VRDancing => VRDancingBrush,
        UrlType.NicoVideo => NicoVideoBrush,
        _ => OtherBrush
    };

    public string? ThumbnailUrl { get; private set; }

    public void SetMetadata(string? title, string? thumbnailUrl)
    {
        if (!string.IsNullOrEmpty(title))
        {
            _title = title;
            OnPropertyChanged(nameof(DisplayTitle));
        }

        if (!string.IsNullOrEmpty(thumbnailUrl))
        {
            ThumbnailUrl = thumbnailUrl;
            OnPropertyChanged(nameof(ThumbnailUrl));
        }
    }

    public async Task<(string? DisplayTitle, string? ThumbnailUrl)> LoadMetadataAsync()
    {
        if (Id != null)
        {
            // The initial join already loaded complete metadata for this row; avoid a second DB query.
            var hasCompleteMeta = _meta != null &&
                                  !string.IsNullOrEmpty(_meta.Title) &&
                                  !string.IsNullOrEmpty(_meta.Author);
            var videoInfo = hasCompleteMeta
                ? _meta
                : Type switch
                {
                    UrlType.YouTube => await YouTubeMetadataService.GetVideoMetadataAsync(Id),
                    UrlType.NicoVideo => await NicoVideoApiService.Instance.GetVideoMetadataAsync(Id),
                    _ => null
                };

            if (!string.IsNullOrEmpty(videoInfo?.Title) && _title != videoInfo.Title)
            {
                _title = videoInfo.Title;
                OnPropertyChanged(nameof(DisplayTitle));
            }

            if (!string.IsNullOrEmpty(videoInfo?.Author) && Author != videoInfo.Author)
            {
                Author = videoInfo.Author;
                OnPropertyChanged(nameof(Author));
            }

            // Load thumbnail
            var thumbnailPath = ThumbnailManager.GetThumbnail(Id);
            if (string.IsNullOrEmpty(thumbnailPath))
                thumbnailPath = Type switch
                {
                    UrlType.YouTube => await YouTubeMetadataService.GetThumbnail(Id),
                    UrlType.NicoVideo => await NicoVideoApiService.Instance.GetThumbnail(Id),
                    _ => null
                };

            if (!string.IsNullOrEmpty(thumbnailPath) && ThumbnailUrl != thumbnailPath)
            {
                ThumbnailUrl = thumbnailPath;
                OnPropertyChanged(nameof(ThumbnailUrl));
            }
        }

        return (DisplayTitle, ThumbnailUrl);
    }

    [RelayCommand]
    private void OpenUrl()
    {
        Try.Run(() => Process.Start(new ProcessStartInfo
        {
            FileName = Url,
            UseShellExecute = true
        }));
    }

    [RelayCommand]
    private async Task CopyUrl()
    {
        if (Application.Current?.ApplicationLifetime is
            IClassicDesktopStyleApplicationLifetime desktop)
        {
            var clipboard = desktop.MainWindow?.Clipboard;
            if (clipboard != null)
                await clipboard.SetTextAsync(Url);
        }
    }

    [RelayCommand]
    private async Task Delete()
    {
        // Removes the video from history entirely (all of its play records), so it doesn't just reappear
        // from an earlier play. DatabaseManager raises OnPlayHistoryChanged, which the list refreshes on.
        await DatabaseManager.DeletePlayHistoryForVideoAsync(Id, Url);
    }
}

public partial class HistoryViewModel : ViewModelBase
{
    [ObservableProperty] public partial string SearchFilter { get; set; } = string.Empty;

    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty] public partial int MaxSize { get; set; } = 1000;
    public ObservableCollection<HistoryItemViewModel> HistoryItems { get; } = [];
    public ObservableCollection<HistoryItemViewModel> FilteredHistoryItems { get; } = [];

    public HistoryViewModel()
    {
        DatabaseManager.OnPlayHistoryAdded += () => Dispatcher.UIThread.InvokeAsync(async () => await Refresh());
        DatabaseManager.OnPlayHistoryChanged += () => Dispatcher.UIThread.InvokeAsync(async () => await Refresh());
        ConfigManager.OnConfigChanged += LoadFromConfig;
        LoadFromConfig();

        // NB: deliberately NOT subscribing to OnVideoInfoCacheUpdated. The background metadata load writes
        // to VideoInfoCache, which raises that event — refreshing on it looped endlessly, and the old fix
        // (a guard that dropped refreshes while metadata loaded) also swallowed delete-triggered refreshes.
        // Metadata is applied to the rows in place by LoadMetadata, so a full reload here isn't needed.

        Dispatcher.UIThread.InvokeAsync(async () => await Refresh());
    }

    private bool _isLoadingConfig;

    private void LoadFromConfig()
    {
        _isLoadingConfig = true;
        try
        {
            MaxSize = ConfigManager.Instance.Config.HistoryMaxSize;
        }
        finally
        {
            _isLoadingConfig = false;
        }
    }

    partial void OnMaxSizeChanged(int value)
    {
        if (_isLoadingConfig || value <= 0)
            return;

        var config = ConfigManager.Instance.Config;
        config.HistoryMaxSize = value;
        ConfigManager.Instance.TrySaveConfigWithoutWait(false);
        // The list is filtered by the new cap, so reload it.
        _ = Dispatcher.UIThread.InvokeAsync(Refresh);
    }

    partial void OnSearchFilterChanged(string value)
    {
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        FilteredHistoryItems.Clear();

        var filter = SearchFilter.Trim();
        foreach (var item in HistoryItems)
            if (filter.Length == 0 ||
                !string.IsNullOrEmpty(item.DisplayTitle) &&
                item.DisplayTitle.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(item.Id) &&
                item.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(item.Url) &&
                item.Url.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(item.Author) &&
                item.Author.Contains(filter, StringComparison.OrdinalIgnoreCase))
                FilteredHistoryItems.Add(item);

        StatusText = filter.Length == 0
            ? string.Format(Localizer.Get("EntriesCountFormat"), HistoryItems.Count)
            : string.Format(Localizer.Get("VideosCountFormat"), FilteredHistoryItems.Count, HistoryItems.Count);
    }

    private bool _isLoadingMetadata;
    private readonly List<HistoryItemViewModel> _pendingMetadata = [];
    private bool _isRefreshing;
    private bool _refreshPending;

    [RelayCommand]
    private async Task Refresh()
    {
        if (_isRefreshing)
        {
            _refreshPending = true;
            return;
        }

        _isRefreshing = true;
        try
        {
            do
            {
                _refreshPending = false;
                await RefreshCoreAsync();
            } while (_refreshPending);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async Task RefreshCoreAsync()
    {
        var fresh = await DatabaseManager
            .GetVideoHistoryAsCacheAsync(ConfigManager.Instance.Config.HistoryMaxSize, true);

        // Reuse the existing row VMs (keyed by the play record's PK) so their already-loaded thumbnails and
        // commands survive. Only rows genuinely new to the list are freshly created — so a delete just drops
        // one row, leaving every other image and delete button untouched (no flicker, no stale click target).
        var existing = HistoryItems.ToDictionary(i => i.Key);
        var desired = new List<HistoryItemViewModel>(fresh.Count);
        var newItems = new List<HistoryItemViewModel>();
        foreach (var item in fresh)
            if (existing.TryGetValue(item.Key, out var reused))
                desired.Add(reused);
            else
            {
                desired.Add(item);
                newItems.Add(item);
            }

        // Apply as an in-place diff rather than Clear()+re-add, so unchanged containers are never torn down.
        var desiredKeys = new HashSet<int>(desired.Select(d => d.Key));
        for (var i = HistoryItems.Count - 1; i >= 0; i--)
            if (!desiredKeys.Contains(HistoryItems[i].Key))
                HistoryItems.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < HistoryItems.Count && ReferenceEquals(HistoryItems[i], desired[i]))
                continue;

            var found = -1;
            for (var j = i + 1; j < HistoryItems.Count; j++)
                if (ReferenceEquals(HistoryItems[j], desired[i]))
                {
                    found = j;
                    break;
                }

            if (found >= 0)
                HistoryItems.Move(found, i);
            else
                HistoryItems.Insert(i, desired[i]);
        }

        ApplyFilter();

        // Only genuinely-new rows need their titles/thumbnails fetched.
        QueueMetadata(newItems);
    }

    private void QueueMetadata(List<HistoryItemViewModel> items)
    {
        items.RemoveAll(item => item.Id == null);
        if (items.Count == 0)
            return;
        if (_isLoadingMetadata)
        {
            _pendingMetadata.AddRange(items);
            return;
        }

        LoadMetadata(items);
    }

    private void LoadMetadata(List<HistoryItemViewModel> items)
    {
        _isLoadingMetadata = true;

        _ = Task.Run(async () =>
        {
            foreach (var groupedItems in items.GroupBy(h => h.Id))
            {
                (string? DisplayTitle, string? ThumbnailUrl)? metadata = null;
                foreach (var item in groupedItems)
                    if (metadata == null)
                        metadata = await item.LoadMetadataAsync();
                    else
                        item.SetMetadata(metadata.Value.DisplayTitle, metadata.Value.ThumbnailUrl);
            }

            Dispatcher.UIThread.Post(() =>
            {
                _isLoadingMetadata = false;
                if (!string.IsNullOrWhiteSpace(SearchFilter))
                    ApplyFilter();
                if (_pendingMetadata.Count > 0)
                {
                    var next = _pendingMetadata.ToList();
                    _pendingMetadata.Clear();
                    LoadMetadata(next);
                }
            });
        });
    }

    [RelayCommand]
    private static async Task ClearAll()
    {
        if (Application.Current?.ApplicationLifetime is not
            IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var confirmed = await ConfirmWindow.ShowAsync(
            desktop.MainWindow!,
            Localizer.Get("ClearAllHistory"),
            Localizer.Get("ClearAllHistoryConfirm"));
        if (confirmed)
            await DatabaseManager.ClearPlayHistoryAsync();
    }
}