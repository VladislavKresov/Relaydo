using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal sealed record Tools(Uri Endpoint, string[] Allowed);

internal sealed class Workspace(string root, HttpClient ollama)
{
    public const string Auto = "Авто";
    public const string NoSkill = "Без навыка";
    public const string NoTool = "Выключено";
    private readonly string skills = Path.Combine(root, "skills");
    private readonly string config = Path.Combine(root, "mcp.json");

    public void Prepare()
    {
        Directory.CreateDirectory(skills);
        var example = Path.Combine(root, "mcp.example.json");
        if (!File.Exists(example))
            File.WriteAllText(example, """{"url":"http://127.0.0.1:8080/mcp","tools":["get_weather"]}""");
        var help = Path.Combine(root, "README.txt");
        if (!File.Exists(help))
            File.WriteAllText(help, """
                Навыки — создайте skills/Название/SKILL.md. Это инструкции для модели.
                Их содержимое может попасть в ответ. Не храните здесь пароли и ключи.
                MCP — скопируйте mcp.example.json в mcp.json. Укажите адрес своего локального
                сервера Streamable HTTP и разрешённые имена инструментов. Каждый вызов
                подтверждается на этом ПК. Результат может увидеть собеседник и участники чата.
                Нажмите «Обновить» в чате. Для отключения MCP удалите mcp.json.
                """);
    }

    private static bool Plain(string path) => !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static string Read(string path)
    {
        if (!Plain(path)) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 16384) throw new InvalidDataException();
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    private Dictionary<string,string> Skills()
    {
        var result = new Dictionary<string,string>();
        if (Directory.Exists(skills) && Plain(skills))
        {
            foreach (var dir in Directory.EnumerateDirectories(skills).Take(256))
            {
                var name = Path.GetFileName(dir);
                var path = Path.Combine(dir, "SKILL.md");
                if (name != NoSkill && name.Length <= 64 && !name.Any(char.IsControl) &&
                    Plain(dir) && File.Exists(path) && Plain(path)) result.Add(name, path);
                if (result.Count == 64) break;
            }
        }
        return result;
    }

    public string Instruction(string name)
    {
        if (name == NoSkill) return "";
        var text = Read(Skills()[name]).ReplaceLineEndings("\n").Trim();
        if (text.StartsWith("---\n", StringComparison.Ordinal) && text.IndexOf("\n---\n", 4, StringComparison.Ordinal) is int end && end >= 0)
            text = text[(end + 5)..].Trim();
        if (text.Length == 0) throw new InvalidDataException();
        return "\n\n" + text;
    }

    public Tools? ReadTools()
    {
        if (!File.Exists(config)) return null;
        using var doc = JsonDocument.Parse(Read(config), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var uri = new Uri(doc.RootElement.GetProperty("url").GetString()!, UriKind.Absolute);
        if (uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.UserInfo != "" ||
            uri.Query != "" || uri.Fragment != "" || uri.AbsoluteUri.Length > 180) throw new InvalidDataException();
        var names = doc.RootElement.GetProperty("tools").EnumerateArray().Select(v => v.GetString()!).Distinct().ToArray();
        if (names.Length is < 1 or > 32 || names.Any(n => !Regex.IsMatch(n, @"\A[a-zA-Z0-9_.-]{1,64}\z")))
            throw new InvalidDataException();
        return new Tools(uri, names);
    }

    public async Task<string[]> Models(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        using var tags = JsonDocument.Parse(await ollama.GetStringAsync("tags", deadline.Token));
        return tags.RootElement.GetProperty("models").EnumerateArray()
            .Where(m => !m.TryGetProperty("remote_host", out _) && !m.TryGetProperty("remote_model", out _))
            .OrderBy(m => m.GetProperty("size").GetInt64())
            .Select(m => m.GetProperty("name").GetString()!)
            .Where(s => s != Auto && s.Length is > 0 and <= 128 && !s.Any(char.IsControl) && !s.Contains("cloud", StringComparison.OrdinalIgnoreCase))
            .Take(64).ToArray();
    }

    public async Task<JsonObject> Choices(CancellationToken token)
    {
        var warnings = new List<string>();
        string[] models = [], skills = [], names = [];
        try { models = await Models(token); }
        catch (Exception) { warnings.Add("Запустите Ollama и нажмите «Обновить»."); }
        if (models.Length == 0 && warnings.Count == 0) warnings.Add("Установите локальную модель Ollama.");
        try { skills = Skills().Keys.Order().ToArray(); }
        catch (Exception) { warnings.Add("Проверьте папку skills."); }
        try { names = ReadTools()?.Allowed ?? []; }
        catch (Exception) { warnings.Add("Проверьте mcp.json на хосте."); }
        static JsonArray Items(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
        return new JsonObject {
            ["model"] = Items(models.Length == 0 ? [Auto] : models),
            ["skill"] = Items(skills.Prepend(NoSkill)), ["tool"] = Items(names.Prepend(NoTool)),
            ["_status"] = string.Join(" ", warnings)
        };
    }
}
