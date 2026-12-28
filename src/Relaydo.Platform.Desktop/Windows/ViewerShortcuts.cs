using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Relaydo.Platform.Desktop.Windows;

/// Only while a confirmed remote canvas has keyboard focus. Intercept system modifiers
/// before the shell consumes the chord. Ordinary text stays on Avalonia's focused input path.
[SupportedOSPlatform("windows")]
public sealed class ViewerShortcuts : IDisposable
{
    private readonly IntPtr window;
    private readonly Hook handler;
    private readonly Action<int,bool> send;
    private readonly HashSet<int> held = new();
    private IntPtr hook;

    public ViewerShortcuts(IntPtr window, Action<int,bool> send)
    {
        this.window = window;
        this.send = send;
        handler = Filter;
        if (window == IntPtr.Zero || GetForegroundWindow() != window)
            throw new InvalidOperationException("Сначала активируйте окно просмотра.");
        hook = SetWindowsHookExW(13, handler, GetModuleHandleW(null), 0);
        if (hook == IntPtr.Zero) throw new InvalidOperationException("Системные сочетания доступны только с экранной панели.");
    }

    private IntPtr Filter(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && hook != IntPtr.Zero && GetForegroundWindow() == window)
        {
            int key = Marshal.ReadInt32(data);
            // Do not feed injected remote input back to another remote session.
            if (key is 91 or 92 or 162 or 163 or 164 or 165 && (Marshal.ReadInt32(data,8) & 0x10) == 0)
            {
                bool down = (int)message is 0x100 or 0x104;
                if (down ? held.Add(key) : held.Remove(key))
                {
                    try { send(key,down); }
                    catch { return CallNextHookEx(IntPtr.Zero,code,message,data); }
                }
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(IntPtr.Zero,code,message,data);
    }

    public void Dispose()
    {
        if (hook == IntPtr.Zero) return;
        IntPtr active = hook;
        hook = IntPtr.Zero;
        UnhookWindowsHookEx(active);
        held.Clear();
        GC.KeepAlive(handler);
    }

    private delegate IntPtr Hook(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookExW(int type, Hook hook, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
}
