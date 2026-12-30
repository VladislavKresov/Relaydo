using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop.Windows;

public sealed record WindowsUpdate(string Version, Uri DownloadUri, long Size, string Digest)
    : DesktopUpdate(Version, DownloadUri, Size, Digest);

public sealed class WindowsUpdates : DesktopUpdates<WindowsUpdate>
{
    public WindowsUpdates(HttpClient http, Version currentVersion) : this(http, currentVersion.ToString(3)) { }
    public WindowsUpdates(HttpClient http, string currentVersion) : base(http, currentVersion) { }

    protected override string AssetSuffix => "win-x64.zip";
    protected override WindowsUpdate CreateUpdate(string version, Uri url, long size, string digest) =>
        new(version, url, size, digest);

    protected override async Task ExtractAsync(Stream archive, string version, FileStream target, CancellationToken token)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var entry = zip.Entries.SingleOrDefault(entry => entry.FullName == "Relaydo.exe")
            ?? throw new InvalidDataException("The release package does not contain Relaydo.exe.");
        if (entry.Length <= 0 || entry.Length > MaxPackageSize)
            throw new InvalidDataException("Invalid Relaydo executable size.");

        await using var source = await entry.OpenAsync(token).ConfigureAwait(false);
        await CopyExactAsync(source, target, entry.Length, token).ConfigureAwait(false);
    }
}
