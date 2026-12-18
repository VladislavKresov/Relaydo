using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop;

public static partial class DesktopExtensions
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{0,30}(?:\.[a-z][a-z0-9_-]{0,30})*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    public static IExtensionAction[] Load(string dataDirectory, Action<string> rejected)
    {
        string directory = Path.Combine(dataDirectory, "extensions");
        if (!Directory.Exists(directory)) return [];
        var candidates = new List<(string Id, string File, LocalAction[] Actions)>();
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            foreach (string file in Directory.EnumerateFiles(directory, "*.json").Take(65))
            {
                try
                {
                    var actions = Parse(file);
                    candidates.Add((actions[0].Plugin, Path.GetFileName(file), actions));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
                    InvalidDataException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
                {
                    rejected(Path.GetFileName(file));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            rejected("extensions");
            return [];
        }

        if (candidates.Sum(c => c.Actions.Length) > 64)
        {
            rejected("extensions (>64)");
            return [];
        }

        var result = new List<IExtensionAction>();
        foreach (var group in candidates.GroupBy(c => c.Id))
        {
            if (group.Count() == 1) result.AddRange(group.Single().Actions);
            else foreach (var candidate in group) rejected(candidate.File);
        }
        return result.ToArray();
    }

    internal static IExtensionAction[] ParseManaged(string manifest, string id)
    {
        var actions = Parse(manifest);
        if (actions[0].Plugin != id) throw new InvalidDataException();
        return actions;
    }

    private static LocalAction[] Parse(string file)
    {
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var stream = File.OpenRead(file);
        if (stream.Length is < 2 or > 65536) throw new InvalidDataException();
        byte[] manifest = new byte[stream.Length];
        stream.ReadExactly(manifest);
        using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = document.RootElement;
        string Read(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.GetString() is string text ? text : throw new InvalidDataException();
        string plugin = Read(root, "id");
        string pin = Read(root, "certificateSha256");
        string token = Read(root, "token");
        if (!root.TryGetProperty("api", out var api) || api.GetInt32() != 1 ||
            !root.TryGetProperty("port", out var portValue) || !portValue.TryGetInt32(out int port) || port is < 1024 or > 65535 ||
            plugin.Length > 64 || !Identifier().IsMatch(plugin) ||
            pin.Length != 64 || !pin.All(Uri.IsHexDigit) || token.Length != 64 || !token.All(Uri.IsHexDigit) ||
            !root.TryGetProperty("actions", out var actions) || actions.GetArrayLength() is < 1 or > 64)
            throw new InvalidDataException();

        var names = new HashSet<string>();
        var revision = Convert.ToHexStringLower(SHA256.HashData(manifest));
        var result = new List<LocalAction>();
        foreach (var item in actions.EnumerateArray())
        {
            string name = Read(item, "id");
            string title = Read(item, "title");
            string example = item.TryGetProperty("example", out var input) ? input.GetRawText() : "{}";
            if (!Identifier().IsMatch(name) || name.Contains('.') || !names.Add(name) ||
                title.Length is < 1 or > 100 || title.Any(char.IsControl) || Encoding.UTF8.GetByteCount(example) > 1024)
                throw new InvalidDataException();
            string mode = item.TryGetProperty("mode", out var kind) ? kind.GetString() ?? "" : "call";
            string choices = item.TryGetProperty("choices", out var options) ? options.GetRawText() : "{}";
            if (mode is not ("call" or "stream" or "events") || Encoding.UTF8.GetByteCount(choices) > 1024)
                throw new InvalidDataException();
            string ui = item.TryGetProperty("ui", out var layout) ? layout.GetRawText() : "{}";
            if (Encoding.UTF8.GetByteCount(ui) > 8192) throw new InvalidDataException();
            var descriptor = new ExtensionAction($"{plugin}.{name}", title, revision, example, mode, choices, ui, false);
            result.Add(new LocalAction(plugin, descriptor, port, pin, token));
        }
        return result.ToArray();
    }

    private sealed class LocalAction(string plugin, ExtensionAction descriptor, int port, string pin, string token) : IExtensionAction
    {
        public string Plugin => plugin;
        public ExtensionAction Descriptor => descriptor;

        public async Task<string> InvokeAsync(string caller, string input, CancellationToken cancellation)
        {
            // The manifest pins a local service, including self-signed certificates.
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                MaxResponseHeadersLength = 16,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        certificate != null && pin.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase)
                }
            };
            using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 65536 };
            var body = new JsonObject
            {
                ["api"] = 1,
                ["requestId"] = Guid.NewGuid().ToString("N"),
                ["caller"] = caller,
                ["action"] = descriptor.Id,
                ["input"] = JsonNode.Parse(input, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{port}/relaydo/v1/invoke");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, cancellation).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new InvalidDataException();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
    }
}
