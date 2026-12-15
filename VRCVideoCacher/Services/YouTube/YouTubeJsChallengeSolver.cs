using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Services.JsRuntime;

namespace VRCVideoCacher.Services.YouTube;

/// <summary>
/// Composes the EJS core solver with local meriyah/astring modules into a per-run directory
/// and runs it through the selected <see cref="IJsRuntime"/> (Deno, Node, Bun or embedded Jint).
/// The immutable script files are written once per process and linked into each run directory,
/// so every solve still gets (and cleans up) its own isolated working directory.
/// </summary>
public sealed class YouTubeJsChallengeSolver(IJsRuntime runtime) : IYouTubeJsSolver
{
    private const string MeriyahName = "meriyah.mjs";
    private const string AstringName = "astring.mjs";
    private const string LibName = "lib.mjs";
    private const string SolverName = "solver.mjs";
    private static readonly string[] ScriptNames = [MeriyahName, AstringName, LibName, SolverName];
    private static readonly Lazy<Task<string>> ScriptsCacheDir =
        new(CreateScriptsCacheDirAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly TimeSpan ExternalTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EmbeddedTimeout = TimeSpan.FromMinutes(2);

    public IJsRuntime Runtime { get; } = runtime;

    public async Task<YouTubeJsBatchResult> SolveAsync(string playerJs, IReadOnlyList<YouTubeJsRequest> requests,
        CancellationToken ct = default)
    {
        if (requests.Count == 0)
            return new(true, [], null);

        var workDir = Path.Join(Path.GetTempPath(), $"vvc-youtube-jsc-{Guid.NewGuid():N}");
        try
        {
            ct.ThrowIfCancellationRequested();
            var cacheDir = await ScriptsCacheDir.Value.WaitAsync(ct);
            Directory.CreateDirectory(workDir);
            foreach (var name in ScriptNames)
                await LinkOrCopyAsync(Path.Join(cacheDir, name), Path.Join(workDir, name), ct);

            var payload = new JObject
            {
                ["type"] = "player",
                ["player"] = playerJs,
                ["output_preprocessed"] = true,
                ["requests"] = new JArray(requests.Select(request => new JObject
                {
                    ["type"] = request.Type,
                    ["challenges"] = new JArray(request.Challenges)
                }))
            };

            var result = await Runtime.RunAsync(new JsRunRequest
            {
                ScriptPath = Path.Join(workDir, SolverName),
                Stdin = payload.ToString(Formatting.None),
                WorkingDirectory = workDir,
                Timeout = Runtime.Info.Kind == JsRuntimeKind.Embedded ? EmbeddedTimeout : ExternalTimeout
            }, ct);

            if (!result.Success)
                return new(false, [], $"JS runtime exited with {result.ExitCode}: {Truncate(result.StandardError)}");

            var json = ExtractResultJson(result.StandardOutput);
            return ParseOutput(json, requests);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, [], ex.Message);
        }
        finally
        {
            await TryDeleteAsync(workDir);
        }
    }

    private static async Task<string> CreateScriptsCacheDirAsync()
    {
        var dir = Path.Join(Path.GetTempPath(), $"vvc-youtube-jsc-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var scripts = await YouTubeSolverScriptResourceLoader.LoadAsync();
            await File.WriteAllTextAsync(Path.Join(dir, MeriyahName), scripts.Meriyah, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Join(dir, AstringName), scripts.Astring, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Join(dir, LibName), scripts.Lib, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Join(dir, SolverName), scripts.ComposedSolver, CancellationToken.None);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDelete(dir);
            return dir;
        }
        catch
        {
            TryDelete(dir);
            throw;
        }
    }

    private static async Task LinkOrCopyAsync(string source, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (TryCreateHardLink(source, destination))
            return;
        ct.ThrowIfCancellationRequested();
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous);
        await input.CopyToAsync(output, ct);
    }

    private static bool TryCreateHardLink(string source, string destination)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return CreateHardLinkW(destination, source, IntPtr.Zero);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                return LinkUnix(source, destination) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Fall back to copying the script below.
        }

        return false;
    }

    private static JObject ExtractResultJson(string output)
    {
        var text = output.TrimEnd();
        if (text.Length == 0)
            throw new InvalidOperationException("JS solver produced no output");
        var lineStart = text.LastIndexOf('\n') + 1;
        var line = text[lineStart..].Trim();
        if (line.Length == 0)
            throw new InvalidOperationException("JS solver produced no output");
        return JObject.Parse(line);
    }

    private static YouTubeJsBatchResult ParseOutput(JObject output, IReadOnlyList<YouTubeJsRequest> requests)
    {
        var type = output["type"]?.Value<string>();
        if (type == "error")
            return new(false, [], output["error"]?.Value<string>() ?? "Unknown solver error");
        if (type != "result" || output["responses"] is not JArray responses)
            return new(false, [], "Unexpected solver output");

        var parsed = new List<YouTubeJsResponse>();
        foreach (var responseToken in responses)
        {
            if (responseToken is not JObject response)
            {
                parsed.Add(new(false, null, "Invalid solver response"));
                continue;
            }

            if (response["type"]?.Value<string>() == "error")
            {
                parsed.Add(new(false, null, response["error"]?.Value<string>() ?? "Solver request failed"));
                continue;
            }

            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            if (response["data"] is JObject dataObject)
                foreach (var property in dataObject.Properties())
                {
                    if (property.Value.Type is JTokenType.Null or JTokenType.Undefined)
                        continue;
                    data[property.Name] = property.Value.Value<string>() ?? property.Value.ToString(Formatting.None);
                }

            parsed.Add(new(true, data, null));
        }

        var complete = parsed.Count == requests.Count;
        return new(complete, parsed, complete ? null : $"Expected {requests.Count} responses, got {parsed.Count}");
    }

    private static string Truncate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var trimmed = text.Trim();
        return trimmed[..Math.Min(500, trimmed.Length)];
    }

    private static async Task TryDeleteAsync(string directory)
    {
        await Task.Run(() =>
        {
            TryDelete(directory);
        }, CancellationToken.None);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temporary folder.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of a temporary folder.
        }
    }

#pragma warning disable SYSLIB1054 // DllImport keeps the helper callable without a source-generated marshaller.
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("libc", EntryPoint = "link", ExactSpelling = true, SetLastError = true)]
    private static extern int LinkUnix(string oldPath, string newPath);
#pragma warning restore SYSLIB1054
}
