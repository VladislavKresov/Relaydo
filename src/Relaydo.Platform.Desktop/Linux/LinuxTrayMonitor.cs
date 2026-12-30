using System;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace Relaydo.Platform.Desktop.Linux;

/// <summary>
/// TrayIcon.IsVisible only requests registration. A window is safe to hide once a
/// running host has actually registered this process's StatusNotifierItem.
/// Changes are reported on a worker thread. Callers must dispatch UI work.
/// </summary>
public sealed class LinuxTrayMonitor : IDisposable
{
    private const string Bus = "org.freedesktop.DBus";
    private const string Watcher = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemPath = "/StatusNotifierItem";
    private readonly Action<bool> _changed;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private TaskCompletionSource<bool>? _request;
    private bool? _available;

    public LinuxTrayMonitor(Action<bool> changed)
    {
        _changed = changed;
        _token = _stop.Token;
        _ = Task.Run(RunAsync);
    }

    /// <summary>Always request a fresh check. Never hide on stale data or a timeout.</summary>
    public async Task<bool> CanHideAsync()
    {
        if (_token.IsCancellationRequested) return false;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Interlocked.CompareExchange(ref _request, pending, null) ?? pending;
        Wake();
        try { return await request.Task.WaitAsync(TimeSpan.FromSeconds(2), _token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        catch (TimeoutException) { return false; }
    }

    private void Wake()
    {
        if (_token.IsCancellationRequested) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // Coalesce bursts of watcher notifications.
        catch (ObjectDisposedException) { }
    }

    private void Report(bool value)
    {
        if (_available == value || _token.IsCancellationRequested) return;
        _available = value;
        try { _changed(value); }
        catch (Exception) { /* A closed UI must not stop D-Bus cleanup. */ }
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_token.IsCancellationRequested)
            {
                try { await ObserveAsync().ConfigureAwait(false); }
                catch (Exception) when (!_token.IsCancellationRequested)
                {
                    Report(false);
                    Interlocked.Exchange(ref _request, null)?.TrySetResult(false);
                    // No session bus or a broken connection. Closing the window wakes us sooner.
                    await _wake.WaitAsync(TimeSpan.FromSeconds(30), _token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (_token.IsCancellationRequested) { }
        finally
        {
            Interlocked.Exchange(ref _request, null)?.TrySetResult(false);
            _wake.Dispose();
            _stop.Dispose();
        }
    }

    private async Task ObserveAsync()
    {
        using var bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(_token);
        setup.CancelAfter(TimeSpan.FromSeconds(2));
        await bus.ConnectAsync().AsTask().WaitAsync(setup.Token).ConfigureAwait(false);

        // Watch both ownership (e.g. GNOME Shell restart) and the host/item signals,
        // including PropertiesChanged. Signals only wake a probe, never grant permission.
        using var owner = await Subscribe(new MatchRule
        {
            Type = MessageType.Signal, Sender = Bus, Interface = Bus,
            Member = "NameOwnerChanged", Arg0 = Watcher
        });
        using var changes = await Subscribe(new MatchRule { Type = MessageType.Signal, Path = WatcherPath });

        while (!_token.IsCancellationRequested)
        {
            var pending = Interlocked.Exchange(ref _request, null);
            var ready = false;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
                limit.CancelAfter(TimeSpan.FromMilliseconds(1400));
                ready = await ProbeAsync(bus, limit.Token).ConfigureAwait(false);
            }
            catch (DBusErrorReplyException) { /* No watcher or host. Keep listening for its arrival. */ }
            finally
            {
                Report(ready);
                pending?.TrySetResult(ready && !_token.IsCancellationRequested);
            }

            // Some shells fail to signal host removal. Keep a low-frequency fallback.
            if (await _wake.WaitAsync(TimeSpan.FromSeconds(45), _token).ConfigureAwait(false))
                await Task.Delay(80, _token).ConfigureAwait(false);
        }

        Task<IDisposable> Subscribe(MatchRule rule) =>
            bus.AddMatchAsync(rule, _ => Wake(), emitOnCapturedContext: false, flags: ObserverFlags.EmitOnConnectionClosed)
                .AsTask().WaitAsync(setup.Token);
    }

    private static async Task<bool> ProbeAsync(DBusConnection bus, CancellationToken token)
    {
        var host = await PropertyAsync(bus, Watcher, WatcherPath, Watcher, "IsStatusNotifierHostRegistered", token);
        if (!host.GetBool()) return false;
        var items = await PropertyAsync(bus, Watcher, WatcherPath, Watcher, "RegisteredStatusNotifierItems", token);
        var prefix = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-";
        foreach (var registration in items.GetArray<string>())
        {
            token.ThrowIfCancellationRequested();
            // Hosts may expose the requested well-known service or its unique D-Bus
            // owner (:1.N), with or without the explicit /StatusNotifierItem path.
            var slash = registration.IndexOf('/');
            if (slash >= 0 && !registration.AsSpan(slash).SequenceEqual(ItemPath)) continue;
            var service = slash < 0 ? registration : registration[..slash];
            if (!service.StartsWith(':') && !service.StartsWith(prefix, StringComparison.Ordinal)) continue;
            try
            {
                if (await ProcessIdAsync(bus, service, token) != Environment.ProcessId) continue;
                var status = await PropertyAsync(bus, service, ItemPath, "org.kde.StatusNotifierItem", "Status", token);
                if (status.GetString() == "Active") return true;
            }
            catch (DBusErrorReplyException) { /* An icon disappeared between the two calls. */ }
        }
        return false;
    }

    private static Task<uint> ProcessIdAsync(DBusConnection bus, string service, CancellationToken token)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, "/org/freedesktop/DBus", Bus, "GetConnectionUnixProcessID", "s");
        writer.WriteString(service);
        return bus.CallMethodAsync(writer.CreateMessage(),
            static (message, _) => message.GetBodyReader().ReadUInt32()).WaitAsync(token);
    }

    private static Task<VariantValue> PropertyAsync(DBusConnection bus, string service, string path,
        string iface, string name, CancellationToken token)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(service, path, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.NoAutoStart);
        writer.WriteString(iface);
        writer.WriteString(name);
        return bus.CallMethodAsync(writer.CreateMessage(),
            static (message, _) => message.GetBodyReader().ReadVariantValue()).WaitAsync(token);
    }

    public void Dispose()
    {
        if (!_token.IsCancellationRequested) _stop.Cancel();
    }
}
