using System.Diagnostics;

namespace VRCVideoCacher.Services.JsRuntime;

/// <summary>
/// Executes a JavaScript module file with a discovered runtime. Kept small so an in-process
/// engine (e.g. Jint) or another CLI runtime can be swapped in without touching callers.
/// The same abstraction can launch a long-running server script (see <see cref="CreateStartInfo"/>)
/// such as the bundled bgutil PO-token server.
/// </summary>
public interface IJsRuntime
{
    JsRuntimeInfo Info { get; }

    ProcessStartInfo CreateStartInfo(JsRunRequest request);

    Task<JsRunResult> RunAsync(JsRunRequest request, CancellationToken ct = default);
}

public sealed class ProcessJsRuntime(JsRuntimeInfo info) : IJsRuntime
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public JsRuntimeInfo Info { get; } = info;

    public ProcessStartInfo CreateStartInfo(JsRunRequest request) =>
        JsRuntimeCommandLine.CreateStartInfo(Info, request);

    public async Task<JsRunResult> RunAsync(JsRunRequest request, CancellationToken ct = default)
    {
        using var process = new Process
        {
            StartInfo = CreateStartInfo(request)
        };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start JavaScript runtime '{Info.Path}'");

        var timeout = request.Timeout ?? DefaultTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero)
            cts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            if (request.Stdin is not null)
                await process.StandardInput.WriteAsync(request.Stdin.AsMemory(), cts.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(
                $"JavaScript runtime '{Info.Path}' timed out after {timeout.TotalSeconds:0.#}s");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        return new(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Process disappeared while being killed.
        }
    }
}
