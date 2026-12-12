using System;
using System.IO;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Relaydo.Platform;

namespace Relaydo.Android;

/// <summary>
/// Secrets encrypted with an AES-256-GCM key that never leaves the Android Keystore (hardware-backed where
/// available) and stored as files in app-private storage: [12-byte IV][ciphertext + 16-byte tag].
/// </summary>
public sealed class AndroidKeyStoreKeyStore : IKeyStore
{
    private const string Provider = "AndroidKeyStore";
    private const string Alias = "relaydo-master-v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvLength = 12;
    private const int TagBits = 128;

    private readonly string _directory;
    private readonly object _gate = new();

    public AndroidKeyStoreKeyStore(string directory) => _directory = directory;

    public string Name => "Android Keystore";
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
            if (blob.Length <= IvLength)
            {
                return null;
            }
            var cipher = Cipher.GetInstance(Transformation) ?? throw new InvalidOperationException("No AES/GCM cipher");
            cipher.Init(CipherMode.DecryptMode, MasterKey(), new GCMParameterSpec(TagBits, blob, 0, IvLength));
            try
            {
                return cipher.DoFinal(blob, IvLength, blob.Length - IvLength);
            }
            catch (AEADBadTagException)
            {
                // The Keystore key was replaced (app data restored onto another device): unreadable for good.
                return null;
            }
        }
    }

    public void Save(string key, byte[] value)
    {
        var path = PathOf(key);
        lock (_gate)
        {
            var cipher = Cipher.GetInstance(Transformation) ?? throw new InvalidOperationException("No AES/GCM cipher");
            cipher.Init(CipherMode.EncryptMode, MasterKey()); // the Keystore picks a random IV
            var iv = cipher.GetIV() ?? throw new InvalidOperationException("Cipher returned no IV");
            var sealedData = cipher.DoFinal(value) ?? throw new InvalidOperationException("Encryption returned nothing");
            var blob = new byte[iv.Length + sealedData.Length];
            iv.CopyTo(blob, 0);
            sealedData.CopyTo(blob, iv.Length);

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

    private static IKey MasterKey()
    {
        var store = Java.Security.KeyStore.GetInstance(Provider) ?? throw new InvalidOperationException("No AndroidKeyStore");
        store.Load(null);
        if (!store.ContainsAlias(Alias))
        {
            var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)
                ?? throw new InvalidOperationException("No AES key generator");
            var spec = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
                .SetKeySize(256)
                .Build();
            generator.Init(spec);
            generator.GenerateKey();
        }
        return store.GetKey(Alias, null) ?? throw new InvalidOperationException("Keystore key missing");
    }

    private string PathOf(string key)
    {
        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                throw new ArgumentException($"Invalid key name: '{key}'", nameof(key));
            }
        }
        return Path.Combine(_directory, key + ".aes");
    }
}
