namespace VRCVideoCacher.Services.JsRuntime;

public enum JsRuntimeKind
{
    Deno,
    Node,
    Bun,

    /// <summary>In-process Jint interpreter; no external runtime executable.</summary>
    Embedded
}

public sealed record JsRuntimeInfo(JsRuntimeKind Kind, string Path);

public sealed record JsRunRequest
{
    public required string ScriptPath { get; init; }
    public string? Stdin { get; init; }

    /// <summary>Runtime-specific flags inserted before the script path (permissions, loaders, ...).</summary>
    public IReadOnlyList<string> RuntimeFlags { get; init; } = [];

    /// <summary>Arguments passed to the script itself.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    public string? WorkingDirectory { get; init; }
    public TimeSpan? Timeout { get; init; }
}

public sealed record JsRunResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Success => ExitCode == 0;
}
