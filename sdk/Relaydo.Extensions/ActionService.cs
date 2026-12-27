using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Relaydo.Extensions;

public sealed record Invocation(string RequestId, string Caller, JsonElement Input);

/// Hosts an independent loopback service. Each action accepts and returns a JSON value.
public sealed class ActionService
{
    private readonly string id;
    private readonly Dictionary<string, Func<Invocation, CancellationToken, Task<JsonNode?>>> handlers = new();
    private readonly JsonArray actions = [];
    private readonly Dictionary<string, StreamHandler> streamHandlers = new();

    private readonly Dictionary<string, Func<CancellationToken, Task<JsonObject>>> providers = new();

    // Fetch volatile choices without changing the manifest or its permission identity.
    public void SetChoicesProvider(string name, Func<CancellationToken, Task<JsonObject>> provider)
    {
        if (!streamHandlers.ContainsKey($"{id}.{name}")) throw new ArgumentException(nameof(name));
        providers.Add($"{id}.{name}", provider);
    }

    public void AddStream(string name, string title, JsonNode? example, StreamHandler handler, bool events = false, JsonObject? choices = null, JsonObject? ui = null)
    {
        Add(name, title, example, (_, _) => throw new InvalidOperationException(), choices, ui);
        streamHandlers.Add($"{id}.{name}", handler);
        actions[actions.Count - 1]!["mode"] = events ? "events" : "stream";
    }

    public ActionService(string id)
    {
        if (id.Length > 64 || !Regex.IsMatch(id, @"\A[a-z][a-z0-9_-]{0,30}(?:\.[a-z][a-z0-9_-]{0,30})*\z"))
            throw new ArgumentException("Expected a lowercase dotted plugin ID.", nameof(id));
        this.id = id;
    }

    public void Add(string name, string title, JsonNode? example, Func<Invocation, CancellationToken, Task<JsonNode?>> handler, JsonObject? choices = null, JsonObject? ui = null)
    {
        if (!Regex.IsMatch(name, @"\A[a-z][a-z0-9_-]{0,30}\z") || title.Length is < 1 or > 100 ||
            title.Any(char.IsControl) || Encoding.UTF8.GetByteCount(example?.ToJsonString() ?? "null") > 1024 || actions.Count >= 64)
            throw new ArgumentException("Invalid action descriptor.");
        if (ui != null && Encoding.UTF8.GetByteCount(ui.ToJsonString()) > 8192)
            throw new ArgumentException("Layout exceeds 8 KiB.", nameof(ui));
        handlers.Add($"{id}.{name}", handler);
        var action = new JsonObject { ["id"] = name, ["title"] = title, ["example"] = example?.DeepClone() };
        if (choices != null) action["choices"] = choices.DeepClone();
        if (ui != null) action["ui"] = ui.DeepClone();
        actions.Add(action);
    }

    private static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Extension directories must not be links.");
    }

    private static void WritePrivate(string path, byte[] bytes, bool replace)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options)) stream.Write(bytes);
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }

    private static X509Certificate2 Certificate(string file)
    {
        if (!File.Exists(file))
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Relaydo local action", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
            WritePrivate(file, cert.Export(X509ContentType.Pfx), false);
        }
        return X509CertificateLoader.LoadPkcs12FromFile(file, null);
    }

    public async Task RunAsync(string profile, int port, CancellationToken cancellation = default)
    {
        if (actions.Count == 0 || port is < 1024 or > 65535) throw new InvalidOperationException("Check actions and port.");
        string directory = Path.Combine(profile, "extensions");
        string state = Path.Combine(profile, "extension-state");
        PrivateDirectory(directory);
        PrivateDirectory(state);
        string secretFile = Path.Combine(state, id + ".key");
        if (!File.Exists(secretFile)) WritePrivate(secretFile, RandomNumberGenerator.GetBytes(32), false);
        var secret = File.ReadAllBytes(secretFile);
        if (secret.Length != 32) throw new InvalidDataException("Invalid local key.");
        string token = Convert.ToHexStringLower(secret);
        byte[] authorization = Encoding.ASCII.GetBytes("Bearer " + token);
        using var certificate = Certificate(Path.Combine(state, id + ".pfx"));
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port, listener => listener.UseHttps(certificate));
            options.Limits.MaxRequestBodySize = 256 * 1024;
            options.Limits.MaxConcurrentConnections = 16;
        });
        builder.Services.AddRoutingCore();
        await using var app = builder.Build();
        using var streams = new Streams();
        app.MapPost("/relaydo/v1/invoke", async (HttpContext http) =>
        {
            byte[] supplied = Encoding.ASCII.GetBytes(http.Request.Headers.Authorization.ToString());
            if (!CryptographicOperations.FixedTimeEquals(authorization, supplied))
                return Results.Unauthorized();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var body = await JsonDocument.ParseAsync(http.Request.Body,
                    new JsonDocumentOptions { AllowDuplicateProperties = false }, timeout.Token);
                var root = body.RootElement;
                if (root.GetProperty("api").GetInt32() != 1 ||
                    !handlers.TryGetValue(root.GetProperty("action").GetString()!, out var handler))
                    return Results.BadRequest();
                var call = new Invocation(root.GetProperty("requestId").GetString()!,
                    root.GetProperty("caller").GetString()!, root.GetProperty("input"));
                var name = root.GetProperty("action").GetString()!;
                var output = providers.TryGetValue(name, out var options) &&
                    call.Input.TryGetProperty("op", out var op) && op.GetString() == "choices"
                    ? await options(timeout.Token)
                    : streamHandlers.TryGetValue(name, out var stream)
                    ? await streams.Handle(name, call, stream, timeout.Token)
                    : await handler(call, timeout.Token);
                string json = output?.ToJsonString() ?? "null";
                return Encoding.UTF8.GetByteCount(json) <= 65536
                    ? Results.Text(json, "application/json") : Results.StatusCode(413);
            }
            catch (Exception) { return Results.StatusCode(500); }
        });
        var manifest = new JsonObject
        {
            ["api"] = 1, ["id"] = id, ["port"] = port,
            ["certificateSha256"] = certificate.GetCertHashString(HashAlgorithmName.SHA256),
            ["token"] = token, ["actions"] = actions.DeepClone()
        };
        var bytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        if (bytes.Length > 65536) throw new InvalidDataException("Manifest exceeds 64 KiB.");
        await app.StartAsync(cancellation);
        try
        {
            WritePrivate(Path.Combine(directory, id + ".json"), bytes, true);
            await Task.Delay(Timeout.Infinite, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { await app.StopAsync(); }
    }
}
