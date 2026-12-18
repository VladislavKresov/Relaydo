using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Relaydo.Extensions;

if (args.Length != 1) throw new ArgumentException("Supply the local Relaydo profile directory.");
using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
{
    BaseAddress = new Uri("http://127.0.0.1:11434/api/"),
    Timeout = Timeout.InfiniteTimeSpan
};

// Freeze the list for this manifest revision. Never let a peer choose an endpoint.
using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
using var tags = JsonDocument.Parse(await client.GetStringAsync("tags", startup.Token));
var models = tags.RootElement.GetProperty("models").EnumerateArray()
    .Where(m => !m.TryGetProperty("remote_host", out _) && !m.TryGetProperty("remote_model", out _))
    .OrderBy(m => m.GetProperty("size").GetInt64())
    .Select(m => m.GetProperty("name").GetString()!)
    .Where(s => s.Length is > 0 and <= 72 && !s.Contains("cloud", StringComparison.OrdinalIgnoreCase))
    .Take(10).ToArray();
if (models.Length == 0) throw new InvalidOperationException("Install a local Ollama model first.");

var service = new ActionService("local.ollama");
var layout = JsonNode.Parse("""
{
  "version": 1,
  "children": [
    {"type":"row","children":[
      {"type":"field","bind":"model","label":"Модель"},
      {"type":"field","bind":"agent","label":"Ассистент"}
    ]}
  ],
  "chat":{"bind":"prompt","placeholder":"Спросите о чём угодно…"},
  "submit":"Отправить"
}
""")!.AsObject();
var choices = new JsonObject
{
    ["model"] = new JsonArray(models.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
    ["agent"] = new JsonArray("Универсальный", "Программист", "Редактор")
};
service.AddStream("chat", "Ollama", new JsonObject
{
    ["model"] = models[0], ["agent"] = "Универсальный", ["prompt"] = ""
}, async (call, emit, cancellation) =>
{
    var input = call.Input;
    var model = input.GetProperty("model").GetString();
    var prompt = input.GetProperty("prompt").GetString();
    if (!models.Contains(model) || string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException();
    string instruction = input.GetProperty("agent").GetString() switch
    {
        "Программист" => "Ты помощник разработчика. Давай точные примеры кода и объясняй решения.",
        "Редактор" => "Ты литературный редактор. Сохраняй смысл и стиль автора.",
        "Универсальный" => "Отвечай по существу на языке пользователя.",
        _ => throw new ArgumentException()
    };
    var messages = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = instruction });
    if (input.TryGetProperty("history", out var history))
    {
        foreach (var item in history.EnumerateArray())
        {
            string role = messages.Count % 2 == 1 ? "user" : "assistant";
            if (item.GetProperty("role").GetString() != role || messages.Count > 40) throw new ArgumentException();
            messages.Add(new JsonObject { ["role"] = role, ["content"] = item.GetProperty("content").GetString() });
        }
        if (messages.Count % 2 != 1) throw new ArgumentException();
    }
    messages.Add(new JsonObject { ["role"] = "user", ["content"] = prompt });
    var body = new JsonObject { ["model"] = model, ["messages"] = messages, ["stream"] = true, ["think"] = false,
        ["options"] = new JsonObject { ["num_ctx"] = 8192, ["num_predict"] = 2048 } };
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(TimeSpan.FromMinutes(5));
    var ct = deadline.Token;
    using var request = new HttpRequestMessage(HttpMethod.Post, "chat")
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    response.EnsureSuccessStatusCode();
    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
    var buffer = new StringBuilder();
    long last = 0;
    while (await reader.ReadLineAsync(ct) is string line)
    {
        using var frame = JsonDocument.Parse(line);
        var root = frame.RootElement;
        buffer.Append(root.GetProperty("message").GetProperty("content").GetString());
        bool done = root.GetProperty("done").GetBoolean();
        if (buffer.Length > 0 && (done || buffer.Length >= 512 || Environment.TickCount64 - last >= 80))
        {
            await emit(JsonValue.Create(buffer.ToString()));
            buffer.Clear();
            last = Environment.TickCount64;
        }
        if (done) return;
    }
    throw new EndOfStreamException();
}, choices: choices, ui: layout);
await service.RunAsync(args[0], 48723);
