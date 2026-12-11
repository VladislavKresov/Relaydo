using System;
using Foundation;
using Relaydo.Platform;
using Security;

namespace Relaydo.iOS;

/// <summary>
/// Secrets as generic passwords in the app's keychain (service "Relaydo", account = key name),
/// readable after the first unlock, never synced to iCloud or restored onto another device.
/// </summary>
public sealed class KeychainKeyStore : IKeyStore
{
    private const string Service = "Relaydo";
    private readonly object _gate = new();

    public string Name => "iOS Keychain";
    public bool IsProtected => true;

    public byte[]? Load(string key)
    {
        lock (_gate)
        {
            var match = SecKeyChain.QueryAsRecord(Query(key), out var status);
            if (status == SecStatusCode.ItemNotFound)
            {
                return null;
            }
            Check(status, "query");
            return match?.ValueData?.ToArray();
        }
    }

    public void Save(string key, byte[] value)
    {
        lock (_gate)
        {
            var removed = SecKeyChain.Remove(Query(key));
            if (removed != SecStatusCode.Success && removed != SecStatusCode.ItemNotFound)
            {
                Check(removed, "remove");
            }
            var record = new SecRecord(SecKind.GenericPassword)
            {
                Service = Service,
                Account = Validate(key),
                ValueData = NSData.FromArray(value),
                Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
                Synchronizable = false,
            };
            Check(SecKeyChain.Add(record), "add");
        }
    }

    public void Delete(string key)
    {
        lock (_gate)
        {
            var status = SecKeyChain.Remove(Query(key));
            if (status != SecStatusCode.Success && status != SecStatusCode.ItemNotFound)
            {
                Check(status, "remove");
            }
        }
    }

    private static SecRecord Query(string key) =>
        new(SecKind.GenericPassword) { Service = Service, Account = Validate(key) };

    private static string Validate(string key)
    {
        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                throw new ArgumentException($"Invalid key name: '{key}'", nameof(key));
            }
        }
        return key;
    }

    private static void Check(SecStatusCode status, string operation)
    {
        if (status != SecStatusCode.Success)
        {
            throw new InvalidOperationException($"Keychain {operation} failed: {status}");
        }
    }
}
