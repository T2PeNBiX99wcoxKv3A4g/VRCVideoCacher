using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Jeek.Avalonia.Localization;
using JetBrains.Annotations;
using Newtonsoft.Json;
using SharpCompress.Readers;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Models;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL;

[Singleton]
public partial class ToolManager
{
    [PublicAPI] public readonly string DenoPath =
        Path.Join(Program.UtilsPath, OperatingSystem.IsWindows() ? "deno.exe" : "deno");

    [PublicAPI] public readonly string NodePath =
        Path.Join(Program.UtilsPath, OperatingSystem.IsWindows() ? "node.exe" : "node");

    [PublicAPI] public readonly string BunPath =
        Path.Join(Program.UtilsPath, OperatingSystem.IsWindows() ? "bun.exe" : "bun");

    [PublicAPI] public readonly string FfmpegPath =
        Path.Join(Program.UtilsPath, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

    private const string FfmpegNightlyApiUrl = "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest";
    private const string FfmpegApiUrl = "https://api.github.com/repos/GyanD/codexffmpeg/releases/latest";
    private const string DenoApiUrl = "https://api.github.com/repos/denoland/deno/releases/latest";
    private const string DenoFallBackVersionURL = "https://dl.deno.land/release-latest.txt";
    private const string DenoFallBackDownloadURL = "https://dl.deno.land/release/";

    // Large tool downloads: retry the whole attempt a few times with a short backoff, and abort a single
    // attempt if the connection goes silent. ResponseHeadersRead means HttpClient.Timeout no longer bounds
    // the body, so the stall timeout is what stops a dead socket from hanging the download forever.
    private const int DownloadRetries = 3;
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(60);
    private bool _isExit;

    /// <summary>
    /// Runs a download attempt up to <see cref="DownloadRetries"/> times with a short linear backoff,
    /// rethrowing the last failure so the caller can fall back to another source (or log and move on). A
    /// download is safe to retry — each attempt writes to a fresh file.
    /// </summary>
    private async Task RetryAsync(Func<Task> attempt, string what)
    {
        for (var i = 1;; i++)
            try
            {
                await attempt();
                return;
            }
            catch (Exception ex) when (i < DownloadRetries)
            {
                var delay = TimeSpan.FromSeconds(2 * i);
                Log.Warning(ex, "{What} failed (attempt {Attempt}/{Attempts}); retrying in {Delay:0}s",
                    what, i, DownloadRetries, delay.TotalSeconds);
                await Task.Delay(delay);
            }
    }

    private ToolManager()
    {
        // --global-path prefers PATH installations and never downloads managed copies. Node/Bun are
        // optional, so fall back to the managed path when no global installation exists.
        if (LaunchArgs.UseGlobalPath)
        {
            DenoPath = FileTools.Instance.LocateFile(DenoExeName) ??
                       throw new FileNotFoundException("Unable to find Deno runtime");
            FfmpegPath = FileTools.Instance.LocateFile(FfmpegExeName) ?? string.Empty;
            NodePath = FileTools.Instance.LocateFile(NodeExeName) ?? NodePath;
            BunPath = FileTools.Instance.LocateFile(BunExeName) ?? BunPath;
        }

        Log.Debug("Using Deno path: {DenoPath}, Node path: {NodePath}, Bun path: {BunPath}, FFmpeg path: {FfmpegPath}",
            DenoPath, NodePath, BunPath, FfmpegPath);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => OnExit();
    }

    /// <summary>Deletes the old app-managed yt-dlp binary under the utils folder, if it was left behind.</summary>
    [PublicAPI]
    public void RemoveManagedYtdlp()
    {
        var path = Path.Join(Program.UtilsPath, OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
        Try.Run(() =>
        {
            if (!File.Exists(path))
                return;
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
            Log.Information("Removed legacy managed yt-dlp at {Path}", path);
        }).OnFailure(ex => Log.Warning(ex, "Could not remove legacy managed yt-dlp at {Path}", path));
    }

    [PublicAPI]
    public void StartToolUpdaterThread()
    {
        Task.Run(ToolUpdaterTask);
    }

    private async Task ToolUpdaterTask()
    {
        const int interval = 60 * 60 * 1000; // 1 hour
        while (!Volatile.Read(ref _isExit))
        {
            await Task.Delay(interval);
            if (Volatile.Read(ref _isExit)) break;
            await VvcConfigService.Instance.GetConfig();
            var config = ConfigManager.Instance.Config;
            var selectedRuntime = JsRuntimeLocator.ConfiguredKind(config.JsRuntime);
            if (config.SabrRestreamEnabled && selectedRuntime != JsRuntimeKind.Deno)
                await Try.Run(TryDownloadDeno).OnFailure(ex =>
                {
                    Log.Warning(ex, "Deno update check failed");
                    return Unit.TaskValue;
                });
            await Try.Run(TryDownloadSelectedJsRuntime).OnFailure(ex =>
            {
                Log.Warning(ex, "JavaScript runtime update check failed");
                return Unit.TaskValue;
            });
            await Try.Run(TryDownloadFfmpeg).OnFailure(ex =>
            {
                Log.Warning(ex, "FFmpeg update check failed");
                return Unit.TaskValue;
            });
        }
    }

    private static async Task<HttpResponseMessage> SendGitHubApiRequestAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var token = ConfigManager.Instance.Config.GitHubToken;
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new("Bearer", token.Trim());
        return await HttpUtil.HttpClient.SendAsync(request);
    }

    /// <summary>
    /// True when the recorded version matches a known latest release, so the installed binary must be
    /// started to catch a missing/broken install. When the versions differ (or no latest is known) a
    /// download decision is already made and spawning the binary would be wasted work.
    /// </summary>
    internal static bool ShouldVerifyInstalledBinary(string? recordedVersion, string? latestVersion) =>
        !string.IsNullOrEmpty(latestVersion) && recordedVersion == latestVersion;

    [PublicAPI]
    public async Task TryDownloadDeno()
    {
        if (!Directory.Exists(Program.UtilsPath))
            throw new("Failed to get Utils path");

        using var apiResponse = await SendGitHubApiRequestAsync(DenoApiUrl);
        if (!apiResponse.IsSuccessStatusCode)
        {
            Log.Warning("Failed to get latest deno release: {ResponseStatusCode}", apiResponse.StatusCode);
            return;
        }

        var data = await apiResponse.Content.ReadAsStringAsync();
        var json = JsonConvert.DeserializeObject<GitHubRelease>(data);
        if (json == null)
        {
            Log.Error("Failed to parse deno release response.");
            return;
        }

        var latestVersion = json.tag_name;
        var currentDenoVersion = Versions.Instance.CurrentVersion.Deno;
        if (!File.Exists(DenoPath))
            currentDenoVersion = "Not Installed";
        else if (ShouldVerifyInstalledBinary(currentDenoVersion, latestVersion) &&
                 !await CheckIfProcessStarts(DenoPath))
            currentDenoVersion = "Not Working";

        Log.Information("Deno Current: {Installed} Latest: {Latest}", currentDenoVersion, latestVersion);
        if (string.IsNullOrEmpty(latestVersion))
        {
            Log.Warning("Failed to check for Deno updates.");
            return;
        }

        if (currentDenoVersion == latestVersion)
        {
            Log.Information("Deno is up to date.");
            return;
        }

        Log.Information("Deno is outdated. Updating...");

        string assetName;
        if (OperatingSystem.IsWindows())
            assetName = "deno-x86_64-pc-windows-msvc.zip";
        else if (OperatingSystem.IsLinux())
            switch (RuntimeInformation.OSArchitecture)
            {
                case Architecture.X64:
                    assetName = "deno-x86_64-unknown-linux-gnu.zip";
                    break;
                case Architecture.Arm64:
                    assetName = "deno-aarch64-unknown-linux-gnu.zip";
                    break;
                default:
                    Log.Error("Unsupported architecture {OSArchitecture}", RuntimeInformation.OSArchitecture);
                    return;
            }
        else
        {
            Log.Error("Unsupported operating system {OperatingSystem}", Environment.OSVersion);
            return;
        }

        // deno-x86_64-pc-windows-msvc.zip -> deno-x86_64-pc-windows-msvc
        var asset = json.assets.FirstOrDefault(asset => asset.name == assetName);
        if (asset is null)
        {
            Log.Error("Unable to find Deno asset {AssetName} for this platform.", assetName);
            return;
        }

        Log.Information("Downloading Deno...");
        var url = asset.browser_download_url;

        using var activity = StatusService.Begin(StatusCategory.Provisioning,
            string.Format(Localizer.Get("StatusDownloading"), "Deno"), key: ToolVerifier.DenoKey);

        var report = activity.Report;

        async Task DownloadFromGithubAsync()
        {
            using var response =
                await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var responseStream = new ProgressStream(
                await response.Content.ReadAsStreamAsync(), response.Content.Headers.ContentLength,
                report, DownloadStallTimeout);
            var extracted = await ExtractArchiveAsync(responseStream,
                key => Path.Join(Program.UtilsPath, key),
                FileTools.Instance.MarkFileExecutable);
            if (extracted == 0)
                throw new("Deno archive contained no files.");

            Versions.Instance.CurrentVersion.Deno = json.tag_name;
            Versions.Instance.Save();
            Log.Information("Deno downloaded and extracted.");
        }

        try
        {
            await RetryAsync(DownloadFromGithubAsync, "Deno download");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Deno download from GitHub failed after retries; trying the fallback source.");
            await TryDownloadDenoFallback(assetName, activity);
        }
    }

    private async Task TryDownloadDenoFallback(string assetName, StatusActivity activity)
    {
        Log.Warning("Falling back to Deno version check via text file.");
        using var response = await HttpUtil.DownloadClient.GetAsync(DenoFallBackVersionURL);
        if (!response.IsSuccessStatusCode)
        {
            Log.Warning("Failed to get latest Deno version: {ResponseStatusCode}", response.StatusCode);
            return;
        }

        var latestVersion = (await response.Content.ReadAsStringAsync()).Trim();
        var url = $"{DenoFallBackDownloadURL}{latestVersion}/{assetName}";

        async Task DownloadAsync()
        {
            using var downloadResponse =
                await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            downloadResponse.EnsureSuccessStatusCode();
            await using var responseStream = new ProgressStream(
                await downloadResponse.Content.ReadAsStreamAsync(), downloadResponse.Content.Headers.ContentLength,
                activity.Report, DownloadStallTimeout);
            var extracted = await ExtractArchiveAsync(responseStream,
                key => Path.Join(Program.UtilsPath, key),
                FileTools.Instance.MarkFileExecutable);
            if (extracted == 0)
                throw new("Deno fallback archive contained no files.");

            Versions.Instance.CurrentVersion.Deno = latestVersion;
            Versions.Instance.Save();
            Log.Information("Deno downloaded and extracted.");
        }

        try
        {
            await RetryAsync(DownloadAsync, "Deno fallback download");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to download Deno from the fallback source after retries.");
        }
    }

    /// <summary>Downloads the runtime selected in config (Node.js, Bun or Deno). Embedded needs nothing.</summary>
    [PublicAPI]
    public async Task TryDownloadSelectedJsRuntime()
    {
        await Try.Run(async () =>
        {
            if (LaunchArgs.UseGlobalPath)
            {
                Log.Debug("Skipping JavaScript runtime download because --global-path is set");
                return;
            }

            switch (JsRuntimeLocator.ConfiguredKind(ConfigManager.Instance.Config.JsRuntime))
            {
                case JsRuntimeKind.Node:
                    await TryDownloadNode();
                    break;
                case JsRuntimeKind.Bun:
                    await TryDownloadBun();
                    break;
                case JsRuntimeKind.Deno:
                    await TryDownloadDeno();
                    break;
                default:
                    Log.Debug("JavaScript runtime is embedded; no download needed");
                    break;
            }
        }).OnFailure(ex =>
        {
            Log.Warning(ex, "JavaScript runtime update check failed");
            return Unit.TaskValue;
        });
    }

    /// <summary>
    /// Downloads Node.js into <see cref="NodePath"/>. Picks the newest LTS release from
    /// nodejs.org/dist/index.json (falling back to the newest release) and skips downloading when an
    /// external Node.js is on PATH or the managed binary already matches that version.
    /// </summary>
    [PublicAPI]
    public async Task TryDownloadNode()
    {
        await Try.Run(async () =>
        {
            if (LaunchArgs.UseGlobalPath || HasExternalOnPath(NodeExeName, NodePath))
            {
                Log.Information("Skipping Node.js download; using the existing installation");
                return;
            }

            if (!Directory.Exists(Program.UtilsPath))
            {
                Log.Error("Failed to get Utils path for Node.js");
                return;
            }

            using var response = await HttpUtil.HttpClient.GetAsync(JsRuntimeAssets.NodeIndexUrl);
            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("Failed to get Node.js release index: {ResponseStatusCode}", response.StatusCode);
                return;
            }

            var latestVersion = JsRuntimeAssets.SelectLatestNodeVersion(await response.Content.ReadAsStringAsync());
            if (string.IsNullOrEmpty(latestVersion))
            {
                Log.Warning("Failed to parse Node.js release index.");
                return;
            }

            var currentVersion = Versions.Instance.CurrentVersion.Node;
            if (!File.Exists(NodePath))
                currentVersion = "Not Installed";
            else if (ShouldVerifyInstalledBinary(currentVersion, latestVersion) &&
                     !await CheckIfProcessStarts(NodePath))
                currentVersion = "Not Working";

            Log.Information("Node.js Current: {Installed} Latest: {Latest}", currentVersion, latestVersion);
            if (currentVersion == latestVersion)
            {
                Log.Information("Node.js is up to date.");
                return;
            }

            var assetName = JsRuntimeAssets.NodeAssetNameForCurrentPlatform(latestVersion);
            if (assetName is null)
            {
                Log.Error("Unsupported platform for Node.js download: {OSArchitecture}", RuntimeInformation.OSArchitecture);
                return;
            }

            var url = JsRuntimeAssets.NodeDownloadUrl(latestVersion, assetName);
            Log.Information("Downloading Node.js {Version}...", latestVersion);
            using var activity = StatusService.Begin(StatusCategory.Provisioning,
                string.Format(Localizer.Get("StatusDownloading"), "Node.js"), key: ToolVerifier.JsRuntimeKey);
            var report = activity.Report;

            async Task DownloadAsync()
            {
                using var downloadResponse =
                    await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                downloadResponse.EnsureSuccessStatusCode();
                await using var responseStream = new ProgressStream(
                    await downloadResponse.Content.ReadAsStreamAsync(), downloadResponse.Content.Headers.ContentLength,
                    report, DownloadStallTimeout);
                var extracted = await ExtractArchiveAsync(responseStream,
                    key => string.Equals(Path.GetFileName(key), NodeExeName, StringComparison.OrdinalIgnoreCase)
                        ? NodePath
                        : null,
                    FileTools.Instance.MarkFileExecutable);
                if (extracted == 0)
                    throw new("Node.js archive did not contain the node runtime.");

                Versions.Instance.CurrentVersion.Node = latestVersion;
                Versions.Instance.Save();
                Log.Information("Node.js downloaded and extracted.");
            }

            try
            {
                await RetryAsync(DownloadAsync, "Node.js download");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Node.js download failed after retries.");
            }
        }).OnFailure(ex =>
        {
            Log.Warning(ex, "Node.js update check failed");
            return Unit.TaskValue;
        });
    }

    /// <summary>
    /// Downloads the latest Bun release into <see cref="BunPath"/>. Skips when an external Bun is on PATH
    /// or the managed binary already starts; the version is recorded after extraction.
    /// </summary>
    [PublicAPI]
    public async Task TryDownloadBun()
    {
        await Try.Run(async () =>
        {
            if (LaunchArgs.UseGlobalPath || HasExternalOnPath(BunExeName, BunPath))
            {
                Log.Information("Skipping Bun download; using the existing installation");
                return;
            }

            if (!Directory.Exists(Program.UtilsPath))
            {
                Log.Error("Failed to get Utils path for Bun");
                return;
            }

            if (File.Exists(BunPath))
            {
                if (await CheckIfProcessStarts(BunPath, "--version"))
                {
                    Log.Information("Bun is installed and working; skipping download.");
                    return;
                }
                Log.Warning("Managed Bun binary is not working; downloading a replacement.");
            }

            var assetName = JsRuntimeAssets.BunAssetNameForCurrentPlatform();
            if (assetName is null)
            {
                Log.Error("Unsupported platform for Bun download: {OSArchitecture}", RuntimeInformation.OSArchitecture);
                return;
            }

            var url = JsRuntimeAssets.BunDownloadUrl(assetName);
            Log.Information("Downloading Bun...");
            using var activity = StatusService.Begin(StatusCategory.Provisioning,
                string.Format(Localizer.Get("StatusDownloading"), "Bun"), key: ToolVerifier.JsRuntimeKey);
            var report = activity.Report;

            async Task DownloadAsync()
            {
                using var downloadResponse =
                    await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                downloadResponse.EnsureSuccessStatusCode();
                await using var responseStream = new ProgressStream(
                    await downloadResponse.Content.ReadAsStreamAsync(), downloadResponse.Content.Headers.ContentLength,
                    report, DownloadStallTimeout);
                var extracted = await ExtractArchiveAsync(responseStream,
                    key => string.Equals(Path.GetFileName(key), BunExeName, StringComparison.OrdinalIgnoreCase)
                        ? BunPath
                        : null,
                    FileTools.Instance.MarkFileExecutable);
                if (extracted == 0)
                    throw new("Bun archive did not contain the bun runtime.");

                Versions.Instance.CurrentVersion.Bun = await GetProcessVersionAsync(BunPath) ?? string.Empty;
                Versions.Instance.Save();
                Log.Information("Bun downloaded and extracted.");
            }

            try
            {
                await RetryAsync(DownloadAsync, "Bun download");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Bun download failed after retries.");
            }
        }).OnFailure(ex =>
        {
            Log.Warning(ex, "Bun update check failed");
            return Unit.TaskValue;
        });
    }

