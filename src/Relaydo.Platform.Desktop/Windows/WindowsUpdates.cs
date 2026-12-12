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

public sealed record WindowsUpdate(string Version, Uri DownloadUri, long Size, string Digest);

public sealed class WindowsUpdates
{
    private const string Repository = "VladislavKresov/Relaydo";
    private const long MaxPackageSize = 256 * 1024 * 1024;
    private readonly HttpClient http;
    private readonly (Version Core, int Stage, int Number) currentVersion;
    public string CurrentVersion { get; }

    public WindowsUpdates(HttpClient http, Version currentVersion) : this(http, currentVersion.ToString(3)) { }

    public WindowsUpdates(HttpClient http, string currentVersion)
    {
        this.http = http;
        CurrentVersion = currentVersion.Split('+', 2)[0];
        if (!TryParseVersion(CurrentVersion, out this.currentVersion))
            throw new ArgumentException("Unsupported Relaydo version.", nameof(currentVersion));
    }

    private static bool TryParseVersion(string version, out (Version Core, int Stage, int Number) result)
    {
        result = default;
        var parts = version.Split('-', 2);
        if (!Version.TryParse(parts[0], out var core) || core.Build < 0 ||
            core.Revision >= 0 || core.ToString() != parts[0])
            return false;

        if (parts.Length == 1)
        {
            result = (core, 3, 0);
            return true;
        }

        var suffix = parts[1].Split('.', 2);
        var stage = suffix[0] switch { "alpha" => 0, "beta" => 1, "rc" => 2, _ => -1 };
        if (stage < 0 || suffix.Length != 2 || !int.TryParse(suffix[1], out var number) ||
            number < 0 || number.ToString(System.Globalization.CultureInfo.InvariantCulture) != suffix[1])
            return false;

        result = (core, stage, number);
        return true;
    }

    public Task<WindowsUpdate?> CheckAsync(CancellationToken cancellationToken) =>
        CheckAsync(includePrereleases: false, cancellationToken);

    public async Task<WindowsUpdate?> CheckAsync(bool includePrereleases, CancellationToken cancellationToken)
    {
        WindowsUpdate? best = null;
        var bestVersion = currentVersion;
        const int pageSize = 100;
        for (var page = 1; ; page++)
        {
            var endpoint = includePrereleases ? $"releases?per_page={pageSize}&page={page}" : "releases/latest";
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/{endpoint}");
            request.Headers.UserAgent.ParseAdd($"Relaydo/{CurrentVersion}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && !includePrereleases)
                return null;

            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!includePrereleases)
            {
                Consider(json.RootElement);
                return best;
            }

            foreach (var release in json.RootElement.EnumerateArray())
                Consider(release);
            if (json.RootElement.GetArrayLength() < pageSize)
                return best;
        }

        void Consider(JsonElement release)
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean())
                return;
            var tag = release.GetProperty("tag_name").GetString();
            if (tag is null || !tag.StartsWith('v') || !TryParseVersion(tag[1..], out var version) ||
                (!includePrereleases && (version.Stage != 3 ||
                    (release.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean()))) ||
                version.CompareTo(bestVersion) <= 0)
                return;

            var package = ReadPackage(release, tag);
            if (package is null)
            {
                if (!includePrereleases)
                    throw new InvalidDataException("The release does not contain a Windows x64 package.");
                return;
            }

            best = package;
            bestVersion = version;
        }
    }

    private static WindowsUpdate? ReadPackage(JsonElement release, string tag)
    {
        var version = tag[1..];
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

        return null;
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
