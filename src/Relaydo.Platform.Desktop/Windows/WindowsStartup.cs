using System;
using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Relaydo.Platform.Desktop.Windows;

[SupportedOSPlatform("windows")]
public static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Relaydo";

    public static void SetEnabled(string executable, bool enabled)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.Contains('"'))
            throw new ArgumentException("Expected a fully qualified executable path.", nameof(executable));

        if (enabled)
        {
            var command = $"\"{executable}\" --startup";
            if (command.Length > 260)
                throw new InvalidOperationException("The startup command exceeds the Windows Run limit.");

            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (!string.Equals(key.GetValue(ValueName) as string, command, StringComparison.Ordinal))
                key.SetValue(ValueName, command, RegistryValueKind.String);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
