using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Utils;
using VRCVideoCacher.Views;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.ViewModels;

public partial class MainWindowViewModel;

public partial class DashboardViewModel : ViewModelBase
{
    [ObservableProperty] public partial bool ServerRunning { get; set; } = true;

    [ObservableProperty] public partial string ServerUrl { get; set; }

    [ObservableProperty] public partial long TotalCacheSize { get; set; }

    [ObservableProperty] public partial float MaxCacheSize { get; set; }

    [ObservableProperty] public partial int CachedVideoCount { get; set; }

    [ObservableProperty] public partial int DownloadQueueCount { get; set; }

    [ObservableProperty] public partial string CookieStatus { get; set; } = Localizer.Get("NotSet");

    [ObservableProperty] public partial string CurrentDownloadText { get; set; } = Localizer.Get("None");

    [ObservableProperty] public partial bool HostState { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMotd))]
    public partial string? Motd { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMotd))]
    public partial bool IsMotdDismissed { get; set; }

    [ObservableProperty] public partial bool CookiesFileExists { get; set; }

    public bool HasMotd => !string.IsNullOrWhiteSpace(Motd) && !IsMotdDismissed;

    // Required-tools verification (present AND functioning).
    private readonly ToolStatusItem _ffmpegTool = new("FFmpeg");
    private readonly ToolStatusItem _jsRuntimeTool = new(Localizer.Get("JsRuntimeTool"));
    private readonly ToolStatusItem _denoTool = new("Deno (PO Token)");
    private readonly ToolStatusItem _potTool = new("PO Token Provider");
    private readonly ToolStatusItem _opusTool = new("Opus-in-MP4 Codec");
    private readonly ToolStatusItem _vp9Tool = new("VP9 Codec");

    public ObservableCollection<ToolStatusItem> Tools { get; }

    private static readonly string[] ToolKeys =
        [ToolVerifier.FfmpegKey, ToolVerifier.JsRuntimeKey, ToolVerifier.DenoKey, ToolVerifier.PotProviderKey];

    // Which of the above are currently downloading/provisioning (from StatusService). Only touched on the UI thread.
    private HashSet<string> _activeToolKeys = [];

    public DashboardViewModel()
    {
        ServerUrl = ConfigManager.Instance.Config.YtdlpWebServerUrl;
        MaxCacheSize = ConfigManager.Instance.Config.CacheMaxSizeInGb;
        HostState = ElevatorManager.Instance.HasHostsLine;

        Tools = [_ffmpegTool, _jsRuntimeTool, _denoTool, _potTool, _opusTool, _vp9Tool];

        // Initial data load
        RefreshData();

        Motd = VvcConfigService.Instance.CurrentConfig.Motd;

        // Subscribe to language changes to refresh localized strings
        Localizer.LanguageChanged += (_, _) => Dispatcher.UIThread.InvokeAsync(RefreshLocalizedStrings);

        // Subscribe to events
        CacheManager.OnCacheChanged += OnCacheChanged;
        VideoDownloader.OnDownloadStarted += OnDownloadStarted;
        VideoDownloader.OnDownloadCompleted += OnDownloadCompleted;
        VideoDownloader.OnQueueChanged += OnQueueChanged;
        ConfigManager.OnConfigChanged += OnConfigChanged;
        Program.OnCookiesUpdated += OnCookiesUpdated;
        VvcConfigService.OnApiConfigChanged += OnApiConfigChanged;

        // Reflect tool downloads live: mark a tool "downloading" while its activity is active, and
        // re-verify it the moment the download finishes.
        StatusService.Changed += OnToolActivityChanged;
    }

    private void RefreshLocalizedStrings()
    {
        // Force BoolToStatusConverter to re-evaluate with new language
        OnPropertyChanged(nameof(ServerRunning));

        // Refresh directly-assigned localized strings
        if (VideoDownloader.Instance.GetCurrentDownload() == null)
            CurrentDownloadText = Localizer.Get("None");

        // Rows with localized names/detail/hint text need re-deriving for the new language.
        Dispatcher.UIThread.Post(() =>
        {
            _jsRuntimeTool.Name = Localizer.Get("JsRuntimeTool");
            _ = VerifyOneAsync(ToolVerifier.JsRuntimeKey);
            _ = VerifyOneAsync(ToolVerifier.DenoKey);
            _ = VerifyOneAsync(ToolVerifier.PotProviderKey);
            _ = VerifyOpusCodecAsync();
            _ = VerifyVp9CodecAsync();
        });
    }

    private void OnCookiesUpdated()
    {
        Dispatcher.UIThread.Post(() => _ = ValidateCookiesAsync());
    }

    private void OnApiConfigChanged()
    {
        // Fires on the hourly ToolUpdaterTask thread. Setting Motd now builds HyperlinkButton controls
        // (MarkdownText renders it as inlines), so this must happen on the UI thread.
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            var newMotd = VvcConfigService.Instance.CurrentConfig.Motd;
#if DEBUG
            if (string.IsNullOrEmpty(newMotd))
                newMotd = "Test Motd";
#endif
            if (Motd == newMotd) return;
            Motd = newMotd;
            IsMotdDismissed = false;
        });
    }

    [RelayCommand]
    private void DismissMotd()
    {
        IsMotdDismissed = true;
    }

    private void OnCacheChanged(string fileName, CacheChangeType changeType)
    {
        Dispatcher.UIThread.InvokeAsync(RefreshCacheStats);
    }

    private void OnDownloadStarted(VideoInfo video)
    {
        Dispatcher.UIThread.InvokeAsync(() => { CurrentDownloadText = $"{video.UrlType}: {video.VideoId}"; });
    }

    private void OnDownloadCompleted(VideoInfo video, bool success)
    {
        Dispatcher.UIThread.InvokeAsync(() => { CurrentDownloadText = Localizer.Get("None"); });
    }

    private void OnQueueChanged()
    {
        Dispatcher.UIThread.InvokeAsync(() => { DownloadQueueCount = VideoDownloader.Instance.GetQueueCount(); });
    }

    private void OnConfigChanged()
    {
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            ServerUrl = ConfigManager.Instance.Config.YtdlpWebServerUrl;
            MaxCacheSize = ConfigManager.Instance.Config.CacheMaxSizeInGb;
        });
        _ = ValidateCookiesAsync();
        Dispatcher.UIThread.Post(() => _ = VerifyTools());
    }

    [RelayCommand]
    private void RefreshData()
    {
        RefreshCacheStats();
        DownloadQueueCount = VideoDownloader.Instance.GetQueueCount();

        var currentDownload = VideoDownloader.Instance.GetCurrentDownload();
        CurrentDownloadText = currentDownload != null
            ? $"{currentDownload.UrlType}: {currentDownload.VideoId}"
            : Localizer.Get("None");

        _ = ValidateCookiesAsync();
        _ = VerifyTools();
    }

    [RelayCommand]
    private async Task VerifyTools()
    {
        var active = StatusService.ActiveKeys();
        _activeToolKeys = active;

        foreach (var tool in Tools)
            tool.State = ToolState.Checking;

        // A tool that is mid-download shows as "downloading" and is NOT run now (its exe is being rewritten
        // and may be locked); the completion handler verifies it once the download ends.
        await VerifyOrMark(ToolVerifier.FfmpegKey, active);
        var runtimeDownloading = active.Contains(ToolVerifier.JsRuntimeKey) ||
                                 SelectedJsRuntime() == JsRuntimeKind.Deno && active.Contains(ToolVerifier.DenoKey);
        if (runtimeDownloading)
            MarkDownloading(ToolVerifier.JsRuntimeKey);
        else
            await VerifyOneAsync(ToolVerifier.JsRuntimeKey);
        if (SabrToolsApplicable())
        {
            await VerifyOrMark(ToolVerifier.DenoKey, active);
            await VerifyOrMark(ToolVerifier.PotProviderKey, active);
        }
        else
        {
            MarkSabrDisabled(_denoTool);
            MarkSabrDisabled(_potTool);
        }

        await VerifyOpusCodecAsync();
        await VerifyVp9CodecAsync();
    }

    private static JsRuntimeKind SelectedJsRuntime() =>
        JsRuntimeLocator.ConfiguredKind(ConfigManager.Instance.Config.JsRuntime);

    private static bool SabrToolsApplicable() =>
        ConfigManager.Instance.Config.SabrRestreamEnabled || SelectedJsRuntime() == JsRuntimeKind.Deno;

    private static void MarkSabrDisabled(ToolStatusItem tool)
    {
        tool.State = ToolState.NotApplicable;
        tool.Detail = Localizer.Get("SabrDisabledTool");
    }

    /// <summary>Re-verifies a single tool row, or marks it "downloading" if its download is in flight.</summary>
    private async Task VerifyOrMark(string key, HashSet<string> active)
    {
        if (active.Contains(key))
        {
            MarkDownloading(key);
            return;
        }

        await VerifyOneAsync(key);
    }

    private async Task VerifyOneAsync(string key)
    {
        switch (key)
        {
            case ToolVerifier.FfmpegKey:
                Apply(_ffmpegTool, await ToolVerifier.VerifyFfmpegAsync());
                break;
            case ToolVerifier.JsRuntimeKey:
                ApplyJsRuntime(await ToolVerifier.VerifyJsRuntimeAsync());
                break;
            case ToolVerifier.DenoKey:
                if (!SabrToolsApplicable())
                    MarkSabrDisabled(_denoTool);
                else
                    Apply(_denoTool, await ToolVerifier.VerifyDenoAsync());
                break;
            case ToolVerifier.PotProviderKey:
                // Required whenever YouTube PO token checks run, including SABR web playback.
                if (!SabrToolsApplicable())
                    MarkSabrDisabled(_potTool);
                else
                    Apply(_potTool, await ToolVerifier.VerifyPotProviderAsync());
                break;
        }
    }

    private void ApplyJsRuntime(JsRuntimeCheck check)
    {
        switch (check.State)
        {
            case JsRuntimeCheckState.Ok:
                _jsRuntimeTool.State = ToolState.Ok;
                _jsRuntimeTool.Detail = check.Detail;
                break;
            case JsRuntimeCheckState.Fallback:
                _jsRuntimeTool.State = ToolState.Warning;
                _jsRuntimeTool.Detail = check.Detail;
                break;
            case JsRuntimeCheckState.Embedded:
                _jsRuntimeTool.State = ToolState.NotApplicable;
                _jsRuntimeTool.Detail = check.Detail;
                break;
            default:
                _jsRuntimeTool.State = ToolState.Failed;
                _jsRuntimeTool.Detail = Localizer.Get("ToolNotWorking");
                break;
        }
    }

    private void MarkDownloading(string key)
    {
        var tool = ToolForKey(key);
        if (tool is null)
            return;
        tool.State = ToolState.Checking;
        if (key == ToolVerifier.PotProviderKey)
            tool.Detail = "...";
        else
            tool.Detail = Localizer.Get("ToolDownloading");
    }

    private ToolStatusItem? ToolForKey(string key) => key switch
    {
        ToolVerifier.FfmpegKey => _ffmpegTool,
        ToolVerifier.JsRuntimeKey => _jsRuntimeTool,
        ToolVerifier.DenoKey => _denoTool,
        ToolVerifier.PotProviderKey => _potTool,
        _ => null
    };

    private void OnToolActivityChanged()
    {
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var active = StatusService.ActiveKeys();
            // Ignore ticks that don't change which tools are active (progress updates fire this a lot).
            if (active.SetEquals(_activeToolKeys))
                return;

            foreach (var key in ToolKeys)
            {
                var isActive = active.Contains(key);
                var wasActive = _activeToolKeys.Contains(key);
                switch (isActive)
                {
                    case true when !wasActive:
                        MarkDownloading(key);
                        if (key == ToolVerifier.DenoKey && SelectedJsRuntime() == JsRuntimeKind.Deno)
                            MarkDownloading(ToolVerifier.JsRuntimeKey);
                        break;
                    case false when wasActive:
                        await VerifyOneAsync(key); // download finished -> re-verify just this tool
                        if (key == ToolVerifier.DenoKey && SelectedJsRuntime() == JsRuntimeKind.Deno)
                            await VerifyOneAsync(ToolVerifier.JsRuntimeKey);
                        break;
                }
            }

            _activeToolKeys = active;
        });
    }

    private static void Apply(ToolStatusItem tool, ToolCheck check)
    {
        tool.State = check.Ok ? ToolState.Ok : ToolState.Failed;
        tool.Detail = check.Ok
            ? check.Detail
            : Localizer.Get(check.Present ? "ToolNotWorking" : "ToolNotFound");
    }

    private async Task VerifyOpusCodecAsync()
    {
        // Windows-only decode capability. Non-Windows (and "not yet probed") is not a failure.
        if (!OperatingSystem.IsWindows())
        {
            _opusTool.State = ToolState.NotApplicable;
            _opusTool.Detail = Localizer.Get("ToolNotApplicable");
            return;
        }

        // Wait for the (one-shot) decode probe rather than reading a null result the startup probe hasn't
        // finished populating yet — that was the "N/A until reverify" glitch.
        await OpusMp4Check.EnsureAsync();

        _opusTool.Hint = string.Empty;
        switch (OpusMp4Check.Supported)
        {
            case true:
                _opusTool.State = ToolState.Ok;
                _opusTool.Detail = string.Empty;
                break;
            case false:
                // Soft fallback: playback still works via AAC, so this is a warning, not a hard failure.
                _opusTool.State = ToolState.Warning;
                _opusTool.Detail = Localizer.Get("ToolAacFallback");
                _opusTool.Hint = Localizer.Get(OpusMp4Check.Reason() switch
                {
                    OpusUnsupportedReason.Windows10 => "OpusReasonWindows10",
                    OpusUnsupportedReason.UpdateMissing => "OpusReasonUpdateMissing",
                    OpusUnsupportedReason.RolloutPending => "OpusReasonRolloutPending",
                    _ => "OpusReasonUnknown"
                });
                break;
            default:
                _opusTool.State = ToolState.NotApplicable;
                _opusTool.Detail = Localizer.Get("ToolNotApplicable");
                break;
        }
    }

    private async Task VerifyVp9CodecAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            _vp9Tool.State = ToolState.NotApplicable;
            _vp9Tool.Detail = Localizer.Get("ToolNotApplicable");
            return;
        }

        if (!await Task.Run(() => GpuCheck.HasAmdGpu))
        {
            _vp9Tool.State = ToolState.Ok;
            _vp9Tool.Detail = string.Empty;
            return;
        }

        _vp9Tool.State = ToolState.Warning;
        _vp9Tool.Detail = Localizer.Get(ConfigManager.Instance.Config.AllowVP9 ? "Vp9AllowedAmd" : "Vp9AutoBlockedAmd");
    }

    [RelayCommand]
    private void ToggleHost()
    {
        ElevatorManager.Instance.ToggleHostLine();
        Dispatcher.UIThread.Post(() => { HostState = ElevatorManager.Instance.HasHostsLine; });
    }

    private void RefreshCacheStats()
    {
        TotalCacheSize = CacheManager.Instance.GetTotalCacheSize();
        // Subtract 1 for index.html if it exists in the cache
        var count = CacheManager.Instance.GetCachedVideoCount();
        var assets = CacheManager.Instance.GetCachedAssets();
        if (assets.ContainsKey("index.html"))
            count--;
        CachedVideoCount = count;
    }

    [RelayCommand]
    private static void OpenCacheFolder()
    {
        var cachePath = CacheManager.Instance.CachePath;
        if (OperatingSystem.IsWindows())
            Process.Start("explorer.exe", cachePath);
        else if (OperatingSystem.IsLinux())
            Process.Start("xdg-open", cachePath);
    }

    private async Task ValidateCookiesAsync()
    {
        CookiesFileExists = Program.DoesCookieFileExist();

        if (!Program.IsCookiesEnabledAndValid())
        {
            Dispatcher.UIThread.Post(() => CookieStatus = Localizer.Get("NotSet"));
            return;
        }

        Dispatcher.UIThread.Post(() => CookieStatus = Localizer.Get("Checking"));

        var result = await Program.ValidateCookiesAsync();
        Dispatcher.UIThread.Post(() =>
        {
            CookieStatus = result switch
            {
                true => Localizer.Get("Valid"),
                false => Localizer.Get("Expired"),
                null => Localizer.Get("Unknown")
            };
        });
    }

    [RelayCommand]
    private async Task SetupCookieExtension()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new CookieSetupViewModel();
            var window = new CookieSetupWindow
            {
                DataContext = viewModel
            };

            viewModel.RequestClose += window.Close;

            await window.ShowDialog(desktop.MainWindow!);

            // Refresh cookies status after dialog closes
            _ = ValidateCookiesAsync();
        }
    }

    [RelayCommand]
    private async Task ClearCookies()
    {
        if (Application.Current?.ApplicationLifetime is not
            IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var confirmed = await ConfirmWindow.ShowAsync(
            desktop.MainWindow!,
            Localizer.Get("ClearCookies"),
            Localizer.Get("ClearCookiesConfirm"));
        if (!confirmed)
            return;

        await Program.DeleteCookieFileAsync();
        await ValidateCookiesAsync();
    }
}