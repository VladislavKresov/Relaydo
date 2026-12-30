using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Relaydo.Core;
using static Relaydo.Platform.Desktop.Linux.X11Display;

namespace Relaydo.Platform.Desktop.Linux;

/// One locally approved control session. Only releases keys/buttons sent by this sink.
public sealed class X11InputSink : IDesktopInput
{
    private const string Test = "libXtst.so.6";
    private const int CoreKeyboard = 0x100;
    private readonly X11Display display = new();
    private readonly HashSet<int> buttons = new();
    private readonly Dictionary<int, int> keys = new();
    private int scroll;
    private char high;
    private bool closed;
    private nint D => display.Handle;

    internal static bool Supported(X11Display display) =>
        XTestQueryExtension(display.Handle, out _, out _, out _, out _) != 0 &&
        xkb_keysym_to_utf32('a') == 'a';

    public X11InputSink()
    {
        try
        {
            Require(Supported(display));
            display.CheckUnlocked();
        }
        catch { display.Dispose(); throw; }
    }

    // ScreenShare serializes Apply and Dispose under the same lock.
    public void Apply(DesktopInput e)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (e.Kind == InputKind.Reset) { Release(); return; }
        try
        {
            display.CheckUnlocked();
            if (e.Kind != InputKind.Character) high = default;
            int value = e.Value;
            switch (e.Kind)
            {
                case InputKind.Move:
                    Move(e);
                    break;
                case InputKind.Down:
                case InputKind.Up:
                    int button = value switch { 1 => 1, 2 => 3, 3 => 2, _ => 0 };
                    if (button != 0 && buttons.Contains(button) == (e.Kind == InputKind.Up))
                    {
                        Move(e);
                        Button(button, e.Kind == InputKind.Down);
                    }
                    break;
                case InputKind.Wheel:
                    Move(e);
                    scroll += Math.Clamp((int)(short)value, -1200, 1200);
                    while (Math.Abs(scroll) >= 120)
                    {
                        int wheel = scroll > 0 ? 4 : 5;
                        Button(wheel, true);
                        Button(wheel, false);
                        scroll -= Math.Sign(scroll) * 120;
                    }
                    break;
                case InputKind.KeyDown:
                    if (!keys.TryGetValue(value, out int code))
                    {
                        int symbol = X11Keys.Keysym(value);
                        if (symbol == 0) break;
                        code = XKeysymToKeycode(D, (nuint)symbol);
                        // Non-Latin keymaps can lack Latin symbols entirely.
                        if (code == 0) code = X11Keys.Evdev(value) + 8;
                        keys.Add(value, code);
                    }
                    Key(code, true);
                    break;
                case InputKind.KeyUp:
                    if (keys.TryGetValue(value, out int released))
                    {
                        keys.Remove(value);
                        if (!keys.ContainsValue(released)) Key(released, false);
                    }
                    break;
                case InputKind.Character:
                    Character((char)value);
                    break;
            }
            XFlush(D);
        }
        catch { Dispose(); throw; }
    }

    private void Move(DesktopInput e)
    {
        var area = display.Primary();
        int x = area.X + (e.X * (area.Width - 1) + 32767) / 65535;
        int y = area.Y + (e.Y * (area.Height - 1) + 32767) / 65535;
        Require(XTestFakeMotionEvent(D, display.Screen, x, y, 0) != 0);
    }

    private void Button(int button, bool down)
    {
        Require(XTestFakeButtonEvent(D, button, down ? 1 : 0, 0) != 0);
        if (down) buttons.Add(button);
        else buttons.Remove(button);
    }

    private void Key(int code, bool down) => Require(XTestFakeKeyEvent(D, code, down ? 1 : 0, 0) != 0);

    // Text from a phone is not a virtual key. Look up the active XKB group,
    // respecting Caps Lock and Shift, without rewriting the system keymap.
    private void Character(char unit)
    {
        char previous = high;
        high = default;
        if (char.IsHighSurrogate(unit)) { high = unit; return; }
        int scalar = char.IsSurrogatePair(previous, unit) ? char.ConvertToUtf32(previous, unit) : unit;
        if (X11Keys.Unicode(scalar) == 0) return;
        Require(XkbGetState(D, CoreKeyboard, out var state) == 0);
        int groupAndMods = (state.Group << 13) | state.Modifiers;
        int shift = XKeysymToKeycode(D, 0xffe1);
        for (int extra = 0; extra <= 1; extra++)
        {
            if (extra != 0 && ((state.Modifiers & 1) != 0 || shift == 0)) break;
            for (int k = 8; k <= 255; k++)
            {
                if (XkbLookupKeySym(D, (byte)k, groupAndMods | extra, out _, out nuint symbol) == 0 ||
                    xkb_keysym_to_utf32((uint)symbol) != scalar || keys.ContainsValue(k)) continue;
                if (extra != 0) Key(shift, true);
                try
                {
                    Key(k, true);
                    Key(k, false);
                }
                finally { if (extra != 0) Key(shift, false); }
                return;
            }
        }
    }

    private void Release()
    {
        foreach (int b in buttons) XTestFakeButtonEvent(D, b, 0, 0);
        foreach (int key in keys.Values) XTestFakeKeyEvent(D, key, 0, 0);
        buttons.Clear();
        keys.Clear();
        scroll = 0;
        high = default;
        XFlush(D);
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        try { Release(); }
        finally { display.Dispose(); }
    }

    // Prefix of XkbStateRec followed by space for the remaining state fields.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct KeyboardState
    {
        [FieldOffset(0)] public byte Group;
        [FieldOffset(6)] public byte Modifiers;
    }

    [DllImport(Test)] private static extern int XTestQueryExtension(nint d, out int ev, out int error, out int major, out int minor);
    [DllImport(Test)] private static extern int XTestFakeButtonEvent(nint d, int button, int pressed, nuint delay);
    [DllImport(Test)] private static extern int XTestFakeKeyEvent(nint d, int key, int pressed, nuint delay);
    [DllImport(Test)] private static extern int XTestFakeMotionEvent(nint d, int screen, int x, int y, nuint delay);
    [DllImport(Xlib)] private static extern int XFlush(nint d);
    [DllImport(Xlib)] private static extern byte XKeysymToKeycode(nint d, nuint symbol);
    [DllImport(Xlib)] private static extern int XkbGetState(nint d, int device, out KeyboardState state);
    [DllImport(Xlib)] private static extern int XkbLookupKeySym(nint d, byte code, int state, out uint consumed, out nuint symbol);
    [DllImport("libxkbcommon.so.0")] private static extern uint xkb_keysym_to_utf32(uint symbol);
}
