using System.Reflection;
using System.Text;

namespace VRCVideoCacher.Services.YouTube;

internal sealed class YouTubeSolverScripts
{
    public const string CorePlaceholder = "//__YT_SOLVER_CORE__";

    public required string Lib { get; init; }
    public required string Solver { get; init; }
    public required string Core { get; init; }
    public required string Meriyah { get; init; }
    public required string Astring { get; init; }
    public required string ComposedSolver { get; init; }
}

internal static class YouTubeSolverScriptResourceLoader
{
    private static readonly Lazy<Task<YouTubeSolverScripts>> Scripts = new(LoadCoreAsync);

    public static Task<YouTubeSolverScripts> LoadAsync() => Scripts.Value;

    private static async Task<YouTubeSolverScripts> LoadCoreAsync()
    {
        var assembly = typeof(YouTubeSolverScripts).Assembly;
        var solver = await ReadResourceAsync(assembly, ".scripts.solver.mjs");
        var core = await ReadResourceAsync(assembly, ".scripts.yt.solver.core.mjs");
        return new()
        {
            Lib = await ReadResourceAsync(assembly, ".scripts.lib.mjs"),
            Solver = solver,
            Core = core,
            Meriyah = await ReadResourceAsync(assembly, ".scripts.meriyah.mjs"),
            Astring = await ReadResourceAsync(assembly, ".scripts.astring.mjs"),
            ComposedSolver = solver.Replace(YouTubeSolverScripts.CorePlaceholder, core, StringComparison.Ordinal)
        };
    }

    private static async Task<string> ReadResourceAsync(Assembly assembly, string suffix)
    {
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(resource => resource.EndsWith(suffix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Embedded solver resource not found: *{suffix}");
        await using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded solver resource not readable: {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
