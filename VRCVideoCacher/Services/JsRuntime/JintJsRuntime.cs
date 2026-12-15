using System.Diagnostics;
using System.Text;
using Jint;
using Jint.Runtime;

namespace VRCVideoCacher.Services.JsRuntime;

/// <summary>
/// In-process JavaScript runtime backed by Jint. It executes the same local ES modules as the
/// external runtimes, so the solver can run without Bun, Deno or Node being installed.
/// </summary>
public sealed class JintJsRuntime : IJsRuntime
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);
    private const long MemoryLimitBytes = 4096L * 1024 * 1024;
    private const int MaxStatements = 1_000_000_000;

    public JsRuntimeInfo Info { get; } = new(JsRuntimeKind.Embedded, "embedded");

    public ProcessStartInfo CreateStartInfo(JsRunRequest request) =>
        throw new NotSupportedException("The embedded JavaScript runtime has no command line.");

    public Task<JsRunResult> RunAsync(JsRunRequest request, CancellationToken ct = default) =>
        Task.Run(() => Run(request, ct), ct);

    private static JsRunResult Run(JsRunRequest request, CancellationToken ct)
    {
        var scriptPath = Path.GetFullPath(request.ScriptPath);
        var workDir = request.WorkingDirectory ?? Path.GetDirectoryName(scriptPath)
            ?? throw new InvalidOperationException("The embedded JavaScript runtime requires a script directory.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        try
        {
            var timeout = request.Timeout ?? DefaultTimeout;
            var engine = new Engine(options =>
            {
                options.TimeoutInterval(timeout);
                options.LimitMemory(MemoryLimitBytes);
                options.MaxStatements(MaxStatements);
                options.CancellationToken(ct);
                options.EnableModules(workDir);
            });
            engine.SetValue("__JSC_INPUT__", request.Stdin ?? string.Empty);
            engine.SetValue("__JSC_EMIT__", new Action<string>(line => stdout.AppendLine(line)));

            var specifier = "./" + Path.GetFileName(scriptPath);
            _ = engine.Modules.Import(specifier);
            return new(0, stdout.ToString().Trim(), stderr.ToString().Trim());
        }
        catch (ExecutionCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            stderr.AppendLine(ex.Message);
        }
        catch (MemoryLimitExceededException ex)
        {
            stderr.AppendLine(ex.Message);
        }
        catch (JavaScriptException ex)
        {
            stderr.AppendLine(ex.Message);
        }
        catch (Exception ex)
        {
            stderr.AppendLine(ex.Message);
        }

        return new(1, stdout.ToString().Trim(), stderr.ToString().Trim());
    }
}
