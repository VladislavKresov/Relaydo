using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging;
using Relaydo.Core;
using Relaydo.Platform.Desktop.Linux;
using Relaydo.Platform.Desktop.MacOS;
using Relaydo.Platform.Desktop.Windows;

namespace Relaydo.Platform.Desktop;

/// <summary>Builds <see cref="PlatformServices"/> for the current desktop OS.</summary>
public static class DesktopPlatform
{
    /// <param name="dataDirectoryOverride">Use another data directory (e.g. several instances on one machine for testing).</param>
    public static PlatformServices Create(string? dataDirectoryOverride = null)
    {
        var dataDir = dataDirectoryOverride ?? DefaultDataDirectory();
        return new PlatformServices(PlatformName(), dataDir, Environment.MachineName, CreateKeyStore(dataDir),
            Array.Empty<ILoggerProvider>())
        {
            // A test instance with its own data directory also gets its own receive folder.
            DownloadsDirectory = dataDirectoryOverride is null
                ? Path.Combine(UserDownloadsDirectory(), "Relaydo")
                : Path.Combine(dataDir, "Downloads"),
        };
    }

    /// <summary>~/Downloads, or XDG_DOWNLOAD_DIR from ~/.config/user-dirs.dirs on Linux.</summary>
    public static string UserDownloadsDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                var dirs = Path.Combine(string.IsNullOrEmpty(config) ? Path.Combine(home, ".config") : config, "user-dirs.dirs");
                if (File.Exists(dirs))
                {
                    foreach (var line in File.ReadLines(dirs))
                    {
                        if (line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal))
                        {
                            var value = line["XDG_DOWNLOAD_DIR=".Length..].Trim('"').Replace("$HOME", home);
                            if (Path.IsPathRooted(value))
                            {
                                return value;
                            }
                        }
                    }
                }
            }
            catch (IOException)
            {
            }
        }
        return Path.Combine(home, "Downloads");
    }

    public static string PlatformName() =>
        OperatingSystem.IsWindows() ? "Windows"
        : OperatingSystem.IsMacOS() ? "macOS"
        : OperatingSystem.IsLinux() ? "Linux"
        : Environment.OSVersion.Platform.ToString();

    /// <summary>
    /// Windows: %LOCALAPPDATA%\Relaydo; macOS: ~/Library/Application Support/Relaydo;
    /// Linux: $XDG_DATA_HOME/relaydo or ~/.local/share/relaydo.
    /// </summary>
    public static string DefaultDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Relaydo");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(home, "Library", "Application Support", "Relaydo");
        }
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".local", "share") : xdg, "relaydo");
    }

    private static IKeyStore CreateKeyStore(string dataDir)
    {
        var keysDir = Path.Combine(dataDir, "keys");
        if (OperatingSystem.IsWindows())
        {
            return new DpapiKeyStore(keysDir);
        }
        if (OperatingSystem.IsMacOS())
        {
            return new KeychainKeyStore();
        }
        if (OperatingSystem.IsLinux() && SecretToolKeyStore.IsAvailable())
        {
            return new SecretToolKeyStore();
        }
        // Headless Linux or no Secret Service: 0600 files. AppRuntime logs a warning.
        return new FileKeyStore(keysDir);
    }
}
