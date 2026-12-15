using System.Diagnostics;
using System.Text;
using Jeek.Avalonia.Localization;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;

namespace VRCVideoCacher.Services;

/// <summary>Result of verifying a required tool. <see cref="Present"/> distinguishes "missing" from "ran but failed".</summary>
public readonly record struct ToolCheck(bool Ok, bool Present, string Detail);

public enum JsRuntimeCheckState
{
    Ok,
    Fallback,
    Embedded,
    Failed
}

/// <summary>Configured JavaScript runtime verification result for the dashboard.</summary>
public readonly record struct JsRuntimeCheck(JsRuntimeCheckState State, string Detail);

/// <summary>
/// Actively verifies that each required external tool is present AND functioning — it runs the binary
/// (<c>--version</c>) or pings the service, never just <c>File.Exists</c>. Used by the dashboard.
/// </summary>
public static class ToolVerifier
{
    // Stable keys shared with StatusService so the dashboard can tell which tool a download activity is for.
    public const string FfmpegKey = "ffmpeg";
    public const string JsRuntimeKey = "js-runtime";
    public const string DenoKey = "deno";
    public const string PotProviderKey = "pot-provider";

    public static Task<ToolCheck> VerifyDenoAsync() => RunVersionAsync(ToolManager.Instance.DenoPath, "--version");
    public static Task<ToolCheck> VerifyFfmpegAsync() => RunVersionAsync(ToolManager.Instance.FfmpegPath, "-version");

    /// <summary>
    /// Verifies the runtime selected in config. Reports healthy (name + version), fallback (configured
    /// runtime missing but the locator found another one), embedded (no external runtime needed), or failed.
    /// </summary>
    public static async Task<JsRuntimeCheck> VerifyJsRuntimeAsync()
    {
        var configured = JsRuntimeLocator.ConfiguredKind(ConfigManager.Instance.Config.JsRuntime);
        if (configured == JsRuntimeKind.Embedded)
            return new(JsRuntimeCheckState.Embedded, Localizer.Get("EmbeddedRuntime"));

        var options = JsRuntimeLocator.CreateDefault() with { Preferred = configured };
        var found = await JsRuntimeLocator.FindAsync(options);
        if (found is null)
            return new(JsRuntimeCheckState.Failed, string.Empty);

        if (found.Kind == configured)
        {
            var check = await RunVersionAsync(found.Path, "--version");
            return check.Ok
                ? new(JsRuntimeCheckState.Ok, FormatRuntime(configured, check.Detail))
                : new(JsRuntimeCheckState.Failed, string.Empty);
        }

        var fallback = found.Kind == JsRuntimeKind.Embedded
            ? Localizer.Get("EmbeddedRuntime")
            : await FormatRuntimeAsync(found);
        return new(JsRuntimeCheckState.Fallback,
            string.Format(Localizer.Get("JsRuntimeFallback"), DisplayName(configured), fallback));
    }

    public static string DisplayName(JsRuntimeKind kind) => kind switch
    {
        JsRuntimeKind.Node => "Node.js",
        JsRuntimeKind.Bun => "Bun",
        JsRuntimeKind.Deno => "Deno",
        _ => "Embedded"
    };

    private static async Task<string> FormatRuntimeAsync(JsRuntimeInfo runtime)
    {
        var check = await RunVersionAsync(runtime.Path, "--version");
        return FormatRuntime(runtime.Kind, check.Ok ? check.Detail : string.Empty);
    }

    private static string FormatRuntime(JsRuntimeKind kind, string version)
    {
        var name = DisplayName(kind);
        var trimmed = version.Trim();
        if (trimmed.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[name.Length..].Trim();
        return string.IsNullOrEmpty(trimmed) ? name : $"{name} {trimmed}";
    }

    public static async Task<ToolCheck> VerifyPotProviderAsync()
    {
        // The provider's Deno server needs a few seconds to bind and warm its BotGuard VM after launch, so a
        // single ping right after startup races it and reports a false "not working". When SABR is enabled we
        // own the server's lifecycle, so wait (bounded) for it to become ready — WaitReadyAsync returns the
        // instant it answers, and bails immediately if provisioning genuinely failed, so this only actually
        // waits while it's still coming up. With SABR off we don't start it, so a single ping is right (that
        // path only reports on an externally-managed provider).
        var ok = ConfigManager.Instance.Config.SabrRestreamEnabled
            ? await BgUtilPotProvider.WaitReadyAsync(TimeSpan.FromSeconds(20))
            : await BgUtilPotProvider.IsRespondingAsync();
        // A failed health check means "not working", not that the provider is missing.
        return new(ok, true, $"bgutil-ytdlp-pot-provider {Program.BgUtilsVersion} *:{BgUtilPotProvider.Port}");
    }

    private static async Task<ToolCheck> RunVersionAsync(string path, string arg)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return new(false, false, string.Empty);

        return await Try.Run(async () =>
        {
            using var process = new Process();
            process.StartInfo = new()
            {
                FileName = path,
                Arguments = arg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            process.Start();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var processTracker = ChildProcessTracker.Instance.Tracking(process);
            if (processTracker.TrackResult == ChildProcessTracker.TrackResult.Terminating)
                return new(false, true, string.Empty);
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);

            if (process.ExitCode != 0)
                return new ToolCheck(false, true, string.Empty);

            var raw = await stdout;
            if (string.IsNullOrWhiteSpace(raw))
                raw = await stderr;
            return new(true, true, ExtractVersion(raw));
        }).GetOrElse(_ => Task.FromResult(new ToolCheck(false, true, string.Empty)));
    }

    /// <summary>Best-effort version string from the first line of <c>--version</c> output.</summary>
    private static string ExtractVersion(string raw)
    {
        var line = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        // "ffmpeg version 7.1.1-full_build ..." -> "7.1.1-full_build"
        var idx = line.IndexOf("version ", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
            return line[(idx + "version ".Length)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? line;
        return line;
    }
}