    private static string NodeExeName => OperatingSystem.IsWindows() ? "node.exe" : "node";
    private static string BunExeName => OperatingSystem.IsWindows() ? "bun.exe" : "bun";
    private static string DenoExeName => OperatingSystem.IsWindows() ? "deno.exe" : "deno";
    private static string FfmpegExeName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    private static bool HasExternalOnPath(string exeName, string managedPath)
    {
        var found = FileTools.Instance.LocateFile(exeName);
        return !string.IsNullOrEmpty(found) &&
               !string.Equals(Path.GetFullPath(found), Path.GetFullPath(managedPath), StringComparison.OrdinalIgnoreCase);
    }

    [PublicAPI]
    public async Task TryDownloadFfmpeg()
    {
        if (!Directory.Exists(Program.UtilsPath))
            throw new("Failed to get Utils path");

        using var apiResponse =
            await SendGitHubApiRequestAsync(OperatingSystem.IsWindows() ? FfmpegApiUrl : FfmpegNightlyApiUrl);
        if (!apiResponse.IsSuccessStatusCode)
        {
            Log.Warning("Failed to get latest ffmpeg release: {ResponseStatusCode}", apiResponse.StatusCode);
            return;
        }

        var data = await apiResponse.Content.ReadAsStringAsync();
        var json = JsonConvert.DeserializeObject<GitHubRelease>(data);
        if (json == null)
        {
            Log.Error("Failed to parse ffmpeg release response.");
            return;
        }

        var latestVersion = OperatingSystem.IsWindows() ? json.tag_name : json.name;
        var currentffmpegVersion = Versions.Instance.CurrentVersion.Ffmpeg;
        if (!File.Exists(FfmpegPath))
            currentffmpegVersion = "Not Installed";
        else if (ShouldVerifyInstalledBinary(currentffmpegVersion, latestVersion) &&
                 !await CheckIfProcessStarts(FfmpegPath, "-version"))
            currentffmpegVersion = "Not Working";

        Log.Information("FFmpeg Current: {Installed} Latest: {Latest}", currentffmpegVersion, latestVersion);
        if (string.IsNullOrEmpty(latestVersion))
        {
            Log.Warning("Failed to check for FFmpeg updates.");
            return;
        }

        if (currentffmpegVersion == latestVersion)
        {
            Log.Information("FFmpeg is up to date.");
            return;
        }

        Log.Information("FFmpeg is outdated. Updating...");

        string assetSuffix;
        if (OperatingSystem.IsWindows())
            assetSuffix = "full_build-shared.zip";
        else if (OperatingSystem.IsLinux())
            switch (RuntimeInformation.OSArchitecture)
            {
                case Architecture.X64:
                    assetSuffix = "master-latest-linux64-gpl.tar.xz";
                    break;
                case Architecture.Arm64:
                    assetSuffix = "master-latest-linuxarm64-gpl.tar.xz";
                    break;
                default:
                    Log.Error("Unsupported architecture {OSArchitecture}", RuntimeInformation.OSArchitecture);
                    return;
            }
        else
        {
            Log.Error("Unsupported operating system {OperatingSystem}", Environment.OSVersion);
            return;
        }

        var url = json.assets
            .FirstOrDefault(assetVersion => assetVersion.name.EndsWith(assetSuffix, StringComparison.OrdinalIgnoreCase))
            ?.browser_download_url ?? string.Empty;
        if (string.IsNullOrEmpty(url))
        {
            Log.Error("Unable to find ffmpeg asset for this platform.");
            return;
        }

        Log.Information("Downloading FFmpeg...");

        using var activity = StatusService.Begin(StatusCategory.Provisioning,
            string.Format(Localizer.Get("StatusDownloading"), "FFmpeg"), key: ToolVerifier.FfmpegKey);

        var report = activity.Report;

        async Task DownloadAsync()
        {
            using var response =
                await HttpUtil.DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var responseStream = new ProgressStream(
                await response.Content.ReadAsStreamAsync(), response.Content.Headers.ContentLength,
                report, DownloadStallTimeout);
            var success = await ExtractArchiveAsync(responseStream,
                key => key.Contains("/bin/") ? Path.Join(Program.UtilsPath, Path.GetFileName(key)) : null,
                FileTools.Instance.MarkFileExecutable);

            if (success == 0)
                throw new("Failed to extract ffmpeg files.");
        }

        try
        {
            await RetryAsync(DownloadAsync, "FFmpeg download");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "FFmpeg download failed after retries.");
            return;
        }

