using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Relaydo.Extensions;

public delegate Task StreamHandler(Invocation call, Func<JsonNode?, ValueTask> emit, CancellationToken cancellation);

/// Each stream has one authorized consumer and a bounded queue. Polling renews its lease.
internal sealed class Streams : IDisposable
{
    private sealed class Job(string owner, string action, CancellationToken shutdown)
    {
        public readonly string Owner = owner;
        public readonly string Action = action;
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        public readonly Channel<string> Frames = Channel.CreateBounded<string>(16);
        public long LastPoll = Environment.TickCount64;
        public volatile string State = "running";
    }

    private readonly ConcurrentDictionary<string, Job> jobs = new();
    private readonly SemaphoreSlim capacity = new(8);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Timer timer;

    public Streams()
    {
        timer = new Timer(_ =>
        {
            foreach (var (id, job) in jobs)
                if (Environment.TickCount64 - Volatile.Read(ref job.LastPoll) > 45000)
                    Remove(id);
        }, null, 5000, 5000);
    }

    private void Remove(string id)
    {
        if (jobs.TryRemove(id, out var job))
        {
            job.Stop.Cancel();
            job.Stop.Dispose();
        }
    }

    private async Task Produce(Job job, Invocation call, StreamHandler handler, CancellationToken token)
    {
        ValueTask Emit(JsonNode? value)
        {
            var json = value?.ToJsonString() ?? "null";
            if (Encoding.UTF8.GetByteCount(json) > 8192) throw new InvalidDataException("Stream frame too large.");
            return job.Frames.Writer.WriteAsync(json, token);
        }

        try
        {
            await handler(call, Emit, token);
            job.State = "complete";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { job.State = "cancelled"; }
        catch (Exception) { job.State = "failed"; }
        finally
        {
            job.Frames.Writer.TryComplete();
            capacity.Release();
        }
    }

    public async Task<JsonNode?> Handle(string action, Invocation call, StreamHandler handler, CancellationToken cancellation)
    {
        var request = call.Input;
        var operation = request.GetProperty("op").GetString();
        if (operation == "cancelAll")
        {
            foreach (var (id, job) in jobs)
                if (job.Owner == call.Caller && job.Action == action) Remove(id);
            return new JsonObject { ["state"] = "cancelled" };
        }
        if (operation == "start")
        {
            var input = request.GetProperty("input").Clone();
            if (jobs.Count >= 32 || !capacity.Wait(0)) throw new InvalidOperationException("Stream capacity exceeded.");
            var id = Guid.NewGuid().ToString("N");
            var job = new Job(call.Caller, action, shutdown.Token);
            var token = job.Stop.Token;
            jobs[id] = job;
            _ = Task.Run(() => Produce(job, call with { Input = input }, handler, token));
            return new JsonObject { ["job"] = id };
        }

        var key = request.GetProperty("job").GetString()!;
        if (!jobs.TryGetValue(key, out var current) || current.Owner != call.Caller || current.Action != action)
            throw new InvalidOperationException("Unknown job.");
        if (operation == "cancel")
        {
            Remove(key);
            return new JsonObject { ["state"] = "cancelled" };
        }
        if (operation != "poll") throw new InvalidDataException("Unknown stream operation.");
        Volatile.Write(ref current.LastPoll, Environment.TickCount64);
        using var interval = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        interval.CancelAfter(350);
        var frames = new JsonArray();
        var reader = current.Frames.Reader;
        try { await reader.WaitToReadAsync(interval.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        while (frames.Count < 4 && reader.TryRead(out var frame)) frames.Add(JsonNode.Parse(frame));
        var state = reader.Completion.IsCompleted ? current.State : "running";
        if (state != "running") Remove(key);
        return new JsonObject { ["state"] = state, ["frames"] = frames };
    }

    public void Dispose()
    {
        timer.Dispose();
        shutdown.Cancel();
        foreach (var id in jobs.Keys) Remove(id);
        shutdown.Dispose();
    }
}
