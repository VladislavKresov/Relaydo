using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Relaydo.Platform.Desktop;

public sealed partial record SignedPackage(string Id, Version Version, string Runtime, string Publisher, string Digest)
{
    private const int MaxSize = 192 * 1024 * 1024;
    private const int HeaderSize = 1024;

    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{0,30}(?:\.[a-z][a-z0-9_-]{0,30})*\z")]
    private static partial Regex PluginId();

    internal static void Validate(string id, string version, string runtime)
    {
        if (id.Length > 64 || !PluginId().IsMatch(id) ||
            !System.Version.TryParse(version, out var release) || release.Build < 0 ||
            release.Revision >= 0 || release.ToString() != version ||
            runtime is not ("win-x64" or "win-arm64" or "linux-x64" or "linux-arm64" or "osx-x64" or "osx-arm64"))
            throw new InvalidDataException("Invalid package identity, version or runtime.");
    }

    private static string Fingerprint(ECDsa key) => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    public static string Pack(string id, string version, string runtime, string source, string destination, ECDsa key)
    {
        Validate(id, version, runtime);
        using var binary = File.OpenRead(source);
        if (binary.Length is < 1 or > MaxSize || key.KeySize != 256) throw new InvalidDataException();
        string digest = Convert.ToHexString(SHA256.HashData(binary));
        string statement = $"relaydo-1\n{id}\n{version}\n{runtime}\n{digest}";
        string signature = Convert.ToBase64String(key.SignData(Encoding.ASCII.GetBytes(statement), HashAlgorithmName.SHA256));
        string header = $"{statement}\n{Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}\n{signature}";
        using var output = new FileStream(destination, FileMode.CreateNew);
        output.Write(Encoding.ASCII.GetBytes(header.PadRight(HeaderSize)));
        binary.Position = 0;
        binary.CopyTo(output);
        return Fingerprint(key);
    }

    public static SignedPackage Verify(Stream package)
    {
        if (package.Length <= HeaderSize || package.Length > HeaderSize + MaxSize) throw new InvalidDataException();
        package.Position = 0;
        var header = new byte[HeaderSize];
        package.ReadExactly(header);
        var parts = Encoding.ASCII.GetString(header).TrimEnd(' ').Split('\n');
        if (parts.Length != 7 || parts[0] != "relaydo-1") throw new InvalidDataException();
        Validate(parts[1], parts[2], parts[3]);
        using var key = ECDsa.Create();
        var publicKey = Convert.FromBase64String(parts[5]);
        key.ImportSubjectPublicKeyInfo(publicKey, out int used);
        if (used != publicKey.Length || key.KeySize != 256 ||
            !key.VerifyData(Encoding.ASCII.GetBytes(string.Join("\n", parts, 0, 5)), Convert.FromBase64String(parts[6]), HashAlgorithmName.SHA256) ||
            !parts[4].Equals(Convert.ToHexString(SHA256.HashData(package)), StringComparison.Ordinal))
            throw new InvalidDataException("Invalid publisher signature or payload.");
        package.Position = HeaderSize;
        return new SignedPackage(parts[1], System.Version.Parse(parts[2]), parts[3], Fingerprint(key), parts[4]);
    }
}