        Versions.Instance.CurrentVersion.Ffmpeg = latestVersion;
        Versions.Instance.Save();
        Log.Information("FFmpeg downloaded and extracted.");
    }

    /// <summary>Extracts archive entries into the utils folder, skipping anything the selector rejects.</summary>
    private async Task<int> ExtractArchiveAsync(Stream stream, Func<string, string?> targetPath,
        Action<string>? onExtracted = null)
    {
        var reader = await ReaderFactory.OpenAsyncReader(stream);
        try
        {
            var count = 0;
            while (await reader.MoveToNextEntryAsync())
            {
                if (reader.Entry.Key == null || reader.Entry.IsDirectory)
                    continue;

                var path = targetPath(reader.Entry.Key);
                if (path == null)
                    continue;

                // SECURITY: never trust an archive entry name. A rooted name, a ".." segment or a drive
                // prefix would otherwise be written outside the utils folder — and an entry named like one
                // of our tools would replace the binary we execute next.
                if (!IsInsideUtilsPath(path))
                {
                    Log.Warning("Skipping archive entry that resolves outside the utils folder: {Name}",
                        reader.Entry.Key);
                    continue;
                }

                Log.Debug("Extracting file {Name} ({Size} bytes)", reader.Entry.Key, reader.Entry.Size);
                await using var outputStream =
                    new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                await using var entryStream = await reader.OpenEntryStreamAsync();
                await entryStream.CopyToAsync(outputStream);
                onExtracted?.Invoke(path);
                count++;
            }

            return count;
        }
        finally
        {
            await reader.TryDisposeAsync();
        }
    }

    /// <summary>True when <paramref name="path"/> stays inside the utils folder after normalisation.</summary>
    private static bool IsInsideUtilsPath(string path)
    {
        var root = Path.GetFullPath(Program.UtilsPath);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathRooted(relative)
               && relative != ".."
               && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private async Task<bool> CheckIfProcessStarts(string path, string arg = "--version") =>
        await GetProcessVersionAsync(path, arg) != null;

    /// <summary>Runs the binary with <paramref name="arg"/> (default <c>--version</c>) and returns its
    /// first output line when it exits cleanly; null on failure. Bounded by a 10-second timeout.</summary>
    private async Task<string?> GetProcessVersionAsync(string path, string arg = "--version")
    {
        var processName = Path.GetFileNameWithoutExtension(path);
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
            if (processTracker.TrackResult == ChildProcessTracker.TrackResult.Terminating) return null;
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            var output = await stdout;
            var error = await stderr;
            if (process.ExitCode == 0)
            {
                var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                if (string.IsNullOrEmpty(line))
                    line = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                return string.IsNullOrEmpty(line) ? "installed" : line;
            }
            Log.Error("Error starting {ProcessName}: {Output} {Error}", processName, output, error);
            return null;
        }).GetOrElse(ex =>
        {
            Log.Error(ex, "Exception while starting {ProcessName}: {Message}", processName, ex.Message);
            return Task.FromResult<string?>(null);
        });
    }

    private void OnExit()
    {
        Interlocked.Exchange(ref _isExit, true);
    }
}
