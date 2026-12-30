using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Relaydo.Platform.Desktop.Linux;

/// One private D-Bus connection per invitation. Tokens are never persisted or shared.
internal sealed partial class WaylandPortal : IDisposable
{
    private const string Desktop = "org.freedesktop.portal.Desktop";
    private const string Root = "/org/freedesktop/portal/desktop";
    private const string ScreenCast = "org.freedesktop.portal.ScreenCast";
    private const string Remote = "org.freedesktop.portal.RemoteDesktop";
    private const string Request = "org.freedesktop.portal.Request";
    private const string Session = "org.freedesktop.portal.Session";
    private const uint KeyboardAndPointer = 3;
    private const ObserverFlags WatchFlags = ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed;
    private readonly DBusConnection _bus = new(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));
    private string _destination = Desktop;
    private string _sender = "";
    private string _session = "";
    private NameOwnerWatcher? _owner;
    private CancellationTokenRegistration _lostOwner;
    private IDisposable? _closed;
    internal uint Node { get; private set; }
    internal ulong? Serial { get; private set; }
    internal int Width { get; private set; }
    internal int Height { get; private set; }

    internal static async Task<(bool View, bool Control)> ProbeAsync()
    {
        using var portal = new WaylandPortal();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await portal.ConnectAsync(limit.Token);
        bool view = (await portal.PropertyAsync(ScreenCast, "AvailableSourceTypes", limit.Token) & 1) != 0;
        bool control = false;
        if (view)
        {
            try
            {
                uint devices = await portal.PropertyAsync(Remote, "AvailableDeviceTypes", limit.Token);
                control = (devices & KeyboardAndPointer) == KeyboardAndPointer;
            }
            catch (Exception) { /* A ScreenCast-only backend can still share. */ }
        }
        return (view, control);
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        await _bus.ConnectAsync().AsTask().WaitAsync(ct);
        _sender = _bus.UniqueName![1..].Replace('.', '_');
    }

    private Task<uint> PropertyAsync(string iface, string name, CancellationToken ct)
    {
        using var writer = _bus.GetMessageWriter();
        writer.WriteMethodCallHeader(_destination, Root, "org.freedesktop.DBus.Properties", "Get", "ss");
        writer.WriteString(iface);
        writer.WriteString(name);
        return _bus.CallMethodAsync(writer.CreateMessage(),
            static (message, _) => message.GetBodyReader().ReadVariantValue().GetUInt32()).WaitAsync(ct);
    }

    private static string Token() => "relaydo_" + Guid.NewGuid().ToString("N");

    internal async Task<SafeFileHandle> OpenAsync(bool control, Action revoked, CancellationToken ct)
    {
        await ConnectAsync(ct);
        // Activate the portal before pinning this connection to its current owner.
        if ((await PropertyAsync(ScreenCast, "AvailableSourceTypes", ct) & 1) == 0)
            throw new NotSupportedException("The portal cannot share a monitor.");
        _owner = await _bus.WatchNameOwnerAsync(Desktop).WaitAsync(ct);
        string owner = await _owner.WaitForOwnerAsync(ct);
        _destination = NameOwnerWatcher.GetOwnerBusName(owner);
        _lostOwner = _owner.GetOwnerChangedCancellationToken(owner).Register(revoked);
        uint cursorModes = 0;
        try { cursorModes = await PropertyAsync(ScreenCast, "AvailableCursorModes", ct); }
        catch (DBusErrorReplyException) { /* ScreenCast version 1 does not expose cursor modes. */ }

        string portal = control ? Remote : ScreenCast;
        string token = Token();
        _session = $"{Root}/session/{_sender}/{token}";
        _closed = await _bus.WatchSignalAsync(_destination, _session, Session, "Closed",
            (Notification _) => revoked(), WatchFlags, emitOnCapturedContext: false).AsTask().WaitAsync(ct);
        var created = await RequestAsync(portal, "CreateSession", new() { ["session_handle_token"] = token }, ct);
        if (created["session_handle"].GetString() != _session)
            throw new InvalidOperationException("Unexpected portal session.");

        if (control)
            await RequestAsync(Remote, "SelectDevices", new() { ["types"] = KeyboardAndPointer }, ct);
        var options = new Dictionary<string, VariantValue> { ["types"] = 1u, ["multiple"] = false };
        if ((cursorModes & 2) != 0) options["cursor_mode"] = 2u;
        await RequestAsync(ScreenCast, "SelectSources", options, ct);

        // Start always goes through the owning interface. No restore token or persistence.
        var started = await RequestAsync(portal, "Start", new(), ct);
        if (control && (started["devices"].GetUInt32() & KeyboardAndPointer) != KeyboardAndPointer)
            throw new UnauthorizedAccessException("The portal did not grant both keyboard and pointer access.");
        var streams = started["streams"];
        if (streams.Count != 1) throw new InvalidOperationException("Select exactly one display.");
        var stream = streams.GetItem(0);
        Node = stream.GetItem(0).GetUInt32();
        var props = stream.GetItem(1).GetDictionary<string, VariantValue>();
        if (props.TryGetValue("pipewire-serial", out var serial)) Serial = serial.GetUInt64();
        if (props.TryGetValue("size", out var size))
        {
            Width = size.GetItem(0).GetInt32();
            Height = size.GetItem(1).GetInt32();
        }
        if (control && (Width <= 0 || Height <= 0))
            throw new InvalidOperationException("Missing logical monitor size.");
        ct.ThrowIfCancellationRequested();
        return await _bus.CallMethodAsync(Call(ScreenCast, "OpenPipeWireRemote", new()),
            static (message, _) => message.GetBodyReader().ReadHandle<SafeFileHandle>()).WaitAsync(ct);
    }

    private MessageBuffer Call(string iface, string method, Dictionary<string, VariantValue> options)
    {
        using var writer = _bus.GetMessageWriter();
        var signature = method switch { "CreateSession" => "a{sv}", "Start" => "osa{sv}", _ => "oa{sv}" };
        writer.WriteMethodCallHeader(_destination, Root, iface, method, signature);
        if (method != "CreateSession") writer.WriteObjectPath(_session);
        if (method == "Start") writer.WriteString("");
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }

    private static Dictionary<string, VariantValue>? Response(Message message, object? _)
    {
        var reader = message.GetBodyReader();
        if (reader.ReadUInt32() != 0) return null;
        return reader.ReadDictionaryOfStringToVariantValue();
    }

    private async Task<Dictionary<string, VariantValue>> RequestAsync(
        string iface, string method, Dictionary<string, VariantValue> options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string token = Token();
        string path = $"{Root}/request/{_sender}/{token}";
        options.Add("handle_token", token);
        var result = new TaskCompletionSource<Dictionary<string, VariantValue>>(TaskCreationOptions.RunContinuationsAsynchronously);
        // An immediate response can arrive before the method reply. Subscribe first.
        using var watch = await _bus.WatchSignalAsync(_destination, path, Request, "Response", Response, notification =>
        {
            if (notification.HasValue && notification.Value != null) result.TrySetResult(notification.Value);
            else if (!notification.HasValue && notification.Exception != null) result.TrySetException(notification.Exception);
            else result.TrySetCanceled();
        }, WatchFlags, emitOnCapturedContext: false).AsTask().WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            string actual = await _bus.CallMethodAsync(Call(iface, method, options),
                static (m, _) => m.GetBodyReader().ReadObjectPathAsString()).WaitAsync(ct);
            if (actual != path) throw new InvalidOperationException("Unexpected portal request.");
            return await result.Task.WaitAsync(ct);
        }
        finally
        {
            if (!result.Task.IsCompleted) Close(path, Request);
        }
    }

    private void Close(string path, string iface)
    {
        try
        {
            using var writer = _bus.GetMessageWriter();
            writer.WriteMethodCallHeader(_destination, path, iface, "Close", flags: MessageFlags.NoReplyExpected);
            _bus.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception) { /* Disconnecting the private client also closes its requests and session. */ }
    }

    public void Dispose()
    {
        if (_session.Length != 0) Close(_session, Session);
        _closed?.Dispose();
        _lostOwner.Dispose();
        _owner?.Dispose();
        _bus.Dispose();
    }
}
