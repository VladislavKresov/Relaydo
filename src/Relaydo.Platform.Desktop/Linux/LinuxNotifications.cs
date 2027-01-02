using System;
using System.Collections.Generic;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Relaydo.Core;
using Tmds.DBus.Protocol;

namespace Relaydo.Platform.Desktop.Linux;

/// Desktop Notifications 1.2. The only action opens the app. A request remains valid
/// only for the lifetime of the matching in-app prompt, even on a locked desktop.
public sealed class LinuxNotifications : IDisposable
{
    private const string Service = "org.freedesktop.Notifications";
    private const string Path = "/org/freedesktop/Notifications";
    private readonly Dictionary<string, CancellationTokenSource> active = new();
    private bool disposed;

    public void Show(AppNotification notice, string title, string open, Action activate)
    {
        var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        lock (active)
        {
            if (active.Remove(notice.Id, out var previous)) previous.Cancel();
            if (disposed || active.Count >= 24) { stop.Dispose(); return; }
            active.Add(notice.Id, stop);
        }
        _ = Task.Run(async () =>
        {
            try { await SendAsync(notice, title, open, activate, stop.Token); }
            catch (Exception) { /* D-Bus is optional, in-app prompts remain active. */ }
            finally
            {
                lock (active)
                {
                    if (active.GetValueOrDefault(notice.Id) == stop) active.Remove(notice.Id);
                    stop.Dispose();
                }
            }
        });
    }

    private static async Task SendAsync(AppNotification notice, string title, string open, Action activate, CancellationToken token)
    {
        using var bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException());
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(4));
        await bus.ConnectAsync().AsTask().WaitAsync(setup.Token);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id = 0;
        const ObserverFlags flags = ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed;
        using var clicked = await bus.WatchSignalAsync(Service, Path, Service, "ActionInvoked",
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var number = reader.ReadUInt32();
                return reader.ReadString() == "default" ? number : 0u;
            }, n =>
            {
                if (!n.HasValue) done.TrySetResult(false);
                else if (n.Value != 0 && n.Value == Volatile.Read(ref id)) done.TrySetResult(true);
            }, flags, emitOnCapturedContext: false).AsTask().WaitAsync(setup.Token);
        using var closed = await bus.WatchSignalAsync(Service, Path, Service, "NotificationClosed",
            static (message, _) => message.GetBodyReader().ReadUInt32(), n =>
            {
                if (!n.HasValue || n.Value == Volatile.Read(ref id)) done.TrySetResult(false);
            }, flags, emitOnCapturedContext: false).AsTask().WaitAsync(setup.Token);

        if (notice.Ended?.IsCompleted == true || token.IsCancellationRequested) return;
        Task<uint> send;
        using (var writer = bus.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(Service, Path, Service, "Notify", "susssasa{sv}i");
            writer.WriteString("Relaydo");
            writer.WriteUInt32(0);
            writer.WriteString("Relaydo");
            writer.WriteString(title);
            writer.WriteString(SecurityElement.Escape(notice.Name));
            writer.WriteArray(new[] { "default", open });
            writer.WriteDictionary(new Dictionary<string, VariantValue> { ["desktop-entry"] = "Relaydo" });
            writer.WriteInt32(notice.Ended == null ? 12000 : 45000);
            send = bus.CallMethodAsync(writer.CreateMessage(),
                static (m, _) => m.GetBodyReader().ReadUInt32()).WaitAsync(setup.Token);
        }
        Volatile.Write(ref id, await send);
        using var expired = token.Register(() => done.TrySetResult(false));
        if (notice.Ended != null) await Task.WhenAny(done.Task, notice.Ended);
        else await done.Task;
        if (done.Task.IsCompletedSuccessfully && done.Task.Result && !token.IsCancellationRequested
            && notice.Ended?.IsCompleted != true) activate();
        if (!done.Task.IsCompleted || token.IsCancellationRequested || done.Task.Result)
        {
            Task dismiss;
            using (var close = bus.GetMessageWriter())
            {
                close.WriteMethodCallHeader(Service, Path, Service, "CloseNotification", "u");
                close.WriteUInt32(id);
                dismiss = bus.CallMethodAsync(close.CreateMessage());
            }
            await dismiss.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose()
    {
        lock (active)
        {
            disposed = true;
            foreach (var stop in active.Values) stop.Cancel();
        }
    }
}
