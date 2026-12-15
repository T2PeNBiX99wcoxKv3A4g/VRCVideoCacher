using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog.Events;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.ViewModels;

public partial class LogViewerViewModel : ViewModelBase
{
    [ObservableProperty] public partial string FilterText { get; set; } = string.Empty;

    // Off by default: Debug/trace is not captured at all (keeping it out of the log file and buffer). Turning
    // it on lowers the live log level so debug output starts flowing — see OnShowDebugChanged.
#if DEBUG
    [ObservableProperty] public partial bool ShowDebug { get; set; } = true;
#else
    [ObservableProperty] public partial bool ShowDebug { get; set; } = false;
#endif

    [ObservableProperty] public partial bool ShowInfo { get; set; } = true;

    [ObservableProperty] public partial bool ShowWarning { get; set; } = true;

    [ObservableProperty] public partial bool ShowError { get; set; } = true;

    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;

    [ObservableProperty] public partial int MaxLogEntries { get; set; } = 1000;
    public ObservableCollection<LogEntry> LogEntries { get; } = [];
    public ObservableCollection<LogEntry> FilteredLogEntries { get; } = [];

    private readonly ConcurrentQueue<LogEntry> _pendingEntries = new();
    private int _flushScheduled;

    public LogViewerViewModel()
    {
        // Subscribe to new log entries
        LogService.OnLogEntry += OnLogEntry;
        ConfigManager.OnConfigChanged += LoadFromConfig;
        LoadFromConfig();
        Dispatcher.UIThread.Post(Refresh);
    }

    private void LoadFromConfig()
    {
        var config = ConfigManager.Instance.Config;
#if !DEBUG
        ShowDebug = config.ShowDebug;
#endif
        ShowInfo = config.ShowInfo;
        ShowWarning = config.ShowWarning;
        ShowError = config.ShowError;
        MaxLogEntries = config.MaxLogEntries;
        LoggerUtils.LevelSwitch.MinimumLevel = ShowDebug ? LogEventLevel.Debug : LogEventLevel.Information;
    }

    partial void OnMaxLogEntriesChanged(int value)
    {
        if (value <= 0)
            return;

        ConfigManager.Instance.Config.MaxLogEntries = value;
        ConfigManager.Instance.TrySaveConfigWithoutWait(false);
        Dispatcher.UIThread.Post(Refresh);
    }

    private void OnLogEntry(LogEntry entry)
    {
        _pendingEntries.Enqueue(entry);
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 0)
            Dispatcher.UIThread.Post(FlushPendingEntries);
    }

    private void FlushPendingEntries()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        var filter = FilterText;
        while (_pendingEntries.TryDequeue(out var entry))
        {
            LogEntries.Add(entry);
            if (ShouldShowEntry(entry, filter))
                FilteredLogEntries.Add(entry);
        }

        TrimToMax(LogEntries);
        TrimToMax(FilteredLogEntries);
    }

    private void TrimToMax(ObservableCollection<LogEntry> entries)
    {
        while (entries.Count > MaxLogEntries)
            entries.RemoveAt(0);
    }

    private bool ShouldShowEntry(LogEntry entry, string filterText)
    {
        // Filter by level
        var show = entry.Level switch
        {
            "DBG" => ShowDebug,
            "INF" => ShowInfo,
            "WRN" => ShowWarning,
            "ERR" or "FTL" => ShowError,
            _ => true
        };

        if (!show) return false;

        // Filter by text
        if (!string.IsNullOrWhiteSpace(filterText) &&
            !entry.Message.Contains(filterText, StringComparison.OrdinalIgnoreCase) &&
            !entry.Source.Contains(filterText, StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    partial void OnShowDebugChanged(bool value)
    {
#if !DEBUG
        var config = ConfigManager.Instance.Config;
        config.ShowDebug = value;
        ConfigManager.Instance.TrySaveConfigWithoutWait(false);
#endif
        // Capture Debug/trace only while the toggle is on, so it never spams the log file or buffer by
        // default. Information is the floor either way.
        LoggerUtils.LevelSwitch.MinimumLevel = value ? LogEventLevel.Debug : LogEventLevel.Information;
        ApplyFilter();
    }

    partial void OnShowInfoChanged(bool value)
    {
        var config = ConfigManager.Instance.Config;
        config.ShowInfo = value;
        ConfigManager.Instance.TrySaveConfigWithoutWait(false);
        ApplyFilter();
    }

    partial void OnShowWarningChanged(bool value)
    {
        var config = ConfigManager.Instance.Config;
        config.ShowWarning = value;
        ConfigManager.Instance.TrySaveConfigWithoutWait(false);
        ApplyFilter();
    }

    partial void OnShowErrorChanged(bool value)
    {
        var config = ConfigManager.Instance.Config;
        config.ShowError = value;
        ConfigManager.Instance.TrySaveConfigWithoutWait(false);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        FilteredLogEntries.Clear();
        var filter = FilterText;
        foreach (var entry in LogEntries)
            if (ShouldShowEntry(entry, filter))
                FilteredLogEntries.Add(entry);
    }

    [RelayCommand]
    private void Refresh()
    {
        var buffered = LogService.GetBufferedLogs();
        var existing = new HashSet<LogEntry>(LogEntries);
        foreach (var entry in buffered)
            if (existing.Add(entry))
                LogEntries.Add(entry);

        TrimToMax(LogEntries);
        ApplyFilter();
    }

    [RelayCommand]
    private void ClearLogs()
    {
        LogEntries.Clear();
        FilteredLogEntries.Clear();
    }

    [RelayCommand]
    private async Task ExportLogs()
    {
        // Export logs to file
        var logPath = Path.Join(Program.DataPath, $"export_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        var lines = LogEntries.Select(e => $"[{e.Timestamp:HH:mm:ss} {e.Level} {e.Source}] {e.Message}");
        await File.WriteAllLinesAsync(logPath, lines);

        // Open file location
        if (OperatingSystem.IsWindows())
            Process.Start("explorer.exe", $"/select,\"{logPath}\"");
    }
}