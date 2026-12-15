using Avalonia.Media;

// ReSharper disable ReplaceWithFieldKeyword

namespace VRCVideoCacher.Models;

public class LogEntry
{
    public DateTime Timestamp { get; init; }
    public string Level { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;

    private static readonly Color ErrorColor = Color.Parse("#CF6679");
    private static readonly Color WarnColor = Color.Parse("#FFB74D");
    private static readonly Color InfoColor = Color.Parse("#81C784");
    private static readonly Color DebugColor = Color.Parse("#64B5F6");
    private static readonly Color StdColor = Color.Parse("#FFFFFF");

    public Color LevelColor => Level switch
    {
        "ERR" or "FTL" => ErrorColor,
        "WRN" => WarnColor,
        "INF" => InfoColor,
        "DBG" => DebugColor,
        _ => StdColor
    };
}