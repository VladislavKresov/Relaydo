using System;
using System.Runtime.InteropServices;

namespace Relaydo.Platform.Desktop.Linux;

/// Optional on desktops without logind. Once detected, losing access to
/// the session's lock state must stop sharing, even on a static screen.
internal sealed class LoginSession : IDisposable
{
    private const string Systemd = "libsystemd.so.0";
    private nint bus;
    internal bool Available => bus != 0;

    internal LoginSession()
    {
        try
        {
            if (sd_bus_open_system(out nint candidate) < 0) return;
            try
            {
                if (sd_bus_set_method_call_timeout(candidate, 250_000) >= 0 &&
                    ReadFlag(candidate, "Active", out _) && ReadFlag(candidate, "LockedHint", out _))
                {
                    bus = candidate;
                    candidate = 0;
                }
            }
            finally { if (candidate != 0) sd_bus_unref(candidate); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
    }

    private static bool ReadFlag(nint connection, string property, out int value) =>
        sd_bus_get_property_trivial(connection, "org.freedesktop.login1", "/org/freedesktop/login1/session/auto",
            "org.freedesktop.login1.Session", property, 0, (byte)'b', out value) >= 0;

    internal bool Unlocked => !Available ||
        (ReadFlag(bus, "Active", out int active) && active != 0 &&
         ReadFlag(bus, "LockedHint", out int locked) && locked == 0);

    public void Dispose()
    {
        if (bus != 0) { sd_bus_unref(bus); bus = 0; }
    }

    [DllImport(Systemd)] private static extern int sd_bus_open_system(out nint bus);
    [DllImport(Systemd)] private static extern nint sd_bus_unref(nint bus);
    [DllImport(Systemd)] private static extern int sd_bus_set_method_call_timeout(nint bus, ulong microseconds);
    [DllImport(Systemd)] private static extern int sd_bus_get_property_trivial(nint bus, string destination, string path,
        string iface, string member, nint error, byte type, out int value);
}