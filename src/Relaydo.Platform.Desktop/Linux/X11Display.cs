using System;
using System.Runtime.InteropServices;

namespace Relaydo.Platform.Desktop.Linux;

/// One private connection per input sink, plus one for the serialized frame producer.
/// Never grabs the desktop, changes Xlib's process-wide error handler or disables a lock.
internal sealed class X11Display : IDisposable
{
    internal const string Xlib = "libX11.so.6";
    private const string Randr = "libXrandr.so.2", Saver = "libXss.so.1";
    private readonly bool hasSaver, hasMonitors;
    private readonly LoginSession? login;
    internal nint Handle { get; private set; }
    internal nuint Root { get; }
    internal int Screen { get; }

    internal static bool Missing(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Сеанс X11 недоступен или заблокирован. Демонстрация остановлена.");
    }

    private static bool LocalSession()
    {
        var type = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        return OperatingSystem.IsLinux() && BitConverter.IsLittleEndian &&
               (string.IsNullOrEmpty(type) || type == "x11") &&
               string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
               display != null && (display.StartsWith(':') || display.StartsWith("unix:", StringComparison.Ordinal));
    }

    private static readonly Lazy<bool> Threads = new(() =>
    {
        try { return OperatingSystem.IsLinux() && XInitThreads() != 0; }
        catch (Exception ex) when (Missing(ex)) { return false; }
    });
    internal static bool InitializeThreads() => Threads.Value;

    internal X11Display()
    {
        Require(LocalSession() && InitializeThreads());
        Handle = XOpenDisplay(0);
        Require(Handle != 0);
        try
        {
            Require(!Supports("XWAYLAND"));
            Screen = XDefaultScreen(Handle);
            Root = XRootWindow(Handle, Screen);
            Require(Root != 0);
            if (Supports("RANDR"))
            {
                Require(XRRQueryVersion(Handle, out int major, out int minor) != 0);
                hasMonitors = major > 1 || major == 1 && minor >= 5;
            }
            try { hasSaver = XScreenSaverQueryExtension(Handle, out _, out _) != 0; }
            catch (Exception ex) when (Missing(ex)) { }
            login = new LoginSession();
            Require(hasSaver || login.Available);
        }
        catch { Dispose(); throw; }
    }

    internal bool Supports(string extension) => XQueryExtension(Handle, extension, out _, out _, out _) != 0;

    internal void CheckUnlocked()
    {
        Require(Handle != 0);
        if (hasSaver)
            Require(XScreenSaverQueryInfo(Handle, Root, out var state) != 0 && state.State is 0 or 2);
        Require(login is { Unlocked: true });
    }

    internal readonly record struct Area(int X, int Y, int Width, int Height);

    internal Area Primary()
    {
        Require(XGetGeometry(Handle, Root, out _, out _, out _, out int width, out int height, out _, out _) != 0);
        Area area = new(0, 0, width, height);
        if (hasMonitors)
        {
            var monitors = XRRGetMonitors(Handle, Root, 1, out int count);
            try
            {
                Require(monitors != 0 && count > 0);
                for (int i = 0; i < count; i++)
                {
                    var m = Marshal.PtrToStructure<Monitor>(monitors + i * Marshal.SizeOf<Monitor>());
                    if (i == 0 || m.Primary != 0) area = new(m.X, m.Y, m.Width, m.Height);
                    if (m.Primary != 0) break;
                }
            }
            finally { if (monitors != 0) XRRFreeMonitors(monitors); }
        }
        Require(area.X >= 0 && area.Y >= 0 && area.Width > 0 && area.Height > 0 &&
                area.X <= Math.Min(width, short.MaxValue) - area.Width &&
                area.Y <= Math.Min(height, short.MaxValue) - area.Height &&
                (long)area.Width * area.Height <= 64 * 1024 * 1024);
        return area;
    }

    public void Dispose()
    {
        login?.Dispose();
        if (Handle != 0) { XCloseDisplay(Handle); Handle = 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Monitor
    {
        public nuint Name;
        public int Primary, Automatic, Outputs, X, Y, Width, Height, WidthMM, HeightMM;
        public nint OutputList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SaverInfo
    {
        public nuint Window;
        public int State, Kind;
        public nuint UntilOrSince, Idle, EventMask;
    }

    [DllImport(Xlib)] private static extern int XInitThreads();
    [DllImport(Xlib)] private static extern nint XOpenDisplay(nint name);
    [DllImport(Xlib)] private static extern int XCloseDisplay(nint d);
    [DllImport(Xlib)] private static extern int XDefaultScreen(nint d);
    [DllImport(Xlib)] private static extern nuint XRootWindow(nint d, int screen);
    [DllImport(Xlib)] private static extern int XQueryExtension(nint d, string name, out int opcode, out int ev, out int error);
    [DllImport(Xlib)] private static extern int XGetGeometry(nint d, nuint w, out nuint root, out int x, out int y, out int width, out int height, out int border, out int depth);
    [DllImport(Randr)] private static extern int XRRQueryVersion(nint d, out int major, out int minor);
    [DllImport(Randr)] private static extern nint XRRGetMonitors(nint d, nuint w, int active, out int count);
    [DllImport(Randr)] private static extern void XRRFreeMonitors(nint monitors);
    [DllImport(Saver)] private static extern int XScreenSaverQueryExtension(nint d, out int ev, out int error);
    [DllImport(Saver)] private static extern int XScreenSaverQueryInfo(nint d, nuint w, out SaverInfo info);
}