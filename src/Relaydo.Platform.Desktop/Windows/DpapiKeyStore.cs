using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Relaydo.Platform;

namespace Relaydo.Platform.Desktop.Windows;

/// <summary>
/// Secrets encrypted with DPAPI (current user scope) and stored as files.
/// Only the same Windows user on the same machine can decrypt them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiKeyStore : IKeyStore
{
    // Binds the blobs to Relaydo: another app running as the same user can't decrypt them by accident.
    private static readonly byte[] Entropy = "Relaydo.KeyStore.v1"u8.ToArray();
    private readonly string _directory;
    private readonly object _gate = new();

    public DpapiKeyStore(string directory) => _directory = directory;

    public string Name => "Windows DPAPI";
    public bool IsProtected => true;

    public byte[]? Load(string key)
    {
        var path = PathOf(key);
        lock (_gate)
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var blob = File.ReadAllBytes(path);
            try
            {
                return ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                // Written by another user or machine (copied profile): treat as absent.
                return null;
            }
        }
    }

    public void Save(string key, byte[] value)
    {
        var path = PathOf(key);
        var blob = ProtectedData.Protect(value, Entropy, DataProtectionScope.CurrentUser);
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, blob);
            File.Move(tmp, path, overwrite: true);
        }
    }

    public void Delete(string key)
    {
        var path = PathOf(key);
        lock (_gate)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private string PathOf(string key) => Path.Combine(_directory, KeyNames.Validate(key) + ".dpapi");
}
