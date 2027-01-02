using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Relaydo.Platform.Desktop.Linux;
using Xunit;

namespace Relaydo.LinuxUpdates.Tests;

public sealed class LinuxDependenciesTests
{
    private const string Query = "/usr/bin/dpkg-query";
    private const string Policy = "/usr/bin/apt-cache";
    private const string Elevate = "/usr/bin/pkexec";
    private const string Decoder = "gstreamer1.0-libav";
    private const string Gnome = "xdg-desktop-portal-gnome";
    private const string Kde = "xdg-desktop-portal-kde";

    // No installation test executes a child process. The fixture intentionally reports
    // a foreign architecture and a stale package record for each missing component.
    private sealed class Packages(params string[] missing)
    {
        public readonly HashSet<string> Gaps = new(missing);
        public readonly HashSet<string> Unavailable = new();
        public readonly List<ProcessStartInfo> Calls = new();
        public int InstallCode;
        public bool InstallChangesState = true;

        public LinuxDependencies Service(bool wayland = true, string desktop = "ubuntu:GNOME",
            Func<string, bool>? exists = null) => new(wayland, desktop, exists ?? (_ => true), Run);

        private Task<(int, string, string)> Run(ProcessStartInfo command)
        {
            Calls.Add(command);
            var args = command.ArgumentList;
            switch (command.FileName)
            {
                case Query:
                    var names = args.Where(a => a.Length != 0 && char.IsAsciiLetterLower(a[0])).ToArray();
                    string packages = string.Concat(names.Select(name => Gaps.Contains(name)
                        ? $"{name}\ti386\tinstalled\n{name}\tamd64\tconfig-files\n"
                        : $"{name}\tamd64\tinstalled\n"));
                    return Task.FromResult((names.Any(Gaps.Contains) ? 1 : 0, packages, ""));
                case Policy:
                    string candidates = string.Concat(args.Skip(1).Select(name =>
                        $"{name}:\n  Installed: (none)\n  Candidate: {(Unavailable.Contains(name) ? "(none)" : "1.0")}\n"));
                    return Task.FromResult((0, candidates + "unrequested-package:\n  Candidate: 2.0\n", ""));
                case Elevate:
                    if (InstallCode == 0 && InstallChangesState)
                        Gaps.ExceptWith(args.SkipWhile(a => a != "install").Skip(1));
                    return Task.FromResult((InstallCode, "", ""));
                default:
                    throw new InvalidOperationException(command.FileName);
            }
        }
    }

    [Theory]
    [InlineData(true, "ubuntu:GNOME", Gnome, Kde)]
    [InlineData(true, "KDE", Kde, Gnome)]
    [InlineData(false, "GNOME", "libxtst6", Gnome)]
    public async Task ProbeSelectsComponentsForTheActiveSession(bool wayland, string desktop,
        string expected, string excluded)
    {
        var host = new Packages(Gnome, Kde, "libxtst6", "gstreamer1.0-pipewire", Decoder, "libpulse0");
        var report = await host.Service(wayland, desktop).CheckAsync();
        Assert.Equal(DependencyState.Missing, report.State);
        Assert.Contains(expected, report.Missing);
        Assert.DoesNotContain(excluded, report.Missing);
        Assert.Equal(wayland, report.Missing.Contains("gstreamer1.0-pipewire"));
        Assert.Contains(Decoder, report.Missing);
        Assert.Contains("libpulse0", report.Missing);
        Assert.DoesNotContain(host.Calls, p => p.FileName == Elevate);
    }

    [Fact]
    public async Task InstallationUsesOnlyTheFixedMissingPackagesAndVerifiesTheResult()
    {
        var host = new Packages(Decoder, Gnome, Kde, "libpulse0");
        var service = host.Service(true, "GNOME'; install unrequested-package; #");
        var shown = await service.CheckAsync();
        Assert.Equal(DependencyState.Missing, shown.State);
        shown.Missing[0] = "--allow-unauthenticated";
        var result = await service.InstallAsync();
        Assert.Equal(DependencyState.Ready, result.State);
        Assert.True(result.Changed);
        Assert.Empty(result.Missing);
        var install = Assert.Single(host.Calls, p => p.FileName == Elevate);
        Assert.False(install.UseShellExecute);
        Assert.Empty(install.Arguments);
        var args = install.ArgumentList;
        Assert.Equal("--disable-internal-agent", args[0]);
        Assert.Equal("/usr/bin/apt-get", args[1]);
        Assert.Contains("--yes", args);
        Assert.Contains("--no-remove", args);
        Assert.Contains("--no-upgrade", args);
        Assert.Contains("--no-install-recommends", args);
        Assert.Equal(new[] { Decoder, "libpulse0" }, args.SkipWhile(a => a != "install").Skip(1).Order());
        Assert.DoesNotContain(args, arg => arg.Contains(';') || arg.Contains("--allow-unauthenticated"));
        Assert.Contains(host.Calls.Skip(host.Calls.IndexOf(install) + 1), p => p.FileName == Query);
    }

    [Fact]
    public async Task ExistingSoundServerAndSessionManagerArePreserved()
    {
        var host = new Packages("pipewire-pulse", "wireplumber");
        var report = await host.Service().CheckAsync();
        Assert.DoesNotContain("pipewire-pulse", report.Missing);
        Assert.DoesNotContain("wireplumber", report.Missing);
        host.Gaps.UnionWith(["pulseaudio", "pipewire-media-session"]);
        report = await host.Service().CheckAsync();
        Assert.Contains("pipewire-pulse", report.Missing);
        Assert.Contains("wireplumber", report.Missing);
    }

