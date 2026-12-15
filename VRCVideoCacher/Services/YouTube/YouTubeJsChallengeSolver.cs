using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Services.JsRuntime;

namespace VRCVideoCacher.Services.YouTube;

/// <summary>
/// Composes the EJS core solver with local meriyah/astring modules into a temporary
/// directory and runs it through the selected <see cref="IJsRuntime"/> (Deno, Node, Bun or embedded Jint).
/// </summary>
public sealed class YouTubeJsChallengeSolver(IJsRuntime runtime) : IYouTubeJsSolver
{
    private const string CorePlaceholder = "//__YT_SOLVER_CORE__";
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
            var scripts = await YouTubeSolverScriptResourceLoader.LoadAsync();
            Directory.CreateDirectory(workDir);

            var solverScript = scripts.Solver.Replace(CorePlaceholder, scripts.Core, StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Join(workDir, "meriyah.mjs"), scripts.Meriyah, ct);
            await File.WriteAllTextAsync(Path.Join(workDir, "astring.mjs"), scripts.Astring, ct);
            await File.WriteAllTextAsync(Path.Join(workDir, "lib.mjs"), scripts.Lib, ct);
            var solverPath = Path.Join(workDir, "solver.mjs");
            await File.WriteAllTextAsync(solverPath, solverScript, ct);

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
                ScriptPath = solverPath,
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

    private static JObject ExtractResultJson(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .LastOrDefault()
                   ?? throw new InvalidOperationException("JS solver produced no output");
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

    private static string Truncate(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim()[..Math.Min(500, text.Trim().Length)];

    private static async Task TryDeleteAsync(string directory)
    {
        await Task.Run(() =>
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
        }, CancellationToken.None);
    }
}
