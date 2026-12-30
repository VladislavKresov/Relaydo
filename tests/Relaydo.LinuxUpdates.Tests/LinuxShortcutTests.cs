using System;
using System.IO;
using System.Runtime.Versioning;
using Relaydo.Platform.Desktop.Linux;
using Xunit;

namespace Relaydo.LinuxUpdates.Tests;

public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Requires Linux and Unix file permissions.";
    }
}

// Modifying the process environment must not overlap any other test.
[CollectionDefinition("XDG", DisableParallelization = true)]
public sealed class XdgCollection { }

[Collection("XDG")]
[SupportedOSPlatform("linux")]
public sealed class LinuxShortcutTests : IDisposable
{
    private readonly string? originalDesktop = Environment.GetEnvironmentVariable("XDG_DESKTOP_DIR");
    private readonly string? originalHome = Environment.GetEnvironmentVariable("HOME");
    private readonly string? originalConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    private readonly string? originalData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("relaydo-xdg-");
    private readonly string home, data, desktop, executable;
    private static readonly byte[] Image = [137, 80, 78, 71];

    public LinuxShortcutTests()
    {
        home = root.CreateSubdirectory("Тестовый пользователь").FullName;
        var config = root.CreateSubdirectory("Своя конфигурация").FullName;
        data = root.CreateSubdirectory("Общие данные").FullName;
        desktop = Path.Combine(home, "Рабочий стол");
        executable = Path.Combine(home, "Моя программа");
        File.WriteAllText(executable, "never executed");
        File.WriteAllText(Path.Combine(config, "user-dirs.dirs"), "XDG_DESKTOP_DIR=\"$HOME/Рабочий стол\"\n");
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("XDG_DESKTOP_DIR", null);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_DESKTOP_DIR", originalDesktop);
        Environment.SetEnvironmentVariable("HOME", originalHome);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalConfig);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", originalData);
        root.Delete(recursive: true);
    }

    private string Launcher => Path.Combine(desktop, "Relaydo.desktop");
    private string Application => Path.Combine(data, "applications", "Relaydo.desktop");
    private string Icon => Path.Combine(data, "icons", "hicolor", "256x256", "apps", "Relaydo.png");
    private void Start() => LinuxShortcut.EnsureRegistered(executable, new MemoryStream(Image));

    private static void CheckEntry(string path, string command)
    {
        var lines = File.ReadAllLines(path);
        Assert.Equal("[Desktop Entry]", lines[0]);
        Assert.Contains("Type=Application", lines);
        Assert.Contains("Name=Relaydo", lines);
        Assert.Contains("Terminal=false", lines);
        Assert.Contains(command, lines);
        Assert.Contains("Icon=Relaydo", lines);
        Assert.Contains("StartupWMClass=Relaydo", lines);
        Assert.Contains("X-Relaydo-Shortcut=true", lines);
    }

    [LinuxFact]
    public void FirstStartRegistersOnlyTheDockAndDoesNotRewriteUnchangedFiles()
    {
        Start();
        CheckEntry(Application, $"Exec=\"{executable}\"");
        Assert.Contains("NoDisplay=true", File.ReadAllLines(Application));
        Assert.False(File.GetUnixFileMode(Application).HasFlag(UnixFileMode.UserExecute));
        Assert.Equal(Image, File.ReadAllBytes(Icon));
        Assert.False(Directory.Exists(desktop));
        var stamp = DateTime.UnixEpoch.AddDays(10000);
        File.SetLastWriteTimeUtc(Application, stamp);
        File.SetLastWriteTimeUtc(Icon, stamp);
        Start();
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Application));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Icon));
    }

    [LinuxFact]
    public void ExplicitInstallUsesLocalizedDesktopAndRetainsProfileAcrossRestarts()
    {
        Start();
        var profile = Path.Combine(home, "Профиль 50%");
        Assert.Equal(Launcher, LinuxShortcut.Install(executable, profile, new MemoryStream(Image)));
        Assert.False(File.Exists(Path.Combine(home, "Desktop", "Relaydo.desktop")));
        Start();
        string command = $"Exec=\"{executable}\" --data-dir \"{home}/Профиль 50%%\"";
        CheckEntry(Launcher, command);
        CheckEntry(Application, command);
        Assert.DoesNotContain("NoDisplay=true", File.ReadAllLines(Application));
        Assert.True(File.GetUnixFileMode(Launcher).HasFlag(UnixFileMode.UserExecute));
        LinuxShortcut.Install(executable, null, new MemoryStream(Image));
        CheckEntry(Launcher, $"Exec=\"{executable}\"");
    }

    [LinuxFact]
    public void OldShortcutIsMigratedOnceWithoutLosingItsArgumentsOrPermissions()
    {
        Directory.CreateDirectory(desktop);
        string command = $"Exec=\"{executable}\" --data-dir \"{home}/Профиль 50%%\"";
        var oldIcon = Path.Combine(data, "relaydo", "icons", "relaydo.png");
        File.WriteAllText(Launcher, "[Desktop Entry]\nType=Application\nName=Relaydo\nTerminal=false\n" +
            command + "\nIcon=" + oldIcon + "\nCategories=Network;\nX-Relaydo-Shortcut=true\n");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(Launcher, mode);

        // A portable copy happened to start before the installed one after the upgrade.
        var usb = executable + " USB";
        File.WriteAllText(usb, "never executed");
        LinuxShortcut.EnsureRegistered(usb, new MemoryStream(Image));
        CheckEntry(Application, $"Exec=\"{usb}\"");
        Assert.Contains("Icon=" + oldIcon, File.ReadAllLines(Launcher));
        Start();
        CheckEntry(Application, $"Exec=\"{executable}\"");
        CheckEntry(Launcher, command);
        Assert.DoesNotContain("Icon=" + oldIcon, File.ReadAllLines(Launcher));
        Assert.Equal(mode, File.GetUnixFileMode(Launcher));
        var stamp = DateTime.UnixEpoch.AddDays(10000);
        File.SetLastWriteTimeUtc(Launcher, stamp);
        Start();
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Launcher));
    }

    [LinuxFact]
    public void SecondCopyCannotRedirectTheInstalledCopyWithoutExplicitInstall()
    {
        var other = executable + " USB";
        File.WriteAllText(other, "never executed");
        LinuxShortcut.Install(other, null, new MemoryStream(Image));
        var menu = File.ReadAllText(Application);
        var shortcut = File.ReadAllText(Launcher).Replace("Icon=Relaydo", "Icon=/old/icon.png");
        File.WriteAllText(Launcher, shortcut);
        Start();
        Assert.Equal(menu, File.ReadAllText(Application));
        Assert.Equal(shortcut, File.ReadAllText(Launcher));
        File.Delete(Application);
        Start();
        Assert.Equal(shortcut, File.ReadAllText(Launcher));
        LinuxShortcut.Install(executable, null, new MemoryStream(Image));
        CheckEntry(Application, $"Exec=\"{executable}\"");
        CheckEntry(Launcher, $"Exec=\"{executable}\"");
    }

    [LinuxFact]
    public void ForeignLaunchersAndSymbolicLinksAreLeftIntact()
    {
        const string other = "[Desktop Entry]\nName=Other application\n";
        Directory.CreateDirectory(desktop);
        File.WriteAllText(Launcher, other);
        Start();
        Assert.Throws<IOException>(() => LinuxShortcut.Install(executable, null, Stream.Null));
        Assert.Equal(other, File.ReadAllText(Launcher));
        File.Delete(Launcher);
        File.CreateSymbolicLink(Launcher, Application);
        Start();
        Assert.Throws<IOException>(() => LinuxShortcut.Install(executable, null, Stream.Null));
        Assert.Equal(Application, File.ResolveLinkTarget(Launcher, false)?.FullName);
        File.WriteAllText(Application, other);
        Start();
        Assert.Equal(other, File.ReadAllText(Application));
    }

    [LinuxFact]
    public void OnlyThePreviouslyInstalledIconMayBeRefreshed()
    {
        Start();
        byte[] replacement = [137, 80, 78, 71, 1];
        LinuxShortcut.EnsureRegistered(executable, new MemoryStream(replacement));
        Assert.Equal(replacement, File.ReadAllBytes(Icon));
        File.WriteAllText(Icon, "user override");
        Start();
        Assert.Equal("user override", File.ReadAllText(Icon));
        File.Delete(Icon);
        File.CreateSymbolicLink(Icon, executable);
        Start();
        Assert.Equal(executable, File.ResolveLinkTarget(Icon, false)?.FullName);
        Assert.Equal("never executed", File.ReadAllText(executable));
    }

    [LinuxFact]
    public void DisabledDesktopDoesNotPreventDockRegistrationWithDefaultDataHome()
    {
        Environment.SetEnvironmentVariable("XDG_DESKTOP_DIR", home + "/");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", "relative");
        Start();
        CheckEntry(Path.Combine(home, ".local", "share", "applications", "Relaydo.desktop"), $"Exec=\"{executable}\"");
        Assert.Throws<DirectoryNotFoundException>(() => LinuxShortcut.Install(executable, null, Stream.Null));
        Assert.False(File.Exists(Path.Combine(home, "Relaydo.desktop")));
    }
}
