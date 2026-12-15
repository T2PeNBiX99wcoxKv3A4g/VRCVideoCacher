using VRCVideoCacher.Models;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services.Native;

public sealed record ResolvedFormat(
    string FormatId,
    string Url,
    string Ext = "mp4",
    string Protocol = "https",
    string? VCodec = null,
    string? ACodec = null,
    int? Width = null,
    int? Height = null,
    double? Tbr = null,
    long? Filesize = null,
    string? FormatNote = null)
{
    public string? Resolution =>
        Width is { } width && Height is { } height ? $"{width}x{height}" : Height is { } onlyHeight ? $"{onlyHeight}p" : null;
}

public sealed class ResolvedMedia
{
    public required string Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Author { get; init; }
    public double? Duration { get; init; }
    public bool IsLive { get; init; }
    public required UrlType UrlType { get; init; }
    public IReadOnlyList<ResolvedFormat> Formats { get; init; } = [];
    public IReadOnlyList<MediaSource> Sources { get; init; } = [];
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public IReadOnlyDictionary<string, string>? Cookies { get; init; }
    public Func<CancellationToken, Task<string?>>? CookieProvider { get; init; }
    public string? DirectUrl => Formats.FirstOrDefault(f => !string.IsNullOrEmpty(f.Url))?.Url is { Length: > 0 } url
        ? url
        : Sources.FirstOrDefault()?.Url;
}
