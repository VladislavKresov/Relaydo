using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop.Windows;

/// Owned by one explicitly confirmed invitation. Never switches desktops or elevates.
[SupportedOSPlatform("windows")]
public sealed class DesktopInputSink : IDesktopInput
{
    private readonly HashSet<int> keys = new(), buttons = new();
    private bool closed;

    public void Apply(DesktopInput e)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (e.Kind == InputKind.Reset) { Release(); return; }
        PrimaryScreen.CheckDesktop();
        int v = e.Value;
        switch (e.Kind)
        {
            case InputKind.Move:
                Mouse(e.X, e.Y, 0x8001);
                break;
            case InputKind.Down:
                if (buttons.Add(v)) Mouse(e.X, e.Y, 0x8001 | (2u << (2 * (v-1))));
                break;
            case InputKind.Up:
                if (buttons.Contains(v)) Mouse(e.X, e.Y, 0x8001 | (4u << (2 * (v-1))));
                buttons.Remove(v);
                break;
            case InputKind.Wheel:
                Mouse(e.X, e.Y, 0x8801, (short)v);
                break;
            case InputKind.KeyDown:
                if (v is 8 or 9 or 13 or >= 16 and <= 20 or 27 or >= 32 and <= 40 or 44 or 45 or 46
                    or >= 48 and <= 57 or >= 65 and <= 93 or >= 96 and <= 123 or 144 or 145
                    or >= 160 and <= 165 or >= 186 and <= 192 or >= 219 and <= 222)
                {
                    keys.Add(v);
                    Key(v, false);
                }
                break;
            case InputKind.KeyUp:
                if (keys.Contains(v)) Key(v, true);
                keys.Remove(v);
                break;
            case InputKind.Character:
                Send(new Input { Type = 1, Scan = (ushort)v, KeyFlags = 4 },
                     new Input { Type = 1, Scan = (ushort)v, KeyFlags = 6 });
                break;
        }
    }

    private static void Mouse(int x, int y, uint flags, int data = 0) =>
        Send(new Input { X = x, Y = y, MouseFlags = flags, Data = data });

    private static void Key(int key, bool up) =>
        Send(new Input { Type = 1, Vk = (ushort)key,
            KeyFlags = (up ? 2u : 0u) | (key is >= 33 and <= 40 or 44 or 45 or 46 or 91 or 92 or 93 or 111 or 144 or 163 or 165 ? 1u : 0u) });

    private void Release()
    {
        foreach (int button in buttons)
            try { Mouse(0, 0, 4u << (2 * (button-1))); } catch (InvalidOperationException) { }
        foreach (int key in keys)
            try { Key(key, true); } catch (InvalidOperationException) { }
        keys.Clear();
        buttons.Clear();
    }

    public void Dispose()
    {
        closed = true;
        Release();
    }

    // win-x64 INPUT: DWORD + padding + MOUSEINPUT/KEYBDINPUT union.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort Vk;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint KeyFlags;
    }

    private static void Send(params Input[] events)
    {
        if (!Environment.Is64BitProcess || SendInput((uint)events.Length, events, Marshal.SizeOf<Input>()) != events.Length)
            throw new InvalidOperationException("Ввод Windows недоступен. Сеанс остановлен.");
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, [In] Input[] events, int size);
}
