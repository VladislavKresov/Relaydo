using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Relaydo.Core;
using Relaydo.Platform.Desktop.Linux;
using SkiaSharp;

namespace Relaydo.X11.Tests;

/// Run under a fresh xvfb-run -a -s '-screen 0 1600x900x24 -nolisten tcp'.
/// No window, frame capture or input is allowed on a normal X server.
internal static class Program
{
    private const string Xlib = "libX11.so.6";
    private const int Width = 1600, Height = 900;

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }

    private static bool IsVirtualServer()
    {
        string? value = Environment.GetEnvironmentVariable("DISPLAY");
        if (!OperatingSystem.IsLinux() || value == null || !value.StartsWith(':') ||
            !int.TryParse(value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return false;
        string path = $"/tmp/.X{number}-lock";
        if (!File.Exists(path) || !int.TryParse(File.ReadAllText(path), out int pid)) return false;
        string proc = $"/proc/{pid}";
        return File.ReadAllText(proc + "/comm").Trim() == "Xvfb" &&
               Array.Exists(File.ReadAllText(proc + "/cmdline").Split('\0'), x => x == value);
    }

    private static void Main()
    {
        Check(IsVirtualServer(), "isolated Xvfb process required");
        Check(X11Screen.InitializeThreads(), "threaded Xlib");
        Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
        Check(!X11Screen.IsAvailable && !X11Screen.CanControl, "X11 adapter disabled on Wayland");
        Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "x11");
        Check(X11Screen.IsAvailable && X11Screen.CanControl, "X11 and XTEST available");
        nint d = XOpenDisplay(0);
        Check(d != 0, "test display connected");
        try
        {
            nuint root = XDefaultRootWindow(d);
            Check(XQueryTree(d, root, out _, out _, out var children, out int count) != 0 && count == 0,
                "fresh X server with no other windows");
            if (children != 0) XFree(children);
            nuint window = XCreateSimpleWindow(d, root, 0, 0, Width, Height, 0, 0, 0xe03020);
            Check(window != 0, "dedicated input target");
            XSelectInput(d, window, 1 | 2 | 4 | 8);
            XMapWindow(d, window);
            XSetInputFocus(d, window, 1, 0);
            XSync(d, 0);
            XGetInputFocus(d, out nuint focus, out _);
            Check(focus == window, "test window owns keyboard focus");

            Capture(d, window);
            Input(d, window);
            Lock(d);
        }
        finally { XCloseDisplay(d); }
    }

    private static void Capture(nint d, nuint window)
    {
        static void Frame(byte[] data, int w, int h, bool red)
        {
            Check(data.Length is > 2 and <= 524288 && data[0] == 0xff && data[1] == 0xd8, "bounded JPEG");
            using var bitmap = SKBitmap.Decode(data);
            Check(bitmap.Width == w && bitmap.Height == h, $"frame size {w}x{h}");
            var pixel = bitmap.GetPixel(24, 24);
            Check(red ? pixel.Red > 200 && pixel.Blue < 60 : pixel.Blue > 200 && pixel.Red < 60, "current window pixels");
        }

        Frame(X11Screen.Capture(), 1280, 720, true);
        XSetWindowBackground(d, window, 0x2030e0);
        XClearWindow(d, window);
        XSync(d, 0);
        Frame(X11Screen.CaptureFullHD(), Width, Height, false);
        Frame(X11Screen.CaptureEconomy(), 853, 480, false);
        using var video = X11Screen.CreateEncoder(1920, 1080, VideoChecks.Encoders);
        VideoChecks.Verify(video, Width, Height, false);
    }

    private static void Input(nint d, nuint window)
    {
        bool Event(int type, int detail, int modifiers = 0)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 1500)
            {
                while (XCheckWindowEvent(d, window, 15, out var e) != 0)
                    if (e.Type == type && e.Detail == detail && (e.State & modifiers) == modifiers) return true;
                Thread.Sleep(5);
            }
            return false;
        }
        bool Pointer(int x, int y, int mask) =>
            SpinWait.SpinUntil(() => XQueryPointer(d, window, out _, out _, out _, out _, out int px, out int py, out int state) != 0
                && x == px && y == py && (state & 0x1f00) == mask, 1500);
        int a = XKeysymToKeycode(d, 'a'), z = XKeysymToKeycode(d, 'z');
        using (var sink = new X11InputSink())
        {
            void Send(InputKind kind, int value, ushort x = 32768, ushort y = 32768) =>
                sink.Apply(new DesktopInput(kind, x, y, value));
            Send(InputKind.Move, 0, 0, 65535);
            Check(Pointer(0, 899, 0), "normalized coordinates including last row");
            Send(InputKind.Down, 2);
            Check(Event(4, 3) && Pointer(800, 450, 0x400), "right mouse button");
            Send(InputKind.Up, 2);
            Check(Event(5, 3), "button release");
            Send(InputKind.Wheel, 60);
            Send(InputKind.Wheel, 60);
            Send(InputKind.Wheel, unchecked((ushort)-120));
            Check(Event(4, 4) && Event(5, 4) && Event(4, 5) && Event(5, 5), "wheel accumulation and direction");
            Send(InputKind.KeyDown, 'A');
            Check(Event(2, a), "physical key down");
            Send(InputKind.KeyUp, 'A');
            Check(Event(3, a), "physical key up");
            Send(InputKind.Character, 'Z');
            Check(Event(2, z, 1) && Event(3, z), "phone text uses the current layout and Shift");
            Send(InputKind.Down, 1);
            Send(InputKind.KeyDown, 'A');
            Send(InputKind.Reset, 0);
            Check(Event(5, 1) && Event(3, a) && Pointer(800, 450, 0), "reset released held inputs");
            Send(InputKind.Down, 3);
            Send(InputKind.KeyDown, 'A');
            Check(Event(4, 2) && Event(2, a), "middle button and key held before stop");
        }
        Check(Event(5, 2) && Event(3, a) && Pointer(800, 450, 0), "stop released held inputs");
    }

    private static void Lock(nint d)
    {
        using var sink = new X11InputSink();
        using var video = X11Screen.CreateEncoder(1280, 800, VideoChecks.Encoders);
        XForceScreenSaver(d, 1);
        XSync(d, 0);
        try
        {
            static bool Denied(Action operation)
            {
                try { operation(); return false; }
                catch (InvalidOperationException) { return true; }
            }
            Check(Denied(X11Screen.CheckDesktop), "guard denied active screen saver");
            Check(Denied(() => X11Screen.Capture()), "capture denied active screen saver");
            Check(Denied(() => video.Capture()), "H.264 denied active screen saver");
            Check(Denied(() => sink.Apply(new DesktopInput(InputKind.Move, 0, 0, 0))), "input denied active screen saver");
        }
        finally { XForceScreenSaver(d, 0); XSync(d, 0); }
    }

    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct InputEvent
    {
        public int Type;
        public nuint Serial;
        public int Synthetic;
        public nint Display;
        public nuint Window, Root, Child, Time;
        public int X, Y, RootX, RootY, State, Detail;
    }

    [DllImport(Xlib)] private static extern nint XOpenDisplay(nint name);
    [DllImport(Xlib)] private static extern int XCloseDisplay(nint d);
    [DllImport(Xlib)] private static extern nuint XDefaultRootWindow(nint d);
    [DllImport(Xlib)] private static extern int XQueryTree(nint d, nuint w, out nuint root, out nuint parent, out nint children, out int count);
    [DllImport(Xlib)] private static extern int XFree(nint memory);
    [DllImport(Xlib)] private static extern nuint XCreateSimpleWindow(nint d, nuint root, int x, int y, int w, int h, int borderWidth, nuint border, nuint background);
    [DllImport(Xlib)] private static extern int XSelectInput(nint d, nuint w, nint mask);
    [DllImport(Xlib)] private static extern int XMapWindow(nint d, nuint w);
    [DllImport(Xlib)] private static extern int XSetInputFocus(nint d, nuint w, int revert, nuint time);
    [DllImport(Xlib)] private static extern int XGetInputFocus(nint d, out nuint w, out int revert);
    [DllImport(Xlib)] private static extern int XSync(nint d, int discard);
    [DllImport(Xlib)] private static extern int XSetWindowBackground(nint d, nuint window, nuint color);
    [DllImport(Xlib)] private static extern int XClearWindow(nint d, nuint window);
    [DllImport(Xlib)] private static extern int XCheckWindowEvent(nint d, nuint window, nint mask, out InputEvent e);
    [DllImport(Xlib)] private static extern int XQueryPointer(nint d, nuint w, out nuint root, out nuint child, out int rx, out int ry, out int x, out int y, out int state);
    [DllImport(Xlib)] private static extern byte XKeysymToKeycode(nint d, nuint symbol);
    [DllImport(Xlib)] private static extern int XForceScreenSaver(nint d, int mode);
}
