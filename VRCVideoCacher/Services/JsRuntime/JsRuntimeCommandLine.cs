using System.Diagnostics;
using System.Text;

namespace VRCVideoCacher.Services.JsRuntime;

public static class JsRuntimeCommandLine
{
    public static ProcessStartInfo CreateStartInfo(JsRuntimeInfo runtime, JsRunRequest request)
    {
        var workingDirectory = request.WorkingDirectory
                               ?? Path.GetDirectoryName(Path.GetFullPath(request.ScriptPath))
                               ?? Environment.CurrentDirectory;
        var startInfo = new ProcessStartInfo
        {
            FileName = runtime.Path,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory
        };

        switch (runtime.Kind)
        {
            case JsRuntimeKind.Deno:
                // Scripts are local ES modules; no network access and no lockfile/config discovery.
                Add(startInfo, "run", "--no-config", "--no-lock", "--quiet", "--no-prompt", "--no-remote",
                    "--allow-read");
                break;
            case JsRuntimeKind.Node:
                Add(startInfo, "--no-warnings");
                break;
            case JsRuntimeKind.Bun:
                Add(startInfo, "run");
                break;
            case JsRuntimeKind.Embedded:
                throw new NotSupportedException("The embedded JavaScript runtime has no command line.");
        }

        Add(startInfo, request.RuntimeFlags);
        startInfo.ArgumentList.Add(request.ScriptPath);
        Add(startInfo, request.Arguments);
        return startInfo;
    }

    private static void Add(ProcessStartInfo startInfo, params string[] args)
    {
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
    }

    private static void Add(ProcessStartInfo startInfo, IEnumerable<string> args)
    {
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
    }
}
