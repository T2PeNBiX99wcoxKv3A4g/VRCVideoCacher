using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services.JsRuntime;

public sealed record JsRuntimeSearchOptions
{
    /// <summary>Explicit runtime binary path. Wins over automatic discovery when it exists.</summary>
    public string? ExplicitPath { get; init; }

    /// <summary>Kind for <see cref="ExplicitPath"/>; inferred from the file name when omitted.</summary>
    public JsRuntimeKind? ExplicitKind { get; init; }

    /// <summary>Bundled Deno path checked before looking at PATH.</summary>
    public string? BundledDenoPath { get; init; }

    /// <summary>PATH value to search for node/bun. Defaults to the process PATH.</summary>
    public string? PathEnvironment { get; init; }

    /// <summary>Explicit PATH directories; overrides <see cref="PathEnvironment"/>.</summary>
    public IReadOnlyList<string>? PathDirectories { get; init; }
}

public static class JsRuntimeLocator
{
    public static JsRuntimeSearchOptions CreateDefault() => new()
    {
        BundledDenoPath = YtdlManager.Instance.DenoPath
    };

    /// <summary>
    /// Selects the first available runtime: explicit override, bundled Deno, node, then bun.
    /// </summary>
    public static Task<JsRuntimeInfo?> FindAsync(JsRuntimeSearchOptions? options = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        options ??= CreateDefault();
        return Task.FromResult(Find(options));
    }

    public static async Task<JsRuntimeInfo> GetRequiredAsync(JsRuntimeSearchOptions? options = null,
        CancellationToken ct = default)
    {
        var runtime = await FindAsync(options, ct)
                      ?? throw new InvalidOperationException(
                          "No JavaScript runtime found (checked bundled Deno, node and bun on PATH)");
        return runtime;
    }

    private static JsRuntimeInfo? Find(JsRuntimeSearchOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ExplicitPath) && File.Exists(options.ExplicitPath))
        {
            var kind = options.ExplicitKind ?? InferKind(options.ExplicitPath);
            if (kind is { } explicitKind)
                return new(explicitKind, options.ExplicitPath);
        }

        if (!string.IsNullOrWhiteSpace(options.BundledDenoPath) && File.Exists(options.BundledDenoPath))
            return new(JsRuntimeKind.Deno, options.BundledDenoPath);

        var directories = options.PathDirectories
                          ?? (options.PathEnvironment ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                          .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var kind in new[] { JsRuntimeKind.Node, JsRuntimeKind.Bun })
            foreach (var directory in directories)
                foreach (var name in ExecutableNames(kind))
                {
                    var path = Path.Join(directory, name);
                    if (File.Exists(path))
                        return new(kind, path);
                }

        return null;
    }

    private static IEnumerable<string> ExecutableNames(JsRuntimeKind kind)
    {
        var baseName = kind.ToString().ToLowerInvariant();
        if (OperatingSystem.IsWindows())
        {
            yield return baseName + ".exe";
            yield return baseName + ".cmd";
        }
        else
        {
            yield return baseName;
        }
    }

    private static JsRuntimeKind? InferKind(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (name.Contains("deno")) return JsRuntimeKind.Deno;
        if (name.Contains("bun")) return JsRuntimeKind.Bun;
        if (name.Contains("node")) return JsRuntimeKind.Node;
        return null;
    }
}
