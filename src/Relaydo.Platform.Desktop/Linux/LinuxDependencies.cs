using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop.Linux;

public enum DependencyState
{
    Ready, Missing, Unavailable, Unsupported, NoAgent, Cancelled, Denied, Failed, Busy
}

public sealed record DependencyReport(DependencyState State, string[] Missing, string[] Unavailable, bool Changed = false);

/// Checks the local APT database without elevation. Only the fixed package set below
/// can reach apt-get, even if the desktop name or a displayed report is modified.
public sealed class LinuxDependencies
{
    private const string Query = "/usr/bin/dpkg-query", Cache = "/usr/bin/apt-cache";
    private const string Apt = "/usr/bin/apt-get", Pkexec = "/usr/bin/pkexec";
    private const string LegacyVa = "gstreamer1.0-vaapi";
    private static readonly string[] Media =
    [
        "libpulse0", "gstreamer1.0-plugins-base", "gstreamer1.0-plugins-bad",
        "gstreamer1.0-libav", "gstreamer1.0-tools"
    ];
    private static readonly string[] X11 =
    [
        "libx11-6", "libxrandr2", "libxfixes3", "libxss1", "libxtst6",
        "libxkbcommon0", "libx11-xcb1", "libxcb-shm0"
    ];
    private static readonly string[] Wayland =
        ["xdg-desktop-portal", "pipewire", "gstreamer1.0-pipewire"];
    private static readonly string[] Alternatives =
        ["pulseaudio", "pipewire-pulse", "wireplumber", "pipewire-media-session", LegacyVa];

    private readonly bool wayland;
    private readonly string[] required;
    private readonly Func<string, bool> exists;
    private readonly Func<ProcessStartInfo, Task<(int Code, string Output, string Error)>> run;
    private int installing;

    public LinuxDependencies(bool wayland) : this(wayland,
        Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ??
        Environment.GetEnvironmentVariable("DESKTOP_SESSION") ?? "", File.Exists, RunAsync) { }

    internal LinuxDependencies(bool wayland, string desktop, Func<string, bool> exists,
        Func<ProcessStartInfo, Task<(int Code, string Output, string Error)>> run)
    {
        this.wayland = wayland;
        this.exists = exists;
        this.run = run;
        var packages = new List<string>(Media);
        packages.AddRange(wayland ? Wayland : X11);
        if (wayland)
        {
            foreach (string part in desktop.Split(':', StringSplitOptions.TrimEntries))
            {
                string? backend = part.ToLowerInvariant() switch
                {
                    "ubuntu" or "gnome" or "gnome-classic" or "ubuntu-wayland" => "xdg-desktop-portal-gnome",
                    "kde" or "plasma" or "plasmawayland" => "xdg-desktop-portal-kde",
                    "sway" or "wayfire" or "wlroots" or "river" or "labwc" => "xdg-desktop-portal-wlr",
                    "hyprland" => "xdg-desktop-portal-hyprland",
                    _ => null
                };
                if (backend == null) continue;
                packages.Add(backend);
                break;
            }
        }
        required = packages.ToArray();
    }

