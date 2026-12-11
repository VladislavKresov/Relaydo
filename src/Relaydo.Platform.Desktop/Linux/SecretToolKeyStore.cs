using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using Relaydo.Platform;

namespace Relaydo.Platform.Desktop.Linux;

/// <summary>
/// Secrets in the freedesktop Secret Service (GNOME Keyring, KWallet, KeePassXC) through the <c>secret-tool</c> CLI.
/// The secret travels over stdin/stdout only, never on the command line. Values are base64 because
/// secret-tool handles text.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class SecretToolKeyStore : IKeyStore
{
    private const string Attribute = "relaydo-key";
    private readonly object _gate = new();

    public string Name => "Secret Service (secret-tool)";
    public bool IsProtected => true;

    /// <summary>True when secret-tool is on PATH and a D-Bus session is present.</summary>
    public static bool IsAvailable()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            return false;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir, "secret-tool")))
            {
                return Probe();
            }
        }
        return false;
    }

    // A lookup of a key that doesn't exist exits with 1; any other failure (no daemon, locked collection
    // that can't be unlocked) exits differently or times out.
    private static bool Probe()
    {
        try
        {
            var (code, _, error) = Run(["lookup", Attribute, "__probe__"], stdin: null, TimeSpan.FromSeconds(5));
            return code == 0 || (code == 1 && string.IsNullOrWhiteSpace(error));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public byte[]? Load(string key)
    {
        lock (_gate)
        {
            var (code, output, error) = Run(["lookup", Attribute, KeyNames.Validate(key)], stdin: null, TimeSpan.FromSeconds(30));
            if (code == 1 && string.IsNullOrWhiteSpace(error))
            {
                return null; // not found
            }
            if (code != 0)
            {
                // Don't report "absent" on a daemon error: the caller would generate and overwrite a new secret.
                throw new InvalidOperationException($"secret-tool lookup failed with exit code {code}: {error.Trim()}");
            }
            try
            {
                return Convert.FromBase64String(output.Trim());
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    public void Save(string key, byte[] value)
    {
        lock (_gate)
        {
            var name = KeyNames.Validate(key);
            var (code, _, error) = Run(["store", $"--label=Relaydo {name}", Attribute, name], Convert.ToBase64String(value), TimeSpan.FromSeconds(30));
            if (code != 0)
            {
                throw new InvalidOperationException($"secret-tool store failed with exit code {code}: {error.Trim()}");
            }
        }
    }

    public void Delete(string key)
    {
        lock (_gate)
        {
            Run(["clear", Attribute, KeyNames.Validate(key)], stdin: null, TimeSpan.FromSeconds(30));
        }
    }

    private static (int ExitCode, string Output, string Error) Run(string[] args, string? stdin, TimeSpan timeout)
    {
        var info = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start secret-tool");
        if (stdin != null)
        {
            process.StandardInput.Write(stdin);
        }
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            return (-1, "", "timed out");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
