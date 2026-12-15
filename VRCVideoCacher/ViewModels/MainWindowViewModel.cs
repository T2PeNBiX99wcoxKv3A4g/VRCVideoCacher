using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using VRCVideoCacher.Services;

namespace VRCVideoCacher.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private const string StatusNormalColor = "#CCCCCC";
    private const string StatusWarningColor = "#FFB74D";
    private static readonly string[] SizeSuffixes = ["B", "KB", "MB", "GB", "TB"];

    private int _statusUpdateScheduled;
    private int _cacheStatusScheduled;

    [ObservableProperty] public partial ViewModelBase CurrentView { get; set; }

    [ObservableProperty] public partial string StatusText { get; set; } = Localizer.Get("ServerRunning");

    [ObservableProperty] public partial string StatusColor { get; set; } = StatusNormalColor;

    [ObservableProperty] public partial bool StatusShowBar { get; set; }

    [ObservableProperty] public partial bool StatusIndeterminate { get; set; }

    [ObservableProperty] public partial double StatusProgress { get; set; }

    [ObservableProperty] public partial string CacheStatusText { get; set; } = "Cache: 0 B";

    [ObservableProperty] public partial string Title { get; set; } = $"VRCVideoCacher v{Program.Version}";
    public DashboardViewModel Dashboard { get; }
    public SettingsViewModel Settings { get; }
    public CacheBrowserViewModel CacheBrowser { get; }
    public DownloadQueueViewModel DownloadQueue { get; }
    public LogViewerViewModel LogViewer { get; }
    public HistoryViewModel History { get; }
    public AboutViewModel About { get; }
#if DEBUG
    public DebugViewModel Debug { get; }
#endif

    public MainWindowViewModel()
    {
        Dashboard = new();
        Settings = new();
        CacheBrowser = new();
        DownloadQueue = new();
        LogViewer = new();
        History = new();
        About = new();
#if DEBUG
        Debug = new();
#endif
        CurrentView = Dashboard;

        // Subscribe to cache changes for status bar
        CacheManager.OnCacheChanged += (_, _) => ScheduleCacheStatusUpdate();
        UpdateCacheStatus();

        // Live activity status (downloads, streaming, provisioning, warnings).
        StatusService.Changed += OnStatusChanged;
        OnStatusChanged();

        // Re-render the (localized) status text when the language changes.
        Localizer.LanguageChanged += (_, _) => OnStatusChanged();
    }

    private void ScheduleCacheStatusUpdate()
    {
        if (Interlocked.Exchange(ref _cacheStatusScheduled, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _cacheStatusScheduled, 0);
            UpdateCacheStatus();
        });
    }

    private void OnStatusChanged()
    {
        // Progress reports can fire rapidly; keep at most one pending status-bar update.
        if (Interlocked.Exchange(ref _statusUpdateScheduled, 1) != 0)
            return;
        Dispatcher.UIThread.Post(ApplyStatusSnapshot);
    }

    private void ApplyStatusSnapshot()
    {
        Interlocked.Exchange(ref _statusUpdateScheduled, 0);
        var snapshot = StatusService.Current;
        if (!snapshot.IsBusy)
        {
            StatusText = Localizer.Get("ServerRunning");
            StatusColor = StatusNormalColor;
            StatusShowBar = false;
            StatusIndeterminate = false;
            StatusProgress = 0;
            return;
        }

        var text = snapshot.Text;
        if (snapshot.ExtraCount > 0)
            text += string.Format(Localizer.Get("StatusMore"), snapshot.ExtraCount);

        StatusText = text;
        StatusColor = snapshot.Level == StatusLevel.Warning ? StatusWarningColor : StatusNormalColor;
        StatusShowBar = snapshot.ShowBar;
        StatusIndeterminate = snapshot.Indeterminate;
        StatusProgress = snapshot.Progress;
    }

    private void UpdateCacheStatus()
    {
        var size = CacheManager.Instance.GetTotalCacheSize();
        var maxSize = ConfigManager.Instance.Config.CacheMaxSizeInGb;

        if (maxSize > 0)
        {
            var maxBytes = (long)(maxSize * 1024 * 1024 * 1024);
            CacheStatusText = $"Cache: {FormatSize(size)} / {FormatSize(maxBytes)}";
        }
        else
            CacheStatusText = $"Cache: {FormatSize(size)}";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes == 0) return "0 B";
        var mag = (int)Math.Log(bytes, 1024);
        mag = Math.Min(mag, SizeSuffixes.Length - 1);
        var adjustedSize = bytes / Math.Pow(1024, mag);
        return $"{adjustedSize:N2} {SizeSuffixes[mag]}";
    }

    [RelayCommand]
    private void NavigateToDashboard() => CurrentView = Dashboard;

    [RelayCommand]
    private void NavigateToSettings() => CurrentView = Settings;

    [RelayCommand]
    private void NavigateToCacheBrowser() => CurrentView = CacheBrowser;

    [RelayCommand]
    private void NavigateToDownloadQueue() => CurrentView = DownloadQueue;

    [RelayCommand]
    private void NavigateToLogViewer() => CurrentView = LogViewer;

    [RelayCommand]
    private void NavigateToHistory() => CurrentView = History;

    [RelayCommand]
    public void NavigateToAbout() => CurrentView = About;

#if DEBUG
    [RelayCommand]
    private void NavigateToDebug() => CurrentView = Debug;
#endif
}