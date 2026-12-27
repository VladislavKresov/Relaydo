using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class ToolSession(Workspace workspace, string selected, string caller) : IAsyncDisposable
{
    private static readonly SemaphoreSlim Dialog = new(1, 1);
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(20) };
    private McpClient? client;
    private Uri? endpoint;

    public async Task<JsonArray> Describe(CancellationToken token)
    {
        var config = workspace.ReadTools() ?? throw new InvalidOperationException();
        if (!config.Allowed.Contains(selected)) throw new InvalidOperationException();
        endpoint = config.Endpoint;
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false, MaxReconnectionAttempts = 0
        }, http);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        client = await McpClient.CreateAsync(transport, cancellationToken: limit.Token);
        var tools = await client.ListToolsAsync(cancellationToken: limit.Token);
        var tool = tools.Single(t => t.Name == selected).ProtocolTool;
        var function = new JsonObject {
            ["name"] = selected, ["description"] = tool.Description ?? selected,
            ["parameters"] = JsonNode.Parse(tool.InputSchema.GetRawText())
        };
        if (function.ToJsonString().Length > 16384) throw new InvalidDataException();
        return new JsonArray(new JsonObject { ["type"] = "function", ["function"] = function });
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxTimeoutW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int Ask(IntPtr owner, string text, string caption, uint flags, ushort language, uint milliseconds);

    private bool Approve(string json)
    {
        // Fail closed on timeout, cancellation, unavailable desktop or unsupported platform.
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || !Dialog.Wait(0)) return false;
        try
        {
            string body = $"Инструмент: {selected}\nСервер: {endpoint}\nУстройство: {caller}\n\nАргументы:\n{json}\n\n" +
                "Результат получит модель, и он может попасть в ответ участникам чата. Разрешить один вызов?";
            const uint yesNoWarningDefaultNoForeground = 0x4 | 0x30 | 0x100 | 0x10000;
            return Ask(IntPtr.Zero, body, "Relaydo · Запрос MCP", yesNoWarningDefaultNoForeground, 0, 60000) == 6;
        }
        finally { Dialog.Release(); }
    }

    public async Task<string?> Invoke(JsonElement call, CancellationToken token)
    {
        var function = call.GetProperty("function");
        if (client == null || function.GetProperty("name").GetString() != selected) throw new InvalidDataException();
        var args = function.GetProperty("arguments").EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        var json = JsonSerializer.Serialize(args);
        if (json.Length > 1200) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        if (!Approve(json)) return null;
        token.ThrowIfCancellationRequested();
        var config = workspace.ReadTools();
        if (config == null || config.Endpoint != endpoint || !config.Allowed.Contains(selected)) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await client.CallToolAsync(selected, args, cancellationToken: limit.Token);
        if (result.IsError == true) throw new InvalidDataException();
        string text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        if (text.Length == 0 && result.StructuredContent is { } data) text = data.GetRawText();
        if (text.Length is 0 or > 12000) throw new InvalidDataException();
        return text;
    }

    public async ValueTask DisposeAsync()
    {
        try { if (client != null) await client.DisposeAsync(); }
        finally { http.Dispose(); }
    }
}
