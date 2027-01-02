using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Relaydo.Platform.Desktop.Windows;

/// One notification icon per window. Shell balloons work in the portable build
/// without installing a Start menu shortcut or registering an activation server.
[SupportedOSPlatform("windows")]
public sealed class WindowsTray : IDisposable
{
    private const uint Message = 0x8000 + 0x53D, Info = 16;
    private const uint Click = 0x405, Hide = 0x403, Timeout = 0x404;
    private readonly uint taskbar = RegisterWindowMessageW("TaskbarCreated");
    private readonly Action show, quit;
    private Data data;
    private Action? pending;
    private bool disposed;

    public WindowsTray(nint window, Action show, Action quit)
    {
        this.show = show;
        this.quit = quit;
        data = new Data {
            Size = (uint)Marshal.SizeOf<Data>(), Window = window, Id = 1, Callback = Message,
            Tip = "Relaydo", Body = "", Title = "", Icon = ExtractIconW(0, Environment.ProcessPath!, 0)
        };
        if (window == 0 || data.Icon <= 1 || !Register())
        {
            Dispose();
            throw new InvalidOperationException("Windows notification area unavailable.");
        }
    }

    private bool Register()
    {
        data.Flags = 1 | 2 | 4; // NIF_MESSAGE | NIF_ICON | NIF_TIP
        return Shell_NotifyIconW(0, ref data);
    }

    public void Notify(string title, string name, Action activate)
    {
        if (disposed) return;
        Dismiss(pending);
        data.Flags = Info;
        data.Title = title;
        data.Body = string.IsNullOrEmpty(name) ? "Relaydo" : name;
        data.InfoFlags = 0x84; // NIIF_USER | NIIF_RESPECT_QUIET_TIME
        data.BalloonIcon = data.Icon;
        if (Shell_NotifyIconW(1, ref data)) pending = activate;
    }

    public void Dismiss(Action? activate)
    {
        if (disposed || pending == null || pending != activate) return;
        pending = null;
        data.Flags = Info;
        data.Body = "";
        Shell_NotifyIconW(1, ref data);
    }

    public void Handle(uint message, nint id, nint param, string open, string exit)
    {
        if (disposed) return;
        if (taskbar != 0 && message == taskbar) { Register(); return; }
        if (message != Message || id != 1) return;
        switch ((uint)param)
        {
            case Click:
                var activate = pending;
                pending = null;
                (activate ?? show)();
                break;
            case Hide: case Timeout: pending = null; break;
            case 0x202: show(); break; // WM_LBUTTONUP
            case 0x205: // WM_RBUTTONUP
                nint menu = CreatePopupMenu();
                if (menu == 0) return;
                try
                {
                    AppendMenuW(menu, 0, 1, open);
                    AppendMenuW(menu, 0x800, 0, "");
                    AppendMenuW(menu, 0, 2, exit);
                    GetCursorPos(out var point);
                    SetForegroundWindow(data.Window);
                    int choice = TrackPopupMenu(menu, 0x102, point.X, point.Y, 0, data.Window, 0);
                    PostMessageW(data.Window, 0, 0, 0);
                    if (choice == 1) show();
                    if (choice == 2) quit();
                }
                finally { DestroyMenu(menu); }
                break;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Shell_NotifyIconW(2, ref data);
        if (data.Icon > 1) DestroyIcon(data.Icon);
        pending = null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, Mask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Body;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("shell32.dll")] private static extern bool Shell_NotifyIconW(uint action, ref Data data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern nint ExtractIconW(nint module, string path, uint index);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string label);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nint wparam, nint lparam);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
}
