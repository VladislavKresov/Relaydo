using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop;

public sealed record FeedItem(string Id, Version Version, string Runtime, Uri Download);

/// Feed metadata is untrusted. Only verified packages can enter the local catalog.
public static class PackageFeed
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false,
        MaxAutomaticRedirections = 4
    }) { MaxResponseContentBufferSize = 131072, Timeout = TimeSpan.FromSeconds(20) };

    private static Uri Https(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Expected an HTTPS URL.");
        return uri;
    }

    public static FeedItem[] Parse(byte[] bytes)
    {
        if (bytes.Length > 131072) throw new InvalidDataException();
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 5, AllowDuplicateProperties = false });
        var root = document.RootElement;
        var entries = root.GetProperty("packages");
        if (root.GetProperty("api").GetInt32() != 1 || entries.GetArrayLength() > 128) throw new InvalidDataException();
        var result = new List<FeedItem>();
        foreach (var item in entries.EnumerateArray())
        {
            var runtime = item.GetProperty("runtime").GetString();
            if (runtime != RuntimeInformation.RuntimeIdentifier) continue;
            var id = item.GetProperty("id").GetString() ?? "";
            var version = item.GetProperty("version").GetString() ?? "";
            SignedPackage.Validate(id, version, runtime);
            var url = Https(item.GetProperty("url").GetString() ?? "");
            result.Add(new FeedItem(id, Version.Parse(version), runtime, url));
        }
        return result.ToArray();
    }

    public static async Task<FeedItem[]> FetchAsync(string address)
    {
        var bytes = await Client.GetByteArrayAsync(Https(address)).ConfigureAwait(false);
        return Parse(bytes);
    }

    public static Task DownloadAsync(FeedItem item, string catalog) => DownloadPackageAsync(item, catalog, null);

    internal static async Task<PackageEntry> DownloadPackageAsync(FeedItem item, string catalog, string? publisher)
    {
        const int maxSize = 192 * 1024 * 1024 + 1024;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var response = await Client.GetAsync(Https(item.Download.AbsoluteUri),
            HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxSize) throw new InvalidDataException("Package too large.");
        Directory.CreateDirectory(catalog);
        if (File.GetAttributes(catalog).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected link.");
        var temp = Path.Combine(catalog, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            string target;
            SignedPackage package;
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    if (file.Length + count > maxSize) throw new InvalidDataException("Package too large.");
                    await file.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                }
                package = SignedPackage.Verify(file);
                if (publisher != null && package.Publisher != publisher)
                    throw new InvalidDataException("Ключ издателя плагина не совпадает с доверенным.");
                if (package.Id != item.Id || package.Version != item.Version || package.Runtime != item.Runtime)
                    throw new InvalidDataException("Downloaded package differs from the catalog.");
                target = Path.Combine(catalog, $"{package.Digest}-{package.Publisher[..16]}-{package.Version}.relaydo");
            }
            File.Move(temp, target, true);
            return new PackageEntry(package, target, false);
        }
        finally { File.Delete(temp); }
    }
}
