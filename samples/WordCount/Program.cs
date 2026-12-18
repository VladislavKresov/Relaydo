using Relaydo.Extensions;
using System.Text.Json.Nodes;

if (args.Length != 1) throw new ArgumentException("Supply the local Relaydo profile directory.");
var service = new ActionService("example.text");
service.Add("count", "Count words", new JsonObject { ["text"] = "Hello Relaydo" }, (call, cancellation) =>
{
    string text = call.Input.GetProperty("text").GetString() ?? "";
    int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    return Task.FromResult<JsonNode?>(new JsonObject { ["words"] = words });
}, ui: JsonNode.Parse("""
{
  "version": 1,
  "children": [
    {"type":"section","label":"Word count","children":[
      {"type":"text","text":"Words are separated by whitespace."},
      {"type":"textarea","bind":"text","label":"Your text"}
    ]}
  ],
  "submit":"Count words"
}
""")!.AsObject());
service.AddStream("progress", "Count with progress", new JsonObject
{
    ["steps"] = 15, ["pace"] = "normal", ["timestamp"] = true
}, async (call, emit, cancellation) =>
{
    int steps = Math.Clamp(call.Input.GetProperty("steps").GetInt32(), 1, 120);
    int delay = call.Input.GetProperty("pace").GetString() == "fast" ? 150 : 1000;
    for (int step = 1; step <= steps; step++)
    {
        await Task.Delay(delay, cancellation);
        var item = new JsonObject { ["step"] = step, ["total"] = steps };
        if (call.Input.GetProperty("timestamp").GetBoolean()) item["utc"] = DateTime.UtcNow.ToString("O");
        await emit(item);
    }
}, choices: new JsonObject { ["pace"] = new JsonArray("normal", "fast") });

service.AddStream("tick", "Timer tick", new JsonObject { ["seconds"] = 30 }, async (call, emit, cancellation) =>
{
    int seconds = Math.Clamp(call.Input.GetProperty("seconds").GetInt32(), 1, 3600);
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
    while (await timer.WaitForNextTickAsync(cancellation))
        await emit(new JsonObject { ["utc"] = DateTime.UtcNow.ToString("O") });
}, events: true);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
await service.RunAsync(args[0], 48721, stop.Token);
