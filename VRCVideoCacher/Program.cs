using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using JetBrains.Annotations;
using Serilog;
using SharpCompress.Common;
using VRCVideoCacher.API;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Services;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Services.Sabr;
using VRCVideoCacher.Utils;
using VRCVideoCacher.YTDL;
#if STEAMRELEASE
using Steamworks;
#endif

namespace VRCVideoCacher;

internal sealed class Program
{
    public const string CreatorElly = "Elly";
    public const string CreatorNatsumi = "Natsumi";
    public const string CreatorHaxy = "Haxy";
    public const string CreatorHauskaz = "Hauskaz";
    public const string CreatorDubyaDude = "DubyaDude";
    public const string BgUtilsVersion = "2.0.2.1";

    // Versioning is YEAR.MONTH.RELEASE — set in the .csproj <Version> property
    public static readonly string Version =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    private static readonly Lazy<string> WindowsStubHash = new(() => ComputeStubHash(false));
    private static readonly Lazy<string> LinuxStubHash = new(() => ComputeStubHash(true));

    public static ILogger Logger = Log.ForContext("SourceContext", "Core");
    public static readonly string CurrentProcessPath = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty;

    // VVC_DATA_PATH points config, database, thumbnails and the default cache at another folder. Tests
    // use it to keep their throwaway state out of the user's real profile.
    public static readonly string DataPath =
        Environment.GetEnvironmentVariable("VVC_DATA_PATH") is { Length: > 0 } customDataPath
            ? customDataPath
            : Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRCVideoCacher");

    public static readonly string UtilsPath = Path.Join(DataPath, "Utils");
    public static readonly string DefaultCachePath = Path.Join(GetSystemCacheFolder(), "CachedAssets");
    public static event Action? OnCookiesUpdated;

    private static CookieStore? _cookies;
    private static readonly TaskCompletionSource CookiesReadySource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static CookieStore Cookies =>
        _cookies ??= new(Path.Join(DataPath, "cookies.dat"), Path.Join(DataPath, "youtube_cookies.txt"));

    /// <summary>Completes once the persisted cookie store has been loaded during backend startup.</summary>
    public static Task CookiesReady => CookiesReadySource.Task;

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchArgs.SetupArguments(args);
        DictionarySizeLimits.Lzma2 = 1024L * 1024 * 1024;
        // Must run before Steam API init — this process may be a privileged subprocess invoked by ElevatorManager
        HostsManager.Instance.TryRun();

        if (LaunchArgs.Uninstall)
        {
            LoggerUtils.AttachParentConsole();
            LoggerUtils.InitializeLogger();
            Logger = Log.ForContext("SourceContext", "Core");
            Uninstall.Run();
            Log.CloseAndFlush();
            Environment.Exit(0);
            return;
        }

#if STEAMRELEASE
        if (LaunchArgs.SteamSdk)
        {
            if (SteamAPI.RestartAppIfNecessary(new(4296960)))
            {
                Environment.Exit(0);
                return;
            }

            if (!SteamAPI.Init())
            {
                Console.Error.WriteLine("SteamAPI.Init() failed. Make sure Steam is running.");
                Environment.Exit(1);
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += (_, _) => SteamAPI.Shutdown();
        }
#endif

        if (Updater.Instance.RunUpdateHandler())
        {
            Environment.Exit(0);
            return;
        }

        _ = ChildProcessTracker.Instance;

        var processes = Process.GetProcessesByName("VRCVideoCacher");
        if (processes.Length > 1)
        {
            if (LaunchArgs.KillExistingInstance)
            {
                foreach (var process in processes)
                    if (process.Id != Environment.ProcessId)
                        Try.Run(() =>
                        {
                            process.Kill(true);
                            process.WaitForExit(3000);
                            Logger.Information(
                                "Killed existing instance with PID {Pid} due to kill existing instance argument.",
                                process.Id);
                        }).OnFailure(ex => Logger.Warning(ex,
                            "Failed to kill existing instance with PID {Pid}. It may still be running.", process.Id));
            }
            else
            {
                Console.WriteLine("Application is already running, Exiting...");
                Environment.Exit(0);
            }
        }

        foreach (var process in processes)
            process.TryDispose();

        LoggerUtils.InitializeLogger();
        Logger = Log.ForContext("SourceContext", "Core");

        Logger.Information(
            "VRCVideoCacher version {Version} created by {Elly}, {Natsumi}, {Haxy}, {Hauskaz}, {DubyaDude}", Version,
            CreatorElly, CreatorNatsumi, CreatorHaxy, CreatorHauskaz, CreatorDubyaDude);

        TaskScheduler.UnobservedTaskException += LoggerUtils.OnUnobservedTaskException;
#if !DEBUG
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LoggerUtils.LogUnhandledException(ex, "Unhandled exception");
            Log.CloseAndFlush();
        };
#endif

