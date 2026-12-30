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
public sealed class LinuxShortcutTests
{
    [LinuxFact]
    public void UsesXdgDesktopAndNeverOverwritesAnUnrelatedLauncher()
    {
        var originalDesktop = Environment.GetEnvironmentVariable("XDG_DESKTOP_DIR");
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        var originalConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var originalData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = Directory.CreateTempSubdirectory("relaydo-xdg-");
        try
        {
            var home = root.CreateSubdirectory("Тестовый пользователь").FullName;
            var config = root.CreateSubdirectory("Своя конфигурация").FullName;
            var data = root.CreateSubdirectory("Общие данные").FullName;
            var desktop = Path.Combine(home, "Рабочий стол");
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_DESKTOP_DIR", null);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
            File.WriteAllText(Path.Combine(config, "user-dirs.dirs"), "XDG_DESKTOP_DIR=\"$HOME/Рабочий стол\"\n");

            var executable = Path.Combine(home, "Моя программа");
            var profile = Path.Combine(home, "Профиль 50%");
            File.WriteAllText(executable, "never executed");
            byte[] image = [137, 80, 78, 71];
            var launcher = LinuxShortcut.Install(executable, profile, new MemoryStream(image));
            Assert.Equal(Path.Combine(desktop, "Relaydo.desktop"), launcher);
            Assert.False(File.Exists(Path.Combine(home, "Desktop", "Relaydo.desktop")));
            var icon = Path.Combine(data, "relaydo", "icons", "relaydo.png");
            Assert.Equal(image, File.ReadAllBytes(icon));
            var lines = File.ReadAllLines(launcher);
            Assert.Equal("[Desktop Entry]", lines[0]);
            Assert.Contains("Type=Application", lines);
            Assert.Contains("Name=Relaydo", lines);
            Assert.Contains("Terminal=false", lines);
            Assert.Contains($"Exec=\"{executable}\" --data-dir \"{home}/Профиль 50%%\"", lines);
            Assert.Contains("Icon=" + icon, lines);
            Assert.Contains("X-Relaydo-Shortcut=true", lines);
            Assert.True(File.GetUnixFileMode(launcher).HasFlag(UnixFileMode.UserExecute));

            // Only a Relaydo-owned launcher may be refreshed.
            LinuxShortcut.Install(executable, null, new MemoryStream(image));
            Assert.Contains($"Exec=\"{executable}\"", File.ReadAllLines(launcher));
            const string other = "[Desktop Entry]\nName=Other application\n";
            File.WriteAllText(launcher, other);
            Assert.Throws<IOException>(() => LinuxShortcut.Install(executable, null, Stream.Null));
            Assert.Equal(other, File.ReadAllText(launcher));
            Environment.SetEnvironmentVariable("XDG_DESKTOP_DIR", home + "/");
            Assert.Throws<DirectoryNotFoundException>(() => LinuxShortcut.Install(executable, null, Stream.Null));
            Assert.False(File.Exists(Path.Combine(home, "Relaydo.desktop")));
            Assert.Equal(image, File.ReadAllBytes(icon));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DESKTOP_DIR", originalDesktop);
            Environment.SetEnvironmentVariable("HOME", originalHome);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalConfig);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", originalData);
            root.Delete(recursive: true);
        }
    }
}
