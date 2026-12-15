using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;

namespace VRCVideoCacher.ViewModels;

public enum ToolState
{
    Checking,
    Ok,
    Warning,
    Failed,
    NotApplicable
}

/// <summary>One row in the dashboard's Required Tools panel: a tool's name, verified state, and a detail
/// line (version when healthy, a short reason otherwise). Icon and colour follow the state.</summary>
public partial class ToolStatusItem : ObservableObject
{
    private static readonly IBrush OkBrush = new SolidColorBrush(Color.Parse("#81C784"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#FFB74D"));
    private static readonly IBrush FailedBrush = new SolidColorBrush(Color.Parse("#E57373"));
    private static readonly IBrush NeutralBrush = new SolidColorBrush(Color.Parse("#888888"));

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconKind))]
    [NotifyPropertyChangedFor(nameof(StatusBrush))]
    public partial ToolState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailTooltip))]
    public partial string Detail { get; set; } = string.Empty;

    public string? DetailTooltip => string.IsNullOrEmpty(Detail) ? null : Detail;

    // A longer explanation shown under the row, e.g. why Opus-in-MP4 is unavailable on this machine.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHint))]
    public partial string Hint { get; set; } = string.Empty;

    public bool HasHint => !string.IsNullOrEmpty(Hint);

    public ToolStatusItem(string name, ToolState state = ToolState.Checking)
    {
        Name = name;
        State = state;
    }

    public MaterialIconKind IconKind => State switch
    {
        ToolState.Ok => MaterialIconKind.CheckCircle,
        ToolState.Warning => MaterialIconKind.AlertCircle,
        ToolState.Failed => MaterialIconKind.CloseCircle,
        ToolState.NotApplicable => MaterialIconKind.MinusCircle,
        _ => MaterialIconKind.ProgressClock
    };

    public IBrush StatusBrush => State switch
    {
        ToolState.Ok => OkBrush,
        ToolState.Warning => WarningBrush,
        ToolState.Failed => FailedBrush,
        _ => NeutralBrush
    };
}