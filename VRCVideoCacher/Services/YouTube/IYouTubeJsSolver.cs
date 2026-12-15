namespace VRCVideoCacher.Services.YouTube;

public sealed record YouTubeJsRequest(string Type, IReadOnlyList<string> Challenges);

public sealed record YouTubeJsResponse(bool Success, IReadOnlyDictionary<string, string>? Data, string? Error);

public sealed record YouTubeJsBatchResult(bool Success, IReadOnlyList<YouTubeJsResponse> Responses, string? Error);

public interface IYouTubeJsSolver
{
    Task<YouTubeJsBatchResult> SolveAsync(string playerJs, IReadOnlyList<YouTubeJsRequest> requests,
        CancellationToken ct = default);
}
