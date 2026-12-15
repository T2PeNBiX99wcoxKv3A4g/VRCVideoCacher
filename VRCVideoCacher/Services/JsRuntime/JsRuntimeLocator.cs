using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services.JsRuntime;

public sealed record JsRuntimeSearchOptions
{
    /// <summary>Explicit runtime binary path. Wins over automatic discovery when it exists.</summary>
    public string? ExplicitPath { get; init; }

    /// <summary>Kind for <see cref="ExplicitPath"/>; inferred from the file name when omitted.</summary>
    public JsRuntimeKind? ExplicitKind { get; init; }

    /// <summary>Preferred runtime, checked before the fallback order.</summary>
    public JsRuntimeKind? Preferred { get; init; }

    /// <summary>Bundled Deno path checked before looking at PATH.</summary>
    public string? BundledDenoPath { get; init; }

    /// <summary>Managed Node.js path checked before looking at PATH.</summary>
    public string? ManagedNodePath { get; init; }

    /// <summary>Managed Bun path checked before looking at PATH.</summary>
    public string? ManagedBunPath { get; init; }

    /// <summary>PATH value to search for node/bun/deno. Defaults to the process PATH.</summary>
    public string? PathEnvironment { get; init; }

    /// <summary>Explicit PATH directories; overrides <see cref="PathEnvironment"/>.</summary>
    public IReadOnlyList<string>? PathDirectories { get; init; }
}

public static class JsRuntimeLocator
{
    public static JsRuntimeSearchOptions CreateDefault() => new()
    {
        Preferred = ParseKind(ConfigManager.Instance.Config.JsRuntime),
        BundledDenoPath = ToolManager.Instance.DenoPath,
        ManagedNodePath = ToolManager.Instance.NodePath,
        ManagedBunPath = ToolManager.Instance.BunPath
    };

    /// <summary>Maps the configured runtime name ("bun", "deno", "node") to a kind; unknown = null.</summary>
    public static JsRuntimeKind? ParseKind(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "bun" => JsRuntimeKind.Bun,
        "deno" => JsRuntimeKind.Deno,
        "node" => JsRuntimeKind.Node,
        "jint" or "embedded" => JsRuntimeKind.Embedded,
        _ => null
    };

    /// <summary>Configured runtime with the same default as the settings UI: unknown/missing = Node.js.</summary>
    public static JsRuntimeKind ConfiguredKind(string? value) => ParseKind(value) ?? JsRuntimeKind.Node;

    /// <summary>
    /// Selects the first available runtime: explicit override, preferred runtime, bundled Deno,
    /// then managed/PATH node and bun, finally embedded Jint.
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
                          "No JavaScript runtime found (install Bun, Deno or Node, or set the JavaScript runtime option)");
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

        var directories = options.PathDirectories
                          ?? (options.PathEnvironment ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                          .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (options.Preferred is { } preferred && FindKind(preferred, options, directories) is { } preferredInfo)
            return preferredInfo;

        foreach (var kind in new[] { JsRuntimeKind.Deno, JsRuntimeKind.Node, JsRuntimeKind.Bun, JsRuntimeKind.Embedded })
        {
            if (kind == options.Preferred)
                continue;
            if (FindKind(kind, options, directories) is { } fallback)
            {
                if (fallback.Kind == JsRuntimeKind.Embedded && options.Preferred != JsRuntimeKind.Embedded)
                {
                    if (options.Preferred is { } wanted)
                        Serilog.Log.Warning(
                            "Preferred JavaScript runtime {Preferred} was not found; falling back to embedded Jint (in-process, slower)",
                            wanted);
                    else
                        Serilog.Log.Warning(
                            "No external JavaScript runtime found; falling back to embedded Jint (in-process, slower)");
                }
                else if (options.Preferred is { } wanted)
                {
                    Serilog.Log.Warning(
                        "Preferred JavaScript runtime {Preferred} was not found; falling back to {Fallback}",
                        wanted, fallback.Kind);
                }
                return fallback;
            }
        }

        return null;
    }

    private static JsRuntimeInfo? FindKind(JsRuntimeKind kind, JsRuntimeSearchOptions options,
        IReadOnlyList<string> directories)
    {
        if (kind == JsRuntimeKind.Embedded)
            return new(JsRuntimeKind.Embedded, "embedded");

        var managedPath = kind switch
        {
            JsRuntimeKind.Deno => options.BundledDenoPath,
            JsRuntimeKind.Node => options.ManagedNodePath,
            JsRuntimeKind.Bun => options.ManagedBunPath,
            _ => null
        };
        if (!string.IsNullOrWhiteSpace(managedPath) && File.Exists(managedPath))
            return new(kind, managedPath);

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
