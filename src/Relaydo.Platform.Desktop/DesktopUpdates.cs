using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop;

public abstract record DesktopUpdate(string Version, Uri DownloadUri, long Size, string Digest);

/// <summary>Shared release selection and integrity checks for portable desktop builds.</summary>
public abstract class DesktopUpdates<TUpdate> where TUpdate : DesktopUpdate
{
    private const string Repository = "VladislavKresov/Relaydo";
    protected const long MaxPackageSize = 256 * 1024 * 1024;
    private readonly HttpClient http;
    private readonly (Version Core, int Stage, int Number) currentVersion;
    public string CurrentVersion { get; }

    protected abstract string AssetSuffix { get; }
    protected virtual string TagPrefix => "v";
    protected abstract TUpdate CreateUpdate(string version, Uri url, long size, string digest);
    protected abstract Task ExtractAsync(Stream archive, string version, FileStream target, CancellationToken token);

    protected DesktopUpdates(HttpClient http, string currentVersion)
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

    public Task<TUpdate?> CheckAsync(CancellationToken cancellationToken) =>
        CheckAsync(includePrereleases: false, cancellationToken);

    public async Task<TUpdate?> CheckAsync(bool includePrereleases, CancellationToken cancellationToken)
    {
        TUpdate? best = null;
        var bestVersion = currentVersion;
        var useLatest = !includePrereleases && TagPrefix == "v";
        bool preferred = false;
        const int pageSize = 100;
        for (var page = 1; ; page++)
        {
            var endpoint = useLatest ? "releases/latest" : $"releases?per_page={pageSize}&page={page}";
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/{endpoint}");
            request.Headers.UserAgent.ParseAdd($"Relaydo/{CurrentVersion}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && useLatest)
                return null;

            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (useLatest)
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
            if (tag is null) return;
            // Linux releases used the Windows v* tag before acquiring their own channel.
            var primary = tag.StartsWith(TagPrefix, StringComparison.Ordinal);
            if (!primary && !tag.StartsWith('v')) return;
            var text = tag[(primary ? TagPrefix.Length : 1)..];
            if (!TryParseVersion(text, out var version) ||
                (!includePrereleases && (version.Stage != 3 ||
                    (release.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean()))) ||
                version.CompareTo(currentVersion) <= 0 || version.CompareTo(bestVersion) < 0 ||
                (version == bestVersion && (preferred || !primary)))
                return;

            var package = ReadPackage(release, tag, text);
            if (package is null)
            {
                if (useLatest)
                    throw new InvalidDataException($"The release does not contain a {AssetSuffix} package.");
                return;
            }

            preferred = primary;
            best = package;
            bestVersion = version;
        }
    }

    private string AssetName(string version) => $"Relaydo-{version}-{AssetSuffix}";
    private string DownloadUrl(string tag, string version) =>
        $"https://github.com/{Repository}/releases/download/{tag}/{AssetName(version)}";

    private TUpdate? ReadPackage(JsonElement release, string tag, string version)
    {
        var assetName = AssetName(version);
        var expectedUrl = DownloadUrl(tag, version);
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != assetName)
                continue;

            var size = asset.GetProperty("size").GetInt64();
            var digest = asset.GetProperty("digest").GetString();
            if (asset.GetProperty("browser_download_url").GetString() != expectedUrl ||
                (asset.TryGetProperty("state", out var state) && state.GetString() != "uploaded") ||
                size <= 0 || size > MaxPackageSize ||
                digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid Relaydo release asset metadata.");

            return CreateUpdate(version, new Uri(expectedUrl), size, digest[7..]);
        }

        return null;
    }

    public async Task InstallAsync(TUpdate update, string executable, CancellationToken cancellationToken)
    {
        if (!TryParseVersion(update.Version, out var version) || version.CompareTo(currentVersion) <= 0 ||
            (update.DownloadUri.OriginalString != DownloadUrl(TagPrefix + update.Version, update.Version) &&
             update.DownloadUri.OriginalString != DownloadUrl("v" + update.Version, update.Version)) ||
            update.Size <= 0 || update.Size > MaxPackageSize || update.Digest.Length != 64 || !update.Digest.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid Relaydo update.");

        executable = Path.GetFullPath(executable);
        if ((File.GetAttributes(executable) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Expected a regular executable.");

        // Keep the verified package open until extraction. Only the staged executable
        // lives beside the running application, so replacement stays on one volume.
        var package = Path.Combine(Path.GetTempPath(), $"relaydo-{Guid.NewGuid():N}.download");
        await using var archive = new FileStream(package, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await DownloadAsync(update, archive, cancellationToken).ConfigureAwait(false);
        archive.Position = 0;
        var replacement = $"{executable}.{Guid.NewGuid():N}.pending";
        try
        {
            await using (var target = new FileStream(replacement, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous))
            {
                await ExtractAsync(archive, update.Version, target, cancellationToken).ConfigureAwait(false);
                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                target.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows())
                File.Replace(replacement, executable, destinationBackupFileName: null);
            else
                File.Move(replacement, executable, overwrite: true);
        }
        finally
        {
            TryDelete(replacement);
        }
    }

    private async Task DownloadAsync(TUpdate update, FileStream target, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(update.DownloadUri, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await CopyExactAsync(source, target, update.Size, cancellationToken).ConfigureAwait(false);
        target.Position = 0;
        var actual = await SHA256.HashDataAsync(target, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(update.Digest)))
            throw new InvalidDataException("The downloaded package failed SHA-256 verification.");
    }

    protected static async Task CopyExactAsync(Stream source, Stream target, long expected, CancellationToken cancellationToken)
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