    private static ProcessStartInfo Command(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false, WorkingDirectory = "/", CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // Keep the user's session for polkit. Parse only the unprivileged tools in C locale.
        if (file != Pkexec) info.Environment["LC_ALL"] = "C";
        return info;
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(ProcessStartInfo info)
    {
        using var process = Process.Start(info) ?? throw new IOException("Cannot start the package manager.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        // Never interrupt an active dpkg transaction or handle an administrator password.
        if (info.FileName == Pkexec) await process.WaitForExitAsync().ConfigureAwait(false);
        else
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                throw;
            }
        }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static HashSet<string> Installed(string output)
    {
        var installed = new HashSet<string>(StringComparer.Ordinal);
        // The shipping Linux build is x86_64. i386 libraries can coexist with missing amd64 ones.
        foreach (string row in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (row.TrimEnd('\r').Split('\t') is [var name, "amd64" or "all", "installed"])
                installed.Add(name);
        return installed;
    }

    private static HashSet<string> Candidates(string output)
    {
        var available = new HashSet<string>(StringComparer.Ordinal);
        string? name = null;
        foreach (string row in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = row.Trim();
            if (!char.IsWhiteSpace(row[0]) && line.EndsWith(':'))
                name = line[..^1].Split(':')[0];
            else if (name != null && line.StartsWith("Candidate:", StringComparison.Ordinal))
            {
                if (line[10..].Trim() is not ("" or "(none)")) available.Add(name);
                name = null;
            }
        }
        return available;
    }

    public async Task<DependencyReport> CheckAsync()
    {
        if (!exists(Query) || !exists(Cache) || !exists(Apt))
            return new(DependencyState.Unsupported, [], []);
        var query = Command(Query, ["-W", "-f=${Package}\\t${Architecture}\\t${db:Status-Status}\\n",
            .. required, .. Alternatives]);
        var packages = await run(query).ConfigureAwait(false);
        // Exit 1 is also returned when a queried package has never been installed.
        if (packages.Code is not (0 or 1) || (packages.Code == 0 && string.IsNullOrWhiteSpace(packages.Output)))
            throw new IOException("Could not read the installed package list.");
        var installed = Installed(packages.Output);
        var wanted = new List<string>(required);
        // Preserve the existing sound server and PipeWire session manager.
        if (!installed.Contains("pulseaudio") && !installed.Contains("pipewire-pulse"))
            wanted.Add("pipewire-pulse");
        if ((wayland || wanted.Contains("pipewire-pulse")) &&
            !installed.Contains("wireplumber") && !installed.Contains("pipewire-media-session"))
            wanted.Add("wireplumber");
        wanted.Add(LegacyVa);
        var missing = wanted.Where(p => !installed.Contains(p)).ToArray();
        if (missing.Length == 0) return new(DependencyState.Ready, [], []);

        var policy = await run(Command(Cache, ["policy", .. missing])).ConfigureAwait(false);
        if (policy.Code != 0) throw new IOException("Could not read the APT package index.");
        var candidates = Candidates(policy.Output);
        var available = missing.Where(candidates.Contains).ToArray();
        // Newer distributions have moved VA encoders into plugins-bad.
        var unavailable = missing.Where(p => p != LegacyVa && !candidates.Contains(p)).ToArray();
        var state = available.Length > 0
            ? exists(Pkexec) ? DependencyState.Missing : DependencyState.NoAgent
            : unavailable.Length > 0 ? DependencyState.Unavailable : DependencyState.Ready;
        return new(state, available, unavailable);
    }

    public async Task<DependencyReport> InstallAsync()
    {
        if (Interlocked.Exchange(ref installing, 1) != 0) return new(DependencyState.Busy, [], []);
        try
        {
            // Recompute from the trusted list in case a package changed since the UI opened.
            var before = await CheckAsync().ConfigureAwait(false);
            if (before.State != DependencyState.Missing) return before;
            var command = Command(Pkexec, [
                "--disable-internal-agent", Apt, "--yes", "--no-remove", "--no-upgrade",
                "--no-install-recommends", "-o", "DPkg::Lock::Timeout=15", "install", .. before.Missing
            ]);
            var result = await run(command).ConfigureAwait(false);
            if (result.Code == 126) return before with { State = DependencyState.Cancelled };
            if (result.Code == 127) return before with { State = DependencyState.Denied };
            var after = await CheckAsync().ConfigureAwait(false);
            bool changed = before.Missing.Except(after.Missing).Except(after.Unavailable).Any();
            if (result.Code != 0 || after.Missing.Length != 0)
            {
                bool locked = result.Error.Contains("/var/lib/dpkg/lock", StringComparison.Ordinal) ||
                              result.Error.Contains("/var/cache/apt/archives/lock", StringComparison.Ordinal);
                return after with { State = locked ? DependencyState.Busy : DependencyState.Failed, Changed = changed };
            }
            return after with { Changed = changed };
        }
        finally { Volatile.Write(ref installing, 0); }
    }
}
