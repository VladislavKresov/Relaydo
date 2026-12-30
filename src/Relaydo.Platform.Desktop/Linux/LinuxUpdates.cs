using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop.Linux;

public sealed record LinuxUpdate(string Version, Uri DownloadUri, long Size, string Digest)
    : DesktopUpdate(Version, DownloadUri, Size, Digest);

/// <summary>Updates the portable Linux x64 executable in place, without a shell or elevated privileges.</summary>
public sealed class LinuxUpdates(HttpClient http, string currentVersion) : DesktopUpdates<LinuxUpdate>(http, currentVersion)
{
    protected override string TagPrefix => "linux-";
    protected override string AssetSuffix => "linux-x64.tar.gz";
    protected override LinuxUpdate CreateUpdate(string version, Uri url, long size, string digest) =>
        new(version, url, size, digest);

    protected override async Task ExtractAsync(Stream archive, string version, FileStream target, CancellationToken token)
    {
        var directory = $"Relaydo-{version}";
        var expected = $"{directory}/Relaydo";
        await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip, leaveOpen: true);
        var found = false;
        var remaining = MaxPackageSize;
        var count = 0;
        while (await tar.GetNextEntryAsync(copyData: false, token).ConfigureAwait(false) is { } entry)
        {
            if (++count > 128 || entry.Length < 0 || entry.Length > remaining)
                throw new InvalidDataException("Invalid Relaydo archive size.");
            remaining -= entry.Length;
            if (entry.EntryType == TarEntryType.Directory && entry.Name.TrimEnd('/') == directory)
                continue;
            // Never use a package-supplied path, link or permission bit on disk.
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !entry.Name.StartsWith(directory + "/", StringComparison.Ordinal) ||
                entry.Name.AsSpan(directory.Length + 1).ContainsAny('/', '\\'))
                throw new InvalidDataException("Invalid Relaydo archive entry.");
            if (entry.Name != expected)
                continue;
            if (found || entry.Length < 64 || entry.DataStream is not { } source)
                throw new InvalidDataException("Invalid Relaydo executable entry.");
            found = true;

            var header = new byte[64];
            await source.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!header.AsSpan().StartsWith("\u007fELF\x02\x01"u8) ||
                header[16] is not (2 or 3) || header[17] != 0 || header[18] != 62 || header[19] != 0)
                throw new InvalidDataException("Expected a Linux x64 executable.");
            await target.WriteAsync(header, token).ConfigureAwait(false);
            await CopyExactAsync(source, target, entry.Length - header.Length, token).ConfigureAwait(false);
        }

        if (!found)
            throw new InvalidDataException("The release package does not contain Relaydo.");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(target.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
