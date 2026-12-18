using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop;

/// A feed may advertise a new version, but cannot confer trust or change the publisher.
public static class PluginCatalog
{
    private const string Repository = "VladislavKresov/Relaydo";
    private const string Downloads = "https://github.com/" + Repository + "/releases/download/";
    private static readonly HttpClient Github = new() { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 1024 * 1024 };

    public static string Publisher(string id) => id switch
    {
        "local.ollama" => "1722F32336AEA8CCD704F11F148917B18C283C00FE8FD568985CA088C457B9B9",
        _ => throw new InvalidDataException("Неизвестный издатель плагина.")
    };

    public static FeedItem[] Bundled() => RuntimeInformation.RuntimeIdentifier == "win-x64"
        ? [new("local.ollama", new Version(1, 0, 1), "win-x64", new Uri(Downloads + "v0.3.0-alpha.5/OllamaChat.relaydo"))]
        : [];

    private static bool Approved(FeedItem item) =>
        item.Download.AbsoluteUri.StartsWith(Downloads, StringComparison.Ordinal) &&
        Bundled().Any(b => b.Id == item.Id && b.Runtime == item.Runtime && b.Version <= item.Version);

    public static FeedItem[] Select(FeedItem[] remote) =>
        Bundled().Concat(remote.Where(Approved)).GroupBy(p => p.Id)
            .Select(g => g.MaxBy(p => p.Version)!).ToArray();

    public static async Task<FeedItem[]> RefreshAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases?per_page=30");
        request.Headers.UserAgent.ParseAdd("Relaydo-Plugins/1");
        using var response = await Github.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var releases = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean()) continue;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != "plugins.json" ||
                    asset.GetProperty("state").GetString() != "uploaded") continue;
                var url = asset.GetProperty("browser_download_url").GetString();
                if (url != null && url.StartsWith(Downloads, StringComparison.Ordinal))
                    return Select(await PackageFeed.FetchAsync(url).ConfigureAwait(false));
            }
        }
        return Bundled();
    }

    public static async Task InstallAsync(PackageManager manager, FeedItem item)
    {
        if (!Approved(item)) throw new InvalidDataException("Пакет отсутствует в доверенном каталоге.");
        var publisher = Publisher(item.Id);
        var entry = await PackageFeed.DownloadPackageAsync(item, manager.Catalog, publisher).ConfigureAwait(false);
        manager.Install(entry, publisher);
    }
}
