using System.Security.Cryptography;
using Relaydo.Platform.Desktop;

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
if (args is ["keygen", var path])
{
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    using var output = new StreamWriter(new FileStream(path, options));
    output.Write(key.ExportPkcs8PrivateKeyPem());
    Console.WriteLine(Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())));
}
else if (args is ["pack", var keyPath, var id, var version, var runtime, var source, var destination])
{
    key.ImportFromPem(File.ReadAllText(keyPath));
    Console.WriteLine(SignedPackage.Pack(id, version, runtime, source, destination, key));
}
else
{
    Console.Error.WriteLine("keygen PRIVATE.pem | pack PRIVATE.pem ID VERSION RID EXECUTABLE OUTPUT.relaydo");
    return 1;
}
return 0;
