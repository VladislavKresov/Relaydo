using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Relaydo.Platform.Desktop.Linux;

/// Registers the portable app in the user's XDG directories without invoking a shell.
[SupportedOSPlatform("linux")]
public static class LinuxShortcut
{
    const string Icon = "Icon=Relaydo";
    const string WindowClass = "StartupWMClass=Relaydo";
    const string Digest = "X-Relaydo-IconSHA256=";
    const string Marker = "X-Relaydo-Shortcut=true";
    const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                 UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    const UnixFileMode Launcher = Readable | UnixFileMode.UserExecute |
                                 UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static string? DesktopLauncher()
    {
        // Read XDG_DESKTOP_DIR through .NET, including localized user-dirs.dirs
        // and XDG_CONFIG_HOME paths with spaces. Never source a shell file.
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolderOption.DoNotVerify);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(desktop) || Path.TrimEndingDirectorySeparator(Path.GetFullPath(desktop)) == home)
            return null;
        return Path.Combine(desktop, "Relaydo.desktop");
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

    private static string Command(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException();
        return "Exec=" + Quote(executable);
    }

    private static bool TryReadLauncher(string path, out string[]? lines)
    {
        lines = null;
        var file = new FileInfo(path);
        if (file.LinkTarget != null || Directory.Exists(path)) return false;
        if (!file.Exists) return true;
        if (file.Length is 0 or > 32768) return false;
        lines = File.ReadAllLines(path);
        return lines.FirstOrDefault() == "[Desktop Entry]" && lines.Contains(Marker) &&
               lines.Contains("Name=Relaydo") && lines.Contains("Type=Application") &&
               !lines.Skip(1).Any(line => line.StartsWith('[')) &&
               lines.Count(line => line.StartsWith("Exec=", StringComparison.Ordinal)) == 1;
    }

    private static bool Targets(string[] lines, string command) =>
        lines.Any(line => line == command || line.StartsWith(command + " --data-dir \"", StringComparison.Ordinal));

    private static void WriteFile(string path, byte[] bytes, UnixFileMode permissions, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes);
            File.SetUnixFileMode(tmp, permissions);
            File.Move(tmp, path, overwrite);
        }
        finally { File.Delete(tmp); }
    }

    private static string[] Entry(string command) =>
        ["[Desktop Entry]", "Type=Application", "Name=Relaydo", "Terminal=false", command,
         Icon, WindowClass, "Categories=Network;", Marker];

    private static string[] Upgrade(string[] lines)
    {
        if (lines.Contains(Icon) && lines.Contains(WindowClass)) return lines;
        return [.. lines.Where(line => !line.StartsWith("Icon=", StringComparison.Ordinal) &&
            !line.StartsWith("StartupWMClass=", StringComparison.Ordinal)), Icon, WindowClass];
    }

    private static void WriteLauncher(string path, string[]? previous, string[] lines, UnixFileMode mode)
    {
        // Leave unchanged launchers (including GNOME's launch trust metadata) in place.
        if (previous != null && previous.SequenceEqual(lines)) return;
        WriteFile(path, Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"), mode, previous != null);
    }

    private static string Fingerprint(byte[] bytes) => Digest + Convert.ToHexString(SHA256.HashData(bytes));

    private static bool Register(string command, Stream icon, bool requested, bool ownsShortcut = false)
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data))
            data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var application = Path.Combine(data, "applications", "Relaydo.desktop");
        if (!TryReadLauncher(application, out var previous)) return false;
        // A USB copy cannot take over an installed app. An existing desktop shortcut
        // does take precedence over a temporary, hidden registration from a USB drive.
        bool keepCommand = previous != null && Targets(previous, command);
        if (!requested && previous != null && !keepCommand &&
            !(ownsShortcut && previous.Contains("NoDisplay=true"))) return false;

        var theme = Path.Combine(data, "icons", "hicolor");
        var png = new FileInfo(Path.Combine(theme, "256x256", "apps", "Relaydo.png"));
        if (png.LinkTarget != null || Directory.Exists(png.FullName)) return false;
        using var buffer = new MemoryStream();
        icon.CopyTo(buffer);
        var image = buffer.ToArray();
        if (image.Length is 0 or > 1024 * 1024) throw new InvalidDataException("Invalid Relaydo icon size.");
        byte[]? oldImage = null;
        if (png.Exists)
        {
            if (png.Length is 0 or > 1024 * 1024) return false;
            oldImage = File.ReadAllBytes(png.FullName);
        }
        if (oldImage == null || !image.AsSpan().SequenceEqual(oldImage))
        {
            // The desktop file records the last installed image. Never replace a custom icon.
            if (oldImage != null && (previous == null || !previous.Contains(Fingerprint(oldImage)))) return false;
            WriteFile(png.FullName, image, Readable, oldImage != null);
            Directory.SetLastWriteTimeUtc(theme, DateTime.UtcNow);
        }

        // A direct launch needs a WM_CLASS mapping, but should not add a visible menu item.
        string[] lines = requested ? Entry(command)
            : keepCommand ? Upgrade(previous!) : [.. Entry(command), "NoDisplay=true"];
        lines = [.. lines.Where(line => !line.StartsWith(Digest, StringComparison.Ordinal)), Fingerprint(image)];
        WriteLauncher(application, previous, lines, Readable);
        return true;
    }

    /// Called only on startup with the default profile. Never create a Desktop shortcut here.
    public static void EnsureRegistered(string executable, Stream icon)
    {
        var command = Command(executable);
        var path = DesktopLauncher();
        if (path == null || !TryReadLauncher(path, out var lines) || lines == null || !Targets(lines, command))
        {
            Register(command, icon, requested: false);
            return;
        }

        // Upgrade the old absolute icon path once. Keep the original Exec, including --data-dir.
        if (Register(command, icon, requested: false, ownsShortcut: true))
            WriteLauncher(path, lines, Upgrade(lines), File.GetUnixFileMode(path) & Launcher);
    }

    /// Explicit user action. A moved executable or a different profile may now replace our launcher.
    public static string Install(string executable, string? profile, Stream icon)
    {
        var command = Command(executable);
        if (profile != null) command += " --data-dir " + Quote(Path.GetFullPath(profile));
        var launcher = DesktopLauncher() ?? throw new DirectoryNotFoundException();
        if (!TryReadLauncher(launcher, out var previous)) throw new IOException("Relaydo.desktop");
        if (!Register(command, icon, requested: true)) throw new IOException("XDG Relaydo registration conflict.");
        WriteLauncher(launcher, previous, Entry(command), Launcher);
        return launcher;
    }
}
