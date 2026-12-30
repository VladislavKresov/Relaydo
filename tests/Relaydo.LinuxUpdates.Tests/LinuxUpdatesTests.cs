using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Relaydo.Platform.Desktop.Linux;
using Updater = Relaydo.Platform.Desktop.Linux.LinuxUpdates;
using Xunit;

namespace Relaydo.LinuxUpdates.Tests;

public sealed class LinuxUpdatesTests
{
    private const string Version = "0.3.0-alpha.17";
    private const string Target = "Relaydo-" + Version + "/Relaydo";
    private const string Repo = "VladislavKresov/Relaydo";
    private const string Api = "https://api.github.com/repos/" + Repo + "/releases";
    private static string Name(string version) => $"Relaydo-{version}-linux-x64.tar.gz";
    private static string Url(string version) => $"https://github.com/{Repo}/releases/download/linux-{version}/{Name(version)}";

    private sealed class Handler(string releases, string url, byte[] package) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = request.RequestUri?.AbsoluteUri switch
            {
                Api + "?per_page=100&page=1" => new StringContent(releases),
                var download when download == url => new ByteArrayContent(package),
                _ => throw new InvalidOperationException("Unexpected URL.")
            };
            return Task.FromResult(response);
        }
    }

    private static string Release(string version, byte[] bytes, string? digest = null, bool draft = false) =>
        JsonSerializer.Serialize(new
        {
            tag_name = $"linux-{version}", draft, prerelease = version.Contains('-'),
            assets = new[] { new {
                name = Name(version), state = "uploaded", size = bytes.Length,
                digest = "sha256:" + (digest ?? Convert.ToHexString(SHA256.HashData(bytes))),
                browser_download_url = Url(version)
            } }
        });

    // Each package holds only an ELF header for testing and is never executed.
    private static byte[] Package(string name = Target, bool duplicate = false, bool link = false, bool wrongArch = false)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, true))
        using (var writer = new TarWriter(gzip))
        {
            var header = new byte[64];
            "\u007fELF\x02\x01"u8.CopyTo(header);
            header[16] = 3;
            header[18] = wrongArch ? (byte)183 : (byte)62;
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"Relaydo-{Version}/LICENSE"));
            for (var i = 0; i < (duplicate ? 2 : 1); ++i)
            {
                if (link)
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = "other" });
                else
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(header) });
            }
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task ChecksChannelVersionAndExactUrl()
    {
        var bytes = Package();
        var release = Release(Version, bytes);
        var legacy = release.Replace("linux-" + Version, "v" + Version);
        var json = $"[{Release("0.3.0-alpha.9", bytes)},{legacy},{release},{Release("0.4.0", bytes, draft: true)}]";
        using var client = new HttpClient(new Handler(json, Url(Version), bytes));
        var updates = new Updater(client, "0.3.0-alpha.8+commit");
        Assert.Equal(Url(Version), (await updates.CheckAsync(true, CancellationToken.None))?.DownloadUri.AbsoluteUri);
        using var fallback = new HttpClient(new Handler($"[{legacy}]", Url(Version), bytes));
        var old = await new Updater(fallback, "0.3.0-alpha.16").CheckAsync(true, CancellationToken.None);
        Assert.Equal(Url(Version).Replace("linux-" + Version, "v" + Version), old?.DownloadUri.AbsoluteUri);
        Assert.Null(await new Updater(client, Version).CheckAsync(true, CancellationToken.None));

        using var stable = new HttpClient(new Handler($"[{release}]", Url(Version), bytes));
        Assert.Null(await new Updater(stable, "0.2.0").CheckAsync(CancellationToken.None));
        foreach (var invalid in new[] { release.Replace(Url(Version), "https://example.com/plugin"), release.Replace("sha256:", "sha1:") })
        {
            using var broken = new HttpClient(new Handler($"[{invalid}]", Url(Version), bytes));
            var check = new Updater(broken, "0.2.0");
            await Assert.ThrowsAsync<InvalidDataException>(() => check.CheckAsync(true, CancellationToken.None));
        }
    }

    [Fact]
    public async Task InvalidTarLeavesOriginalAndNoStagingFiles()
    {
        foreach (var bytes in new[] { Package("../Relaydo"), Package("Relaydo-0.2.0/Relaydo"), Package(duplicate: true),
                                      Package(link: true), Package(wrongArch: true) })
            await VerifyInstall(Version, bytes, null, false);
    }

    [Fact]
    public async Task VerifiedPackageInstallsAndChangedByteFails()
    {
        var version = Version;
        var bytes = Package();
        if (Environment.GetEnvironmentVariable("RELAYDO_LINUX_PACKAGE") is { Length: > 0 } file)
        {
            var name = Path.GetFileName(file);
            version = name["Relaydo-".Length..^"-linux-x64.tar.gz".Length];
            Assert.Equal(Name(version), name);
            bytes = await File.ReadAllBytesAsync(file);
            if (File.Exists(file + ".sha256"))
                Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), File.ReadAllText(file + ".sha256").Split(' ')[0], ignoreCase: true);
        }
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        await VerifyInstall(version, bytes, digest, true);
        bytes[bytes.Length / 2] ^= 1;
        await VerifyInstall(version, bytes, digest, false);
    }

    private static async Task VerifyInstall(string version, byte[] bytes, string? digest, bool valid)
    {
        using var client = new HttpClient(new Handler($"[{Release(version, bytes, digest)}]", Url(version), bytes));
        var updates = new Updater(client, "0.0.0");
        var update = Assert.IsType<LinuxUpdate>(await updates.CheckAsync(true, CancellationToken.None));
        var dir = Directory.CreateTempSubdirectory("relaydo-update-test-");
        try
        {
            var path = Path.Combine(dir.FullName, "Relaydo");
            File.WriteAllText(path, "old");
            if (valid)
            {
                await updates.InstallAsync(update, path, CancellationToken.None);
                Assert.True(new FileInfo(path).Length >= 64);
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => updates.InstallAsync(update, path, CancellationToken.None));
                Assert.Equal("old", File.ReadAllText(path));
            }
            Assert.Single(dir.GetFileSystemInfos());
        }
        finally { dir.Delete(recursive: true); }
    }
}
