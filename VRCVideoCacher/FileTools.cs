using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using JetBrains.Annotations;
using Microsoft.Win32;
using ValveKeyValue;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher;

[Singleton]
public partial class FileTools
{
    private readonly string? _ytdlPathVrc;
    private readonly string? _backupPathVrc;
    private readonly string? _ytdlPathReso;
    private readonly string? _backupPathReso;

    private static readonly ImmutableList<string> SteamPaths =
    [
        ".var/app/com.valvesoftware.Steam/data/Steam", ".steam/steam", ".steam/debian-installation", ".local/share/Steam"
    ];

    private static readonly ImmutableList<string> SteamRegistryPaths =
    [
        @"HKEY_CURRENT_USER\Software\Valve\Steam", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam"
    ];

    private const string ResoniteAppId = "2519830";
    private const string VrcAppId = "438100";

    private FileTools()
    {
        var resoPath = !string.IsNullOrEmpty(ConfigManager.Instance.Config.ResonitePath)
            ? ConfigManager.Instance.Config.ResonitePath
            : GetAppLibraryPath(ResoniteAppId, ConfigManager.Instance.Config.PatchResonite)
                ?.Select(path => Path.Join(path, "steamapps", "common", "Resonite")).Where(Path.Exists).FirstOrDefault();
        if (!string.IsNullOrEmpty(resoPath))
        {
            _ytdlPathReso = Path.Join(resoPath, "RuntimeData", OperatingSystem.IsLinux() ? "yt-dlp_linux" : "yt-dlp.exe");
            _backupPathReso = $"{_ytdlPathReso}.bkp";
        }

        var vrcDataPath = GetVrcDataPath();
        if (vrcDataPath == null)
            return;

        var vrcPath = Path.Join(vrcDataPath, "Tools", "yt-dlp.exe");
        if (!File.Exists(vrcPath))
            Log.Warning("YT-DLP not found at expected VRChat path: {Path}", vrcPath);
        else
        {
            _ytdlPathVrc = vrcPath;
            _backupPathVrc = $"{vrcPath}.bkp";
        }
    }

    private string? GetVrcDataPath()
    {
        if (!string.IsNullOrEmpty(ConfigManager.Instance.Config.VrChatPath))
            return ConfigManager.Instance.Config.VrChatPath;

        if (OperatingSystem.IsWindows())
        {
            var localLowPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low";
            return Path.Join(localLowPath, "VRChat", "VRChat");
        }

        if (OperatingSystem.IsLinux())
        {
            var compatPath = GetCompatPath(VrcAppId);
            if (compatPath == null)
            {
                Log.Error("Unable to find VRChat compatdata path, VRChat patching will not work.");
                return null;
            }

            return Path.Join(compatPath, "pfx/drive_c/users/steamuser/AppData/LocalLow", "VRChat", "VRChat");
        }

        throw new NotImplementedException("Unknown platform");
    }

    [PublicAPI]
    public static List<string> GetSteamInstallPaths()
    {
        if (OperatingSystem.IsWindows())
            return GetWindowsSteamInstallPaths();

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return SteamPaths
            .Select(steamPath => Path.Join(home, steamPath))
            .Where(Directory.Exists)
            .ToList();
    }

    [SupportedOSPlatform("windows")]
    private static List<string> GetWindowsSteamInstallPaths() =>
        SteamRegistryPaths
            .Select(registryPath => Registry.GetValue(registryPath, "InstallPath", null) as string)
            .Where(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    [SuppressMessage("ReSharper", "StringLiteralTypo")]
    private List<string>? GetAppLibraryPath(string appid, bool isEnabled)
    {
        var vdfPath = GetSteamInstallPaths()
            .Select(path => Path.Join(path, "steamapps", "libraryfolders.vdf"))
            .FirstOrDefault(File.Exists);
        if (vdfPath == null)
        {
            if (isEnabled)
                Log.Error("GetAppLibraryPath: Couldn't find libraryfolders.vdf!");
            else
                Log.Warning("GetAppLibraryPath: Couldn't find libraryfolders.vdf!");
            return null;
        }

        Log.Debug("GetAppLibraryPath: Using VDF path {VdfPath}", vdfPath);

        List<string> libraryPaths = [];
        var result = Try.Run(() =>
        {
            using var stream = File.OpenRead(vdfPath);
            KVObject data = KVSerializer.Create(KVSerializationFormat.KeyValues1Text).Deserialize(stream);
            foreach (var (_, folder) in data)
                if (folder["apps"].ContainsKey(appid))
                    libraryPaths.Add(folder["path"].ToString(CultureInfo.InvariantCulture));

            return true;
        }).GetOrElse(ex =>
        {
            if (isEnabled)
                Log.Error(ex, "GetAppLibraryPath: Exception while reading libraryfolders.vdf: {Error}", ex.Message);
            else
                Log.Warning(ex, "GetAppLibraryPath: Exception while reading libraryfolders.vdf: {Error}", ex.Message);
            return false;
        });

        if (!result) return null;

        libraryPaths = [.. libraryPaths.Where(Path.Exists)];

        // ReSharper disable once InvertIf
        if (libraryPaths.Count == 0)
        {
            if (isEnabled)
                Log.Error("Failed to find library path for Steam app {AppId}.", appid);
            else
                Log.Warning("Failed to find library path for Steam app {AppId}.", appid);
            return null;
        }

        return libraryPaths;
    }

    [SupportedOSPlatform("linux")]
    [SuppressMessage("ReSharper", "StringLiteralTypo")]
    private string? GetCompatPath(string appid)
    {
        var libraryPaths = GetAppLibraryPath(appid, ConfigManager.Instance.Config.PatchVrChat);
        var paths = libraryPaths?.Select(path => Path.Join(path, "steamapps", "compatdata", appid))
            .Where(Path.Exists)
            .ToImmutableList();
        return paths?.Count > 0 ? paths.First() : null;
    }

    [PublicAPI]
    public string? LocateFile(string filename)
    {
        var systemPath = Environment.GetEnvironmentVariable("PATH");
        if (systemPath == null) return null;

        foreach (var directory in systemPath.Split(Path.PathSeparator))
        {
            var path = Path.Join(directory, filename);
            if (Path.Exists(path))
                return path;
        }

        return null;
    }

    [PublicAPI]
    public void MarkFileExecutable(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"File not found: {path}");

        if (OperatingSystem.IsWindows()) return;
        var mode = File.GetUnixFileMode(path);
        mode |= UnixFileMode.UserExecute;
        File.SetUnixFileMode(path, mode);
    }

