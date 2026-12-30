using System;
using System.Collections.Generic;
using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using AccessibilityEvent = Android.Views.Accessibility.AccessibilityEvent;
using Relaydo.Core;

namespace Relaydo.Android;

/// Enabled manually in Android settings. No window-content access, key filtering or
/// accessibility event subscriptions. An approved ScreenShare owns the input adapter.
[Service(Label = "@string/remote_gestures_label", Exported = true,
    Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE")]
[IntentFilter(["android.accessibilityservice.AccessibilityService"])]
[MetaData("android.accessibilityservice", Resource = "@xml/remote_gestures")]
public sealed class RemoteGestures : AccessibilityService
{
    private static volatile RemoteGestures? connected;
    private static readonly Handler Main = new(Looper.MainLooper!);
    private PhoneInput? active;
    internal static bool Available => connected != null;

    public override void OnAccessibilityEvent(AccessibilityEvent? e) { }
    public override void OnInterrupt() => active?.Stop();
    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();
        connected = this;
    }

    private void Disconnect()
    {
        if (connected == this) connected = null;
        active?.Stop();
    }

    public override bool OnUnbind(Intent? intent)
    {
        Disconnect();
        return base.OnUnbind(intent);
    }

    public override void OnDestroy()
    {
        Disconnect();
        base.OnDestroy();
    }

    internal static IDesktopInput Begin(ScreenShare session, int width, int height, Action verify)
    {
        var owner = connected ?? throw new InvalidOperationException("Служба управления отключена.");
        if (!session.Control || session.Ended.IsCompleted || owner.active != null)
            throw new InvalidOperationException("Нет нового подтверждения управления.");
        var sink = new PhoneInput(owner,session,width,height,verify);
        owner.active = sink;
        owner.SetEditor(true);
        return sink;
    }

    private void SetEditor(bool enabled)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        try
        {
            var service = ServiceInfo!;
            if (enabled) service.Flags |= AccessibilityServiceFlags.FlagInputMethodEditor;
            else service.Flags &= ~AccessibilityServiceFlags.FlagInputMethodEditor;
            SetServiceInfo(service);
        }
        catch (Java.Lang.RuntimeException) { /* Gestures still work without an input connection. */ }
    }

    private sealed class PhoneInput(RemoteGestures owner, ScreenShare session, int width, int height,
                                    Action verify) : IDesktopInput
    {
        private volatile bool disposed;
        private int button;
        private long started;
        private readonly List<(float X,float Y)> points = new();
        private bool alt;
        public void Stop() => session.Stop();

        public void Dispose()
        {
            disposed = true;
            Main.Post(() =>
            {
                if (owner.active != this) return;
                owner.active = null;
                owner.SetEditor(false);
            });
        }

        public void Apply(DesktopInput e)
        {
            if (disposed || session.Ended.IsCompleted) return;
            Main.Post(() =>
            {
                if (disposed || session.Ended.IsCompleted || owner.active != this || connected != owner) return;
                try
                {
                    verify();
                    Handle(e);
                }
                catch { Stop(); }
            });
        }

        private void Handle(DesktopInput e)
        {
            float x=e.X*(width-1)/65535f, y=e.Y*(height-1)/65535f;
            switch (e.Kind)
            {
                case InputKind.Reset:
                    points.Clear();
                    button = 0;
                    alt = false;
                    break;
                case InputKind.Down:
                    if (button != 0) return;
                    button = e.Value;
                    started = SystemClock.UptimeMillis();
                    points.Clear();
                    points.Add((x,y));
                    break;
                case InputKind.Move:
                    if (button == 1 && points.Count < 120) points.Add((x,y));
                    break;
                case InputKind.Up when button == e.Value:
                    if (button == 3) owner.PerformGlobalAction(GlobalAction.Back);
                    else
                    {
                        var duration = SystemClock.UptimeMillis()-started;
                        bool longPress = button == 2 || duration >= 500;
                        if (button == 1) points.Add((x,y));
                        Gesture(points, longPress, duration);
                    }
                    points.Clear();
                    button = 0;
                    break;
                case InputKind.Wheel when e.Value != 0:
                    float dy = Math.Sign((short)e.Value)*height*0.32f;
                    float center = Math.Clamp(y,height*0.24f,height*0.76f);
                    Gesture([(x,center-dy/2),(x,center+dy/2)],false,210);
                    break;
                case InputKind.KeyDown:
                case InputKind.KeyUp:
                    Key(e.Value,e.Kind == InputKind.KeyDown);
                    break;
                case InputKind.Character:
                    if (OperatingSystem.IsAndroidVersionAtLeast(33))
                        owner.InputMethod?.CurrentInputConnection?.CommitText(((char)e.Value).ToString(),1,null);
                    break;
            }
        }

        private void Gesture(List<(float X,float Y)> path, bool hold, long duration)
        {
            var start = path[0];
            bool swipe = path.Exists(p => Math.Abs(p.X-start.X)>6 || Math.Abs(p.Y-start.Y)>6);
            using var trace = new Path();
            trace.MoveTo(start.X,start.Y);
            if (swipe) foreach (var point in path) trace.LineTo(point.X,point.Y);
            long ms = swipe ? Math.Clamp(duration,100L,900L) : hold ? ViewConfiguration.LongPressTimeout+150L : 55L;
            using var stroke = new GestureDescription.StrokeDescription(trace,0,ms);
            using var builder = new GestureDescription.Builder();
            builder.AddStroke(stroke);
            using var gesture = builder.Build();
            owner.DispatchGesture(gesture!,null,null);
        }

        private void Key(int code,bool down)
        {
            if (code is 18 or 164 or 165) { alt = down; return; }
            GlobalAction? action = code switch
            {
                27 => GlobalAction.Back,
                36 or 91 or 92 => GlobalAction.Home,
                93 => GlobalAction.Recents,
                9 when alt => GlobalAction.Recents,
                112 => GlobalAction.Notifications,
                113 => GlobalAction.QuickSettings,
                _ => null
            };
            if (action.HasValue)
            {
                if (down) owner.PerformGlobalAction(action.Value);
                return;
            }
            if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
            var key = code switch
            {
                8 => Keycode.Del, 9 => Keycode.Tab, 13 => Keycode.Enter, 32 => Keycode.Space,
                37 => Keycode.DpadLeft, 38 => Keycode.DpadUp, 39 => Keycode.DpadRight, 40 => Keycode.DpadDown,
                46 => Keycode.ForwardDel, 160 or 161 => Keycode.ShiftLeft,
                >= 65 and <= 90 => Keycode.A + (code-65),
                >= 48 and <= 57 => Keycode.Num0 + (code-48),
                _ => Keycode.Unknown
            };
            if (key == Keycode.Unknown) return;
            using var ev = new KeyEvent(down ? KeyEventActions.Down : KeyEventActions.Up,key);
            owner.InputMethod?.CurrentInputConnection?.SendKeyEvent(ev);
        }
    }
}
