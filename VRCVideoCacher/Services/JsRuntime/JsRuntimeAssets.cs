using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VRCVideoCacher.Services.JsRuntime;

/// <summary>
/// Pure asset/URL selection for managed JavaScript runtime downloads. Kept free of I/O so the
/// platform mapping and version selection can be unit tested without touching the network.
/// </summary>
public static class JsRuntimeAssets
{
    public const string NodeIndexUrl = "https://nodejs.org/dist/index.json";
    public const string NodeDistBaseUrl = "https://nodejs.org/dist/";
    public const string BunLatestDownloadBaseUrl = "https://github.com/oven-sh/bun/releases/latest/download/";

    /// <summary>
    /// Picks the latest Node.js LTS release from dist/index.json (entries are ordered newest first;
    /// the first entry with a non-empty string <c>lts</c> wins). Falls back to the newest entry when
    /// no LTS release is listed. Returns the version with its leading "v" (e.g. "v22.11.0").
    /// </summary>
    public static string? SelectLatestNodeVersion(string indexJson)
    {
        try
        {
            var releases = JArray.Parse(indexJson);
            string? newest = null;
            foreach (var release in releases.OfType<JObject>())
            {
                var version = release["version"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(version))
                    continue;
                newest ??= version;
                if (release["lts"]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace(release["lts"]?.Value<string>()))
                    return version;
            }

            return newest;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Stable asset name for a Node.js release, or null for an unsupported OS/architecture.</summary>
    public static string? NodeAssetName(string version, bool isWindows, Architecture architecture)
    {
        var arch = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (arch is null)
            return null;

        var normalized = version.StartsWith('v') ? version : $"v{version}";
        var platform = isWindows ? "win" : "linux";
        var extension = isWindows ? "zip" : "tar.xz";
        return $"node-{normalized}-{platform}-{arch}.{extension}";
    }

    public static string? NodeAssetNameForCurrentPlatform(string version) =>
        OperatingSystem.IsWindows()
            ? NodeAssetName(version, true, RuntimeInformation.OSArchitecture)
            : OperatingSystem.IsLinux()
                ? NodeAssetName(version, false, RuntimeInformation.OSArchitecture)
                : null;

    public static string NodeDownloadUrl(string version, string assetName)
    {
        var normalized = version.StartsWith('v') ? version : $"v{version}";
        return $"{NodeDistBaseUrl}{normalized}/{assetName}";
    }

    /// <summary>Stable asset name for the latest Bun release, or null for an unsupported OS/architecture.</summary>
    public static string? BunAssetName(bool isWindows, Architecture architecture)
    {
        var arch = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (arch is null)
            return null;

        return $"bun-{(isWindows ? "windows" : "linux")}-{arch}.zip";
    }

    public static string? BunAssetNameForCurrentPlatform() =>
        OperatingSystem.IsWindows()
            ? BunAssetName(true, RuntimeInformation.OSArchitecture)
            : OperatingSystem.IsLinux()
                ? BunAssetName(false, RuntimeInformation.OSArchitecture)
                : null;

    public static string BunDownloadUrl(string assetName) => $"{BunLatestDownloadBaseUrl}{assetName}";
}
