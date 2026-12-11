using System;

namespace Relaydo.Platform.Desktop;

internal static class KeyNames
{
    /// <summary>Key names become file names and command-line arguments: allow only [A-Za-z0-9._-].</summary>
    public static string Validate(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key name is empty", nameof(key));
        }
        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                throw new ArgumentException($"Invalid key name: '{key}'", nameof(key));
            }
        }
        return key;
    }
}
