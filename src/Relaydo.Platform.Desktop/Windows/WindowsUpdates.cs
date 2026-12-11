using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop.Windows;

public sealed record WindowsUpdate(Version Version, Uri DownloadUri, long Size, string Digest);

public sealed class WindowsUpdates(HttpClient http, Version currentVersion)
{
    private const string Repository = "VladislavKresov/Relaydo";
    private const long MaxPackageSize = 256 * 1024 * 1024;

    public async Task<WindowsUpdate?> CheckAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"Relaydo/{currentVersion}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        var release = json.RootElement;
        var tag = release.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != $"v{version}")
            throw new InvalidDataException("Invalid Relaydo release version.");

        if (version <= currentVersion)
            return null;

        var assetName = $"Relaydo-{version}-win-x64.zip";
        var expectedUrl = $"https://github.com/{Repository}/releases/download/{tag}/{assetName}";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != assetName)
                continue;

            var size = asset.GetProperty("size").GetInt64();
            var digest = asset.GetProperty("digest").GetString();
            if (asset.GetProperty("browser_download_url").GetString() != expectedUrl ||
                size <= 0 || size > MaxPackageSize ||
                digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid Relaydo release asset metadata.");

            return new WindowsUpdate(version, new Uri(expectedUrl), size, digest[7..]);
        }

        throw new InvalidDataException("The release does not contain a Windows x64 package.");
    }

    public async Task InstallAsync(WindowsUpdate update, string executable, CancellationToken cancellationToken)
    {
        var staging = Directory.CreateTempSubdirectory("relaydo-update-");
        // The replacement must be on the same volume as the running executable.
        var replacement = $"{executable}.{Guid.NewGuid():N}.pending";
        try
        {
            var package = Path.Combine(staging.FullName, "update.zip");
            await DownloadAsync(update, package, cancellationToken).ConfigureAwait(false);

            using (var archive = ZipFile.OpenRead(package))
            {
                var entry = archive.Entries.SingleOrDefault(entry => entry.FullName == "Relaydo.exe")
                    ?? throw new InvalidDataException("The release package does not contain Relaydo.exe.");
                if (entry.Length <= 0 || entry.Length > MaxPackageSize)
                    throw new InvalidDataException("Invalid Relaydo executable size.");

                await using var source = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var target = new FileStream(replacement, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await CopyExactAsync(source, target, entry.Length, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Replace(replacement, executable, destinationBackupFileName: null);
        }
        finally
        {
            TryDelete(replacement);
            TryDelete(Path.Combine(staging.FullName, "update.zip"));
            try { staging.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task DownloadAsync(WindowsUpdate update, string package, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(update.DownloadUri, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(package, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await CopyExactAsync(source, target, update.Size, cancellationToken).ConfigureAwait(false);
        target.Position = 0;
        var actual = await SHA256.HashDataAsync(target, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(update.Digest)))
            throw new InvalidDataException("The downloaded package failed SHA-256 verification.");
    }

    private static async Task CopyExactAsync(Stream source, Stream target, long expected, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long received = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            received += count;
            if (received > expected)
                throw new InvalidDataException("The update exceeded its expected size.");

            await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        if (received != expected)
            throw new InvalidDataException("The update was incomplete.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
