using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using JetBrains.Annotations;
using VRCVideoCacher.API;

namespace VRCVideoCacher.Utils;

[Singleton]
public partial class ElevatorManager
{
    [PublicAPI] public bool HasHostsLine = HostsManager.Instance.IsHostAdded();

    private readonly bool _inPressureVessel = Directory.Exists("/run/pressure-vessel");

    private static readonly ImmutableList<string> Candidates =
    [
        "/usr/lib/pressure-vessel/from-host/bin/steam-runtime-launch-client",
        "/usr/bin/steam-runtime-launch-client",
        "/usr/lib/pressure-vessel/bin/steam-runtime-launch-client"
    ];

    private static string? FindLaunchClient() => Candidates.FirstOrDefault(File.Exists);

    private static string? FindHostBin(string name)
    {
        var paths = new[]
        {
            $"/usr/bin/{name}", $"/bin/{name}", $"/usr/local/bin/{name}"
        };
        return (from p in paths
            let check = Directory.Exists("/run/pressure-vessel") ? $"/run/host{p}" : p
            where File.Exists(check)
            select p).FirstOrDefault();
    }

    /// <summary>
    /// Wraps a path in quotes for a command line that is built as one string (the elevated helper has to
    /// receive the app path as a single argument even when the install path contains spaces).
    /// </summary>
    private static string Quote(string value) => $"\"{value.Replace("\"", "\\\"")}\"";

    private Process? MakeLinuxElevatedProcess(string flag)
    {
        var launchClient = _inPressureVessel ? FindLaunchClient() : null;
        Log.Debug("InPressureVessel={InPressureVessel} launch-client={LC}", _inPressureVessel, launchClient ?? "n/a");

        var appPath = Environment.ProcessPath!;

        ProcessStartInfo MakeStartInfo(string exe, string args) => launchClient != null
            ? new()
            {
                FileName = launchClient,
                Arguments = $"--alongside-steam -- {Quote(exe)} {args}",
                UseShellExecute = false
            }
            : new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false
            };

        // 1. Try pkexec
        var pkexec = FindHostBin("pkexec");
        if (pkexec != null)
        {
            Log.Debug("Using pkexec");
            return new()
            {
                StartInfo = MakeStartInfo(pkexec, $"{Quote(appPath)} {flag}")
            };
        }

        // 2. Try sudo -A with a graphical askpass helper
        string[] askpassCandidates =
        [
            "/usr/lib/openssh/gnome-ssh-askpass",
            "/usr/lib/ssh/x11-ssh-askpass",
            "/usr/bin/ksshaskpass",
            "/usr/lib/seahorse/seahorse-ssh-askpass"
        ];
        foreach (var askpass in askpassCandidates)
        {
            var check = _inPressureVessel ? $"/run/host{askpass}" : askpass;
            if (!File.Exists(check)) continue;
            Log.Debug("Using sudo -A with askpass: {Askpass}", askpass);
            var psi = MakeStartInfo("/usr/bin/sudo", $"-A {Quote(appPath)} {flag}");
            psi.Environment["SUDO_ASKPASS"] = askpass;
            return new()
            {
                StartInfo = psi
            };
        }

        // 3. Fall back to a terminal emulator with sudo
        string[] terminals =
            ["x-terminal-emulator", "xterm", "konsole", "gnome-terminal", "xfce4-terminal", "mate-terminal"];
        foreach (var term in terminals)
        {
            var termPath = FindHostBin(term);
            if (termPath == null) continue;
            Log.Debug("Using terminal {Term} with sudo", termPath);
            var termArgs = termPath.Contains("gnome-terminal")
                ? $"-- /usr/bin/sudo {Quote(appPath)} {flag}"
                : $"-e /usr/bin/sudo {Quote(appPath)} {flag}";
            return new()
            {
                StartInfo = MakeStartInfo(termPath, termArgs)
            };
        }

        Log.Error("No elevation method found. Please manually edit /etc/hosts.");
        return null;
    }

    [PublicAPI]
    public void ToggleHostLine()
    {
        if (HasHostsLine)
            RemoveHostFile();
        else
            AddHostFile();
    }

    [PublicAPI]
    public Process? StartElevated(string flag)
    {
        Process? proc;
        if (OperatingSystem.IsWindows())
        {
            proc = new()
            {
                StartInfo =
                {
                    FileName = Environment.ProcessPath,
                    Arguments = flag,
                    UseShellExecute = true,
                    Verb = "runas"
                }
            };
            try
            {
                proc.Start();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                Log.Warning("User cancelled UAC prompt.");
                return null;
            }
        }
        else
        {
            proc = MakeLinuxElevatedProcess(flag);
            if (proc == null) return null;
            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to launch privilege elevator for {Flag}.", flag);
                return null;
            }
        }

        proc.WaitForExit();
        return proc;
    }

    private void AddHostFile()
    {
        var proc = StartElevated("--addhost");
        if (proc == null) return;

        if (HostsManager.Instance.IsHostAdded())
        {
            Log.Information("Host entry added successfully.");
            HasHostsLine = true;
            ConfigManager.Instance.Config.YtdlpWebServerUrl = "http://localhost.youtube.com:9696";
            ConfigManager.Instance.TrySaveConfig();
            WebServer.Instance.StartOrRestart();
        }
        else
            Log.Warning(
                "Host entry not found after elevation — user may have cancelled or elevation failed (exit code: {ExitCode}).",
                proc.ExitCode);
    }

    private void RemoveHostFile()
    {
        var proc = StartElevated("--removehost");
        if (proc == null) return;

        if (!HostsManager.Instance.IsHostAdded())
        {
            Log.Information("Host entry removed successfully.");
            HasHostsLine = false;
            ConfigManager.Instance.Config.YtdlpWebServerUrl = "http://localhost:9696";
            ConfigManager.Instance.TrySaveConfig();
            WebServer.Instance.StartOrRestart();
        }
        else
            Log.Warning(
                "Host entry still present after elevation — user may have cancelled or elevation failed (exit code: {ExitCode}).",
                proc.ExitCode);
    }
}