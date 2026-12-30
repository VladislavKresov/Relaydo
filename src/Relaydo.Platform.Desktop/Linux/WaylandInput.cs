using System;
using System.Collections.Generic;
using Relaydo.Core;
using Tmds.DBus.Protocol;

namespace Relaydo.Platform.Desktop.Linux;

internal sealed partial class WaylandPortal
{
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private char _highSurrogate;
    private int _wheel;

    // These are Notify calls on this specific, user-approved portal session.
    // Motion uses compositor coordinates, which may differ from PipeWire pixels.
    private void Notify(string method, int value, bool pressed, ushort x = 0, ushort y = 0)
    {
        using var writer = _bus.GetMessageWriter();
        string suffix = method switch
        {
            "NotifyPointerMotionAbsolute" => "udd",
            "NotifyPointerAxisDiscrete" => "ui",
            _ => "iu"
        };
        writer.WriteMethodCallHeader(_destination, Root, Remote, method, "oa{sv}" + suffix, MessageFlags.NoReplyExpected);
        writer.WriteObjectPath(_session);
        var options = writer.WriteDictionaryStart();
        writer.WriteDictionaryEnd(options);
        if (suffix == "udd")
        {
            writer.WriteUInt32(Node);
            writer.WriteDouble((Width - 1) * (double)x / ushort.MaxValue);
            writer.WriteDouble((Height - 1) * (double)y / ushort.MaxValue);
        }
        else if (suffix == "ui")
        {
            writer.WriteUInt32(0); // Vertical.
            writer.WriteInt32(value);
        }
        else
        {
            writer.WriteInt32(value);
            writer.WriteUInt32(pressed ? 1u : 0u);
        }
        if (!_bus.TrySendMessage(writer.CreateMessage())) throw new InvalidOperationException("The portal connection closed.");
    }

    internal void Release()
    {
        foreach (int code in _buttons) Notify("NotifyPointerButton", code, false);
        foreach (int code in _keys) Notify("NotifyKeyboardKeycode", code, false);
        _buttons.Clear();
        _keys.Clear();
        _highSurrogate = default;
        _wheel = 0;
    }

    internal void Apply(DesktopInput input)
    {
        var kind = input.Kind;
        int value = input.Value;
        if (kind != InputKind.Character) _highSurrogate = default;
        if (kind is InputKind.Move or InputKind.Down or InputKind.Up or InputKind.Wheel)
            Notify("NotifyPointerMotionAbsolute", 0, false, input.X, input.Y);
        switch (kind)
        {
            case InputKind.Reset:
                Release();
                break;
            case InputKind.Down:
            case InputKind.Up:
                int button = value switch { 1 => 0x110, 2 => 0x111, 3 => 0x112, _ => 0 };
                bool down = kind == InputKind.Down;
                if (button != 0 && (down ? _buttons.Add(button) : _buttons.Remove(button)))
                    Notify("NotifyPointerButton", button, down);
                break;
            case InputKind.Wheel:
                _wheel -= (short)value;
                if (Math.Abs(_wheel) >= 120)
                {
                    Notify("NotifyPointerAxisDiscrete", _wheel / 120, false);
                    _wheel %= 120;
                }
                break;
            case InputKind.KeyDown:
            case InputKind.KeyUp:
                int code = X11Keys.Evdev(value);
                bool pressed = kind == InputKind.KeyDown;
                if (code > 0 && (pressed ? _keys.Add(code) : _keys.Remove(code)))
                    Notify("NotifyKeyboardKeycode", code, pressed);
                break;
            case InputKind.Character:
                char ch = (char)value;
                if (char.IsHighSurrogate(ch))
                {
                    _highSurrogate = ch;
                    return;
                }
                int scalar = char.IsLowSurrogate(ch) && _highSurrogate != 0
                    ? char.ConvertToUtf32(_highSurrogate, ch) : value;
                _highSurrogate = default;
                int symbol = X11Keys.Unicode(scalar);
                if (symbol > 0)
                {
                    Notify("NotifyKeyboardKeysym", symbol, true);
                    Notify("NotifyKeyboardKeysym", symbol, false);
                }
                break;
        }
    }
}
