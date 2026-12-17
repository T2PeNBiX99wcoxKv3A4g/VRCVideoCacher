using System.Text.Json.Serialization;
using Avalonia.Threading;
using JetBrains.Annotations;
using Newtonsoft.Json;
using Semver;
using VRCVideoCacher.API;
using VRCVideoCacher.Extensions;
using VRCVideoCacher.Utils;
using VRCVideoCacher.Views;

namespace VRCVideoCacher.Services;

[Singleton]
public partial class VvcConfigService
{
    [PublicAPI] public VvcConfig CurrentConfig { get; private set; } = new();
    public static event Action? OnApiConfigChanged;

    [PublicAPI]
    public async Task GetConfig()
    {
        await Try.Run(async () =>
        {
            using var req = await HttpUtil.HttpClient.GetAsync("https://vvc.ellyvr.dev/api/v1/config");
            if (req.IsSuccessStatusCode)
            {
                var deserialized = JsonConvert.DeserializeObject<VvcConfig>(await req.Content.ReadAsStringAsync());
                if (deserialized != null)
                {
                    CurrentConfig = deserialized;
                    OnApiConfigChanged?.Invoke();
                    await CheckMinVer(deserialized);
                }
            }
        }).OnFailure(ex =>
        {
            Log.Warning(ex, "Failed to get config from Video Cacher API.");
            return Unit.TaskValue;
        });
    }

    public static Task CheckMinVer(VvcConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.minVer) ||
            !SemVersion.TryParse(config.minVer, out var minVersion) ||
            !SemVersion.TryParse(Program.Version, out var currentVersion) ||
            SemVersion.ComparePrecedence(currentVersion, minVersion) >= 0)
            return Task.CompletedTask;

        Program.Logger.Warning(
            "Current version {CurrentVersion} is lower than the minimum required version {MinVersion}.",
            currentVersion, minVersion);
        ApiController.Enabled = false;
        Dispatcher.UIThread.Post(() =>
        {
            var popup = new PopupWindow(
                $"Your version of VRCVideoCacher ({currentVersion}) is lower than the minimum required version ({minVersion}). Please update to continue using the application.")
            {
                Title = "Minimum Version Required",
                ShowActivated = false
            };
            popup.Show();
            popup.FlashTaskbar();
        });
        return Task.CompletedTask;
    }
}

[PublicAPI]
public class VvcConfig
{
    [JsonPropertyName("motd")] public string Motd { get; set; } = string.Empty;

    [JsonPropertyName("retryCount")] public int RetryCount { get; set; } = 7;

    [JsonPropertyName("minVer")] public string? minVer { get; set; }
}