    [Fact]
    public async Task AlreadyInstalledComponentsNeverRequestElevation()
    {
        var host = new Packages();
        var result = await host.Service().InstallAsync();
        Assert.Equal(DependencyState.Ready, result.State);
        Assert.False(result.Changed);
        Assert.DoesNotContain(host.Calls, p => p.FileName == Elevate);
    }

    [Theory]
    [InlineData(126, DependencyState.Cancelled)]
    [InlineData(127, DependencyState.Denied)]
    [InlineData(100, DependencyState.Failed)]
    public async Task FailedAuthorizationsAndAptErrorsAreNotRetried(int code, DependencyState state)
    {
        var host = new Packages(Decoder) { InstallCode = code };
        var result = await host.Service().InstallAsync();
        Assert.Equal(state, result.State);
        Assert.False(result.Changed);
        Assert.Single(host.Calls, p => p.FileName == Elevate);
    }

    [Fact]
    public async Task ExitCodeZeroCannotConcealMissingPackages()
    {
        var host = new Packages(Decoder) { InstallChangesState = false };
        var result = await host.Service().InstallAsync();
        Assert.NotEqual(DependencyState.Ready, result.State);
        Assert.Contains(Decoder, result.Missing);
        Assert.False(result.Changed);
    }

    [Fact]
    public async Task AComponentWithNoRepositoryCandidateDoesNotReachTheInstaller()
    {
        var host = new Packages(Decoder);
        host.Unavailable.Add(Decoder);
        var report = await host.Service().InstallAsync();
        Assert.Contains(Decoder, report.Unavailable);
        Assert.DoesNotContain(host.Calls, p => p.FileName == Elevate);
    }

    [Theory]
    [InlineData(Query, DependencyState.Unsupported)]
    [InlineData(Elevate, DependencyState.NoAgent)]
    public async Task UnavailableSystemToolsDoNotStartAnInstallation(string tool, DependencyState state)
    {
        var host = new Packages(Decoder);
        var report = await host.Service(exists: path => path != tool).InstallAsync();
        Assert.Equal(state, report.State);
        Assert.DoesNotContain(host.Calls, p => p.FileName == Elevate);
    }

    [Fact]
    public async Task UnavailableLegacyEncoderDoesNotBlockOtherMediaComponents()
    {
        const string legacy = "gstreamer1.0-vaapi";
        var host = new Packages(legacy, Decoder);
        host.Unavailable.Add(legacy);
        var report = await host.Service().InstallAsync();
        Assert.Equal(DependencyState.Ready, report.State);
        Assert.True(report.Changed);
        Assert.Empty(report.Unavailable);
        var install = Assert.Single(host.Calls, p => p.FileName == Elevate);
        Assert.DoesNotContain(legacy, install.ArgumentList);
        Assert.Contains(Decoder, install.ArgumentList);
    }

    private static async Task<(int Code, string Output, string Error)> ReadOnly(ProcessStartInfo command)
    {
        // Explicit allowlist. No test may launch polkit or an actual apt transaction.
        if (command.FileName != Query && command.FileName != Policy &&
            !(command.FileName == "/usr/bin/apt-get" && command.ArgumentList[0] == "--simulate"))
            throw new InvalidOperationException("Only read-only package queries are allowed.");
        using var process = Process.Start(command) ?? throw new InvalidOperationException("Probe failed.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, await output, await error);
    }

    [LinuxFact]
    public async Task NativeAptAcceptsTheInstallationArgumentsInSimulationMode()
    {
        if (!File.Exists("/usr/bin/apt-get") || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        // Include the actual Ubuntu session plan as well as two preinstalled packages
        // so the simulation also runs on a fully provisioned runner.
        var service = new LinuxDependencies(true, "ubuntu:GNOME", path => path == Elevate || File.Exists(path), ReadOnly);
        var plan = await service.CheckAsync();
        Assert.Empty(plan.Unavailable);
        var host = new Packages([.. plan.Missing, Decoder, "gstreamer1.0-pipewire"]);
        await host.Service().InstallAsync();
        var args = Assert.Single(host.Calls, p => p.FileName == Elevate).ArgumentList;
        Assert.Equal("/usr/bin/apt-get", args[1]);
        var simulation = new ProcessStartInfo("/usr/bin/apt-get")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        simulation.ArgumentList.Add("--simulate");
        foreach (var arg in args.Skip(2)) simulation.ArgumentList.Add(arg);
        var (code, _, error) = await ReadOnly(simulation);
        Assert.True(code == 0, error);
    }

    [LinuxFact]
    public async Task ReadOnlyProbeParsesNativeUbuntuPackageMetadata()
    {
        if (!File.Exists(Query) || !File.Exists(Policy)) return;
        var commands = new List<string>();
        Task<(int, string, string)> Probe(ProcessStartInfo command)
        {
            commands.Add(command.FileName);
            return ReadOnly(command);
        }

        var service = new LinuxDependencies(true, "ubuntu:GNOME", File.Exists, Probe);
        var report = await service.CheckAsync();
        Assert.Contains(Query, commands);
        Assert.True(report.State is DependencyState.Ready or DependencyState.Missing or
            DependencyState.Unavailable or DependencyState.NoAgent, report.State.ToString());
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
        {
            // The Linux workflow explicitly installs this decoder and PipeWire source.
            Assert.DoesNotContain(Decoder, report.Missing.Concat(report.Unavailable));
            Assert.DoesNotContain("gstreamer1.0-pipewire", report.Missing.Concat(report.Unavailable));
        }
    }
}
