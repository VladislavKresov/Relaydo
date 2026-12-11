using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Relaydo.Platform;

namespace Relaydo.Platform.Desktop.MacOS;

/// <summary>
/// Secrets as generic passwords in the user's login keychain (service "Relaydo", account = key name).
/// Uses the SecKeychain* C API: deprecated by Apple in favour of SecItem*, but still supported, and it needs
/// no CoreFoundation dictionaries. Replace with SecItem* if Apple removes it.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class KeychainKeyStore : IKeyStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;

    private static readonly byte[] Service = Encoding.UTF8.GetBytes("Relaydo");
    private readonly object _gate = new();

    public string Name => "macOS Keychain";
    public bool IsProtected => true;

    public byte[]? Load(string key)
    {
        var account = Encoding.UTF8.GetBytes(KeyNames.Validate(key));
        lock (_gate)
        {
            int status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account,
                out uint length, out IntPtr data, out IntPtr item);
            if (status == ErrSecItemNotFound)
            {
                return null;
            }
            Check(status, "find");
            try
            {
                var value = new byte[length];
                Marshal.Copy(data, value, 0, (int)length);
                return value;
            }
            finally
            {
                SecKeychainItemFreeContent(IntPtr.Zero, data);
                Release(item);
            }
        }
    }

    public void Save(string key, byte[] value)
    {
        var account = Encoding.UTF8.GetBytes(KeyNames.Validate(key));
        lock (_gate)
        {
            int status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account,
                out _, out IntPtr data, out IntPtr item);
            if (status == ErrSecSuccess)
            {
                try
                {
                    SecKeychainItemFreeContent(IntPtr.Zero, data);
                    Check(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)value.Length, value), "modify");
                }
                finally
                {
                    Release(item);
                }
                return;
            }
            if (status != ErrSecItemNotFound)
            {
                Check(status, "find");
            }
            Check(SecKeychainAddGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account,
                (uint)value.Length, value, out IntPtr added), "add");
            Release(added);
        }
    }

    public void Delete(string key)
    {
        var account = Encoding.UTF8.GetBytes(KeyNames.Validate(key));
        lock (_gate)
        {
            int status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account,
                out _, out IntPtr data, out IntPtr item);
            if (status == ErrSecItemNotFound)
            {
                return;
            }
            Check(status, "find");
            try
            {
                SecKeychainItemFreeContent(IntPtr.Zero, data);
                Check(SecKeychainItemDelete(item), "delete");
            }
            finally
            {
                Release(item);
            }
        }
    }

    private static void Check(int status, string operation)
    {
        if (status != ErrSecSuccess)
        {
            throw new InvalidOperationException($"Keychain {operation} failed: OSStatus {status}");
        }
    }

    private static void Release(IntPtr cf)
    {
        if (cf != IntPtr.Zero)
        {
            CFRelease(cf);
        }
    }

    [LibraryImport(Security)]
    private static partial int SecKeychainFindGenericPassword(IntPtr keychainOrArray, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, out uint passwordLength, out IntPtr passwordData, out IntPtr itemRef);

    [LibraryImport(Security)]
    private static partial int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, uint passwordLength, byte[] passwordData, out IntPtr itemRef);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemModifyAttributesAndData(IntPtr itemRef, IntPtr attrList, uint length, byte[] data);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemDelete(IntPtr itemRef);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(IntPtr cf);
}
