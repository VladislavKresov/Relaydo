using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;

namespace Relaydo.Platform.Desktop.Linux;

/// Creates a per-user launcher for the current portable executable. No shell is
/// involved. Moving the executable calls for recreating the launcher.
[SupportedOSPlatform("linux")]
public static class LinuxShortcut
{
    const string Marker = "X-Relaydo-Shortcut=true";
    const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                 UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    const UnixFileMode Launcher = Readable | UnixFileMode.UserExecute |
                                 UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static string Desktop()
    {
        string? desktop = null;
        if (File.Exists("/usr/bin/xdg-user-dir"))
        {
            using var tool = Process.Start(new ProcessStartInfo("/usr/bin/xdg-user-dir", "DESKTOP")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            });
            if (tool is not null)
            {
                if (!tool.WaitForExit(3000)) tool.Kill();
                else if (tool.ExitCode == 0) desktop = tool.StandardOutput.ReadToEnd().TrimEnd('\r', '\n');
            }
        }
        if (string.IsNullOrEmpty(desktop))
            desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(desktop) || Path.TrimEndingDirectorySeparator(Path.GetFullPath(desktop)) == home)
            throw new DirectoryNotFoundException();
        return desktop;
    }

    private static string Escape(string value)
    {
        if (value.Any(char.IsControl)) throw new ArgumentException("Unsupported path");
        return value.Replace("\\", "\\\\");
    }

    // Desktop Entry Specification, Exec. Escape the quoted argument first and
    // then encode the resulting backslashes in the desktop file's string value.
    private static string Quote(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("$", "\\$").Replace("\x60", "\\\x60").Replace("%", "%%");
        return "\"" + Escape(escaped) + "\"";
    }

    private static void WriteFile(string path, Stream data, UnixFileMode permissions, bool overwrite)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { data.CopyTo(file); }
            catch { File.Delete(tmp); throw; }
        }
        try
        {
            File.SetUnixFileMode(tmp, permissions);
            File.Move(tmp, path, overwrite);
        }
        finally { File.Delete(tmp); }
    }

    public static string Install(string executable, string? profile, Stream icon)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException();
        var directory = Desktop();
        var launcher = Path.Combine(directory, "Relaydo.desktop");
        var previous = new FileInfo(launcher);
        bool update = previous.Exists;
        if (previous.LinkTarget != null || (update && (previous.Length is 0 or > 32768 ||
            !File.ReadLines(launcher).Contains(Marker, StringComparer.Ordinal))))
            throw new IOException("Relaydo.desktop");
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data))
            data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var assets = Path.Combine(data, "relaydo", "icons");
        var png = Path.Combine(assets, "relaydo.png");
        var command = Quote(executable);
        if (profile != null) command += " --data-dir " + Quote(Path.GetFullPath(profile));
        var entry = "[Desktop Entry]\nType=Application\nName=Relaydo\nTerminal=false\n" +
            "Exec=" + command + "\nIcon=" + Escape(png) + "\nCategories=Network;\n" + Marker + "\n";
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(assets);
        WriteFile(png, icon, Readable, true);
        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(entry));
        WriteFile(launcher, buffer, Launcher, update);
        return launcher;
    }
}