        // Clean up before the dashboard can launch any tool verification processes.
        Directory.CreateDirectory(UtilsPath);
        ToolManager.Instance.RemoveManagedYtdlp();
        BgUtilPotProvider.KillOrphanedInstances();

        if (!LaunchArgs.HasGui)
        {
            // Run backend only (console mode)
            InitVrcVideoCacher().GetAwaiter().GetResult();
            return;
        }

        // Start the UI
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static void InitializeUIBackend()
    {
        // Start backend on background thread
        Task.Run(async () =>
        {
            await Try.Run(async () => await InitVrcVideoCacher()).OnFailure(ex =>
            {
                Logger.Error(ex, "Backend error: {Message}", ex.Message);
                CookiesReadySource.TrySetResult();
                return Unit.TaskValue;
            });
        });
    }

    private static async Task InitVrcVideoCacher()
    {
        Try.Run(() => Console.Title = $"VRCVideoCacher v{Version}");

        // Load the cookie store before the dashboard/window checks cookie status. The dashboard is
        // constructed before this background backend starts, so notify it once the persisted cookies
        // are in memory.
        await Cookies.LoadAsync();
        NotifyCookiesUpdated();
        CookiesReadySource.TrySetResult();

        OpenVRService.Instance.Start();

        // Surface a fixed-port (9696) conflict up front — with the offending process — before WebServer
        // throws an opaque bind error. Reassignable ports (bgutil) handle themselves when they start.
        PortAudit.CheckWebServerPort();
        Updater.Instance.Cleanup();
        if (LaunchArgs.Reset)
        {
            FileTools.Instance.RestoreAllYtdl();
            Environment.Exit(0);
        }

        if (LaunchArgs.Hash)
        {
            Console.WriteLine(GetYtdlpHash(false));
            if (OperatingSystem.IsLinux())
                Console.WriteLine(GetYtdlpHash(true));
            Environment.Exit(0);
        }

        Console.CancelKeyPress += (_, _) => Environment.Exit(0);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => OnAppQuit();

        // Local config is tiny; load it before starting any background work that may depend on it.
        var config = ConfigManager.Instance.Config;

        // Remote config and update checks must never delay the web server or UI readiness. Update
        // failures are logged instead of aborting the backend.
        _ = VvcConfigService.Instance.GetConfig();
        // SABRRELEASE: the version carries a "-sabr" suffix, which SemVer ranks BELOW the plain release —
        // so the updater would consider mainline "newer" and overwrite the test build. Never self-update
        // a feature-branch build.
#if !STEAMRELEASE && !SABRRELEASE
        _ = Try.Run(Updater.Instance.CheckForUpdates).OnFailure(ex =>
        {
            Logger.Warning(ex, "Update check failed: {Message}", ex.Message);
            return Unit.TaskValue;
        });
#endif
        if (config.YtdlpAutoUpdate && !LaunchArgs.UseGlobalPath)
            _ = Try.Run(() => ProvisionToolsAsync(config)).OnFailure(ex =>
            {
                Logger.Warning(ex, "Tool provisioning failed: {Message}", ex.Message);
                return Unit.TaskValue;
            });
        else
            BgUtilPotProvider.EnableStartup();

        if (config.SabrRestreamEnabled)
            // SABR hands AVPro Opus-in-MP4, which an out-of-date Windows decodes as silent audio and
            // VRChat then shows as a video that never plays. Nothing in any log says so — hence the
            // explicit check. Runs off the startup path; it costs a decode of a ~1s clip.
            if (OperatingSystem.IsWindows())
                _ = OpusMp4Check.EnsureAsync();

        if (OperatingSystem.IsWindows())
            _ = Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows()) return;
                Try.Run(AutoStartShortcut.Instance.TryUpdateShortcutPath)
                    .OnFailure(ex => Logger.Warning(ex, "Failed to update autostart shortcut: {Message}", ex.Message));
            });
        WebServer.Instance.StartOrRestart();
        FileTools.Instance.BackupAllYtdl();
        _ = BulkPreCache.Instance.DownloadFileList();

        if (config.YtdlpUseCookies && !IsCookiesEnabledAndValid())
            Logger.Warning(
                "No cookies found, please use the browser extension to send cookies or disable \"YtdlpUseCookies\" in config.");

        _ = CacheManager.Instance;

        // run after init to avoid text spam blocking user input
        if (OperatingSystem.IsWindows())
            _ = WinGet.Instance.TryInstallPackages();

        await Task.Delay(-1);
    }

    /// <summary>
    /// Downloads/updates tools in the original order in the background, then enables the SABR POT
    /// provider once Deno is ready so tool network latency never blocks the local web server.
    /// </summary>
    private static async Task ProvisionToolsAsync(ConfigModel config)
    {
        try
        {
            var selectedRuntime = JsRuntimeLocator.ConfiguredKind(config.JsRuntime);
            if (config.SabrRestreamEnabled && selectedRuntime != JsRuntimeKind.Deno)
                await Try.Run(ToolManager.Instance.TryDownloadDeno).OnFailure(ex =>
                {
                    Logger.Warning(ex, "Deno update check failed: {Message}", ex.Message);
                    return Unit.TaskValue;
                });
            ToolManager.Instance.StartToolUpdaterThread();
            _ = Try.Run(ToolManager.Instance.TryDownloadFfmpeg).OnFailure(ex =>
            {
                Logger.Warning(ex, "FFmpeg update check failed: {Message}", ex.Message);
                return Unit.TaskValue;
            });
            if (selectedRuntime == JsRuntimeKind.Deno)
                await Try.Run(ToolManager.Instance.TryDownloadSelectedJsRuntime).OnFailure(ex =>
                {
                    Logger.Warning(ex, "JavaScript runtime update check failed: {Message}", ex.Message);
                    return Unit.TaskValue;
                });
            else
                _ = Try.Run(ToolManager.Instance.TryDownloadSelectedJsRuntime).OnFailure(ex =>
                {
                    Logger.Warning(ex, "JavaScript runtime update check failed: {Message}", ex.Message);
                    return Unit.TaskValue;
                });
        }
        finally
        {
            // Readiness checks may have arrived already; only now may they start the provider.
            BgUtilPotProvider.EnableStartup();
        }
    }

    private static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    public static async Task DeleteCookieFileAsync()
    {
        if (Cookies.Cookies.IsEmpty) return;
        await Cookies.ClearAsync();
        await Cookies.FlushAsync();
        Logger.Information("Deleted cookie file.");
    }

    [PublicAPI]
    public static Task DeleteCookieFile() => DeleteCookieFileAsync();

    public static bool DoesCookieFileExist() => !Cookies.Cookies.IsEmpty;

    public static bool IsCookiesEnabledAndValid() =>
        ConfigManager.Instance.Config.YtdlpUseCookies && Cookies.IsValid;

    public static bool IsCookiesValid(string cookies)
    {
        if (string.IsNullOrEmpty(cookies))
            return false;

        return cookies.Contains("youtube.com") && cookies.Contains("LOGIN_INFO");
    }

    public static async Task<bool?> ValidateCookiesAsync()
    {
        if (!IsCookiesEnabledAndValid())
            return null;

        return await Try.Run<bool?>(async () =>
        {
            using var handler = new HttpClientHandler();
            handler.AllowAutoRedirect = false;
            handler.CookieContainer = Cookies.ToCookieContainer();
            handler.UseCookies = true;
            using var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync("https://www.youtube.com/new", cts.Token);
            return response.StatusCode == HttpStatusCode.OK;
        }).GetOrElse(ex =>
        {
            Logger.Warning(ex, "Failed to validate cookies online: {Error}", ex.ToString());
            return Task.FromResult<bool?>(null);
        });
    }

    public static Stream GetYtDlpStub(bool useLinuxStub)
    {
        var prefix = useLinuxStub ? "_linux" : ".exe";
        return GetEmbeddedResource($"VRCVideoCacher.yt-dlp-stub{prefix}");
    }

    [PublicAPI]
    public static Stream GetEmbeddedResource(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var stream = assembly.GetManifestResourceStream(resourceName);
        return stream ?? throw new($"{resourceName} not found in resources.");
    }

    public static string GetYtdlpHash(bool useLinuxStub) =>
        (useLinuxStub ? LinuxStubHash : WindowsStubHash).Value;

    private static string ComputeStubHash(bool useLinuxStub)
    {
        using var stream = GetYtDlpStub(useLinuxStub);
        return Convert.ToBase64String(SHA256.HashData(stream));
    }

    public static string ComputeBinaryContentHash(byte[] base64) => Convert.ToBase64String(SHA256.HashData(base64));

    internal static string ComputeFileContentHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToBase64String(SHA256.HashData(stream));
    }

    private static string GetSystemCacheFolder()
    {
        if (OperatingSystem.IsWindows())
            return DataPath;

        var cachePath = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrEmpty(cachePath))
            cachePath = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");

        return Path.Join(cachePath, "VRCVideoCacher");
    }

    private static void OnAppQuit()
    {
        Try.Run(ChildProcessTracker.Instance.TerminateAll);
        Try.Run(() => Cookies.FlushOnExit());
        FileTools.Instance.RestoreAllYtdl();
        Logger.Information("Exiting...");
    }

    public static void NotifyCookiesUpdated()
    {
        OnCookiesUpdated?.Invoke();
    }
}