    [PublicAPI]
    public void BackupAllYtdl()
    {
        if (ConfigManager.Instance.Config.PatchVrChat)
        {
            Log.Information("Patching VRChat yt-dlp");
            if (!BackupAndReplaceYtdl(_ytdlPathVrc, _backupPathVrc, false))
                Log.Error("Can't find VRC data, it may not be installed. {Path}", _ytdlPathVrc);
        }

        // ReSharper disable once InvertIf
        if (ConfigManager.Instance.Config.PatchResonite)
        {
            Log.Information("Patching Resonite yt-dlp");
            if (!BackupAndReplaceYtdl(_ytdlPathReso, _backupPathReso, OperatingSystem.IsLinux()))
                Log.Warning("Can't find Resonite data, it may not be installed. {Path}", _ytdlPathReso);
        }
    }

    [PublicAPI]
    public void RestoreAllYtdl()
    {
        RestoreYtdl(_ytdlPathVrc, _backupPathVrc);
        RestoreYtdl(_ytdlPathReso, _backupPathReso);
    }

    private bool BackupAndReplaceYtdl(string? ytdlPath, string? backupPath, bool useLinuxStub)
    {
        if (string.IsNullOrEmpty(ytdlPath) ||
            string.IsNullOrEmpty(backupPath) ||
            !Directory.Exists(Path.GetDirectoryName(ytdlPath)))
            return false;

        var markerPath = MarkerPath(backupPath);
        if (File.Exists(ytdlPath))
        {
            // Metadata identifies our stub on Windows without reading the whole game binary. Only fall
            // back to hashing (streamed, no full byte[]) when metadata is unavailable or unrecognised.
            var isStub = IsOurStub(ytdlPath);
            if (!isStub)
            {
                var hash = Program.ComputeFileContentHash(ytdlPath);
                isStub = hash == Program.GetYtdlpHash(useLinuxStub) ||
                         hash == ReadMarkerHash(markerPath);
            }
            if (isStub)
            {
                if (!File.Exists(backupPath))
                {
                    Log.Information("YT-DLP is already patched.");
                    return true;
                }

                // A previous run was killed before it could restore the game's yt-dlp. Restore it
                // first, then back it up again instead of treating the stale stub as the original.
                Log.Information("Recovering YT-DLP from a previous interrupted patch.");
                RestoreYtdl(ytdlPath, backupPath);
            }
            else if (File.Exists(backupPath))
            {
                // The game replaced yt-dlp while we were not running; the old backup is stale.
                File.SetAttributes(backupPath, FileAttributes.Normal);
                File.Delete(backupPath);
                DeleteMarker(markerPath);
            }

            if (File.Exists(ytdlPath))
            {
                File.Move(ytdlPath, backupPath);
                Log.Information("Backed up YT-DLP.");
            }
        }

        using var stream = Program.GetYtDlpStub(useLinuxStub);
        using var fileStream = File.Create(ytdlPath);
        stream.CopyTo(fileStream);
        fileStream.Close();
        var attr = File.GetAttributes(ytdlPath);
        attr |= FileAttributes.ReadOnly;
        File.SetAttributes(ytdlPath, attr);
        MarkFileExecutable(ytdlPath);
        File.WriteAllText(markerPath, Program.GetYtdlpHash(useLinuxStub));
        Log.Information("Patched YT-DLP.");
        return true;
    }

    private void RestoreYtdl(string? ytdlPath, string? backupPath)
    {
        if (string.IsNullOrEmpty(ytdlPath) ||
            string.IsNullOrEmpty(backupPath) ||
            !File.Exists(backupPath))
            return;

        Log.Information("Restoring yt-dlp...");
        if (File.Exists(ytdlPath))
        {
            File.SetAttributes(ytdlPath, FileAttributes.Normal);
            File.Delete(ytdlPath);
        }

        File.Move(backupPath, ytdlPath);
        var attr = File.GetAttributes(ytdlPath);
        attr &= ~FileAttributes.ReadOnly;
        File.SetAttributes(ytdlPath, attr);
        DeleteMarker(MarkerPath(backupPath));
        Log.Information("Restored YT-DLP.");
    }

    private static string MarkerPath(string backupPath) => $"{backupPath}.vvc";

    private static string? ReadMarkerHash(string markerPath)
    {
        if (!File.Exists(markerPath))
            return null;
        try
        {
            return File.ReadAllText(markerPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void DeleteMarker(string markerPath)
    {
        try
        {
            File.Delete(markerPath);
        }
        catch (FileNotFoundException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Identifies our own stub even after an app update changed its hash. The published stub carries
    /// <c>ProductName=yt-dlp-stub</c>; the marker covers platforms where that metadata is unavailable.
    /// </summary>
    private static bool IsOurStub(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.Equals(info.ProductName, "yt-dlp-stub", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(info.CompanyName, "yt-dlp-stub", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(info.OriginalFilename, "yt-dlp-stub.dll", StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}