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

var workspace = new Workspace(Environment.GetEnvironmentVariable("RELAYDO_WORKSPACE") ??
    Path.Combine(args[0], "ollama-workspace"), client);
try { workspace.Prepare(); } catch (IOException) { } catch (UnauthorizedAccessException) { }

var service = new ActionService("local.ollama");
var layout = JsonNode.Parse("""
{
  "version": 1, "dynamicChoices": true,
  "children": [
    {"type":"row","children":[
      {"type":"field","bind":"model","label":"Модель"},
      {"type":"field","bind":"agent","label":"Ассистент"}
    ]},
    {"type":"row","children":[
      {"type":"field","bind":"skill","label":"Навык"},
      {"type":"field","bind":"tool","label":"MCP · один вызов"}
    ]}
  ],
  "chat":{"bind":"prompt","placeholder":"Спросите о чём угодно…"},
  "submit":"Отправить"
}
""")!.AsObject();
var choices = new JsonObject
{
    ["model"] = new JsonArray(Workspace.Auto),
    ["skill"] = new JsonArray(Workspace.NoSkill), ["tool"] = new JsonArray(Workspace.NoTool),
    ["agent"] = new JsonArray("Универсальный", "Программист", "Редактор")
};
service.AddStream("chat", "Ollama", new JsonObject
{
    ["model"] = Workspace.Auto, ["skill"] = Workspace.NoSkill, ["tool"] = Workspace.NoTool, ["agent"] = "Универсальный", ["prompt"] = ""
}, async (call, emit, cancellation) =>
{
    string error = "Не удалось получить модели. Проверьте Ollama на хосте и обновите список.";
    try
    {
        var models = await workspace.Models(cancellation);
        var input = call.Input;
        var model = input.GetProperty("model").GetString();
        if (model == Workspace.Auto) model = models.FirstOrDefault();
        var prompt = input.GetProperty("prompt").GetString();
        if (model == null || !models.Contains(model) || string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException();
        error = "Проверьте выбранный навык на хосте и обновите параметры.";
        string instruction = input.GetProperty("agent").GetString() switch
        {
            "Программист" => "Ты помощник разработчика. Давай точные примеры кода и объясняй решения.",
            "Редактор" => "Ты литературный редактор. Сохраняй смысл и стиль автора.",
            "Универсальный" => "Отвечай по существу на языке пользователя.",
            _ => throw new ArgumentException()
        };
        instruction += workspace.Instruction(input.GetProperty("skill").GetString()!);
        var selected = input.GetProperty("tool").GetString()!;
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
        if (selected != Workspace.NoTool)
        {
            error = "Проверьте MCP-сервер, список разрешённых инструментов и поддержку tools у модели.";
            await using var tools = new ToolSession(workspace, selected, call.Caller);
            var plan = body.DeepClone().AsObject();
            plan["tools"] = await tools.Describe(ct);
            plan["stream"] = false;
            using var draft = await client.PostAsync("chat", new StringContent(plan.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            draft.EnsureSuccessStatusCode();
            using var answer = JsonDocument.Parse(await draft.Content.ReadAsStringAsync(ct),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var reply = answer.RootElement.GetProperty("message");
            if (!reply.TryGetProperty("tool_calls", out var calls) || calls.GetArrayLength() == 0)
            {
                await EmitText(reply.GetProperty("content").GetString()!, emit);
                return;
            }
            if (calls.GetArrayLength() != 1) throw new InvalidDataException();
            await emit(JsonValue.Create($"MCP · {selected} — ожидается подтверждение на ПК…\n\n"));
            var result = await tools.Invoke(calls[0], ct);
            if (result == null)
            {
                error = "Вызов инструмента не разрешён.";
                throw new InvalidOperationException();
            }
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = reply.GetProperty("content").GetString(),
                ["tool_calls"] = JsonNode.Parse(calls.GetRawText()) });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_name"] = selected, ["content"] = result });
            await emit(JsonValue.Create("Вызов выполнен.\n\n"));
        }
        error = "Ollama не завершила ответ. Проверьте модель и доступную память на ПК.";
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
                await EmitText(buffer.ToString(), emit);
                buffer.Clear();
                last = Environment.TickCount64;
            }
            if (done) return;
        }
        throw new EndOfStreamException();
    }
    catch (Exception) when (!cancellation.IsCancellationRequested)
    {
        await emit(JsonValue.Create(error));
        throw;
    }
}, choices: choices, ui: layout);
service.SetChoicesProvider("chat", workspace.Choices);
await service.RunAsync(args[0], 48723);

static async Task EmitText(string text, Func<JsonNode?, ValueTask> emit)
{
    while (text.Length > 0)
    {
        int n = Math.Min(1024, text.Length);
        if (char.IsHighSurrogate(text[n - 1])) n--;
        if (n == 0) throw new InvalidDataException();
        await emit(JsonValue.Create(text[..n]));
        text = text[n..];
    }
}
