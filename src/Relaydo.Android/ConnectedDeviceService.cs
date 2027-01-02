using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Widget;
using Microsoft.FSharp.Core;
using Relaydo.Core;
using Permission = Android.Content.PM.Permission;

namespace Relaydo.Android;

/// User-requested, process-local connection to paired devices. No boot receiver,
/// automatic restart, wake lock or second network loop. State changes run on the main looper.
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class ConnectedDeviceService : Service
{
    internal const int Request = 5483;
    private const string Channel = "relaydo.connections";
    private static readonly Handler Main = new(Looper.MainLooper!);
    private static MainActivity? visible;
    internal static MainActivity? Visible => visible;
    private static volatile string? requested;
    private static bool waitingForPermission;
    private static ConnectedDeviceService? running;
    private Events? events;

    internal static bool IsEnabled() => requested != null;

    internal static void Started(MainActivity activity)
    {
        visible = activity;
        BackgroundMode.SetVisible(true);
        if (running != null && !CanNotify(activity)) Disable(NotificationsRequired);
        else UpdateNetwork();
    }

    internal static void Stopped(MainActivity activity)
    {
        if (visible != activity) return;
        visible = null;
        BackgroundMode.SetVisible(false);
        if (waitingForPermission) Disable();
        else UpdateNetwork();
    }

    private static void UpdateNetwork() =>
        AppRuntime.Current?.Node.SetBackgroundMode(visible == null, running != null);

    internal static bool Paired => AppRuntime.Current?.Peers.All.Any(peer => !peer.RevokedByPeer) == true;

    private static string NotificationsRequired => Locale.Text(
        "Разрешите уведомления Relaydo и включите канал «Фоновая связь» в настройках Android.",
        "Allow Relaydo notifications and enable the Background connection channel in Android settings.");

    private static string PairFirst => Locale.Text(
        "Сначала выполните сопряжение хотя бы с одним устройством.",
        "Pair at least one device first.");

    private static NotificationManager Notifications(Context context) =>
        (NotificationManager)context.GetSystemService(NotificationService)!;

    private static bool CanNotify(Context context)
    {
        var manager = Notifications(context);
        return manager.AreNotificationsEnabled() &&
            manager.GetNotificationChannel(Channel)?.Importance != NotificationImportance.None;
    }

    internal static void SetEnabled(bool enable)
    {
        if (Looper.MyLooper() == Looper.MainLooper) Toggle(enable);
        else Main.Post(() => Toggle(enable));
    }

    private static void Toggle(bool enable)
    {
        if (!enable) { Disable(); return; }
        if (requested != null) return;
        if (visible is not { IsFinishing: false, IsDestroyed: false } activity)
        {
            Disable();
            return;
        }
        if (!Paired) { Disable(PairFirst); return; }
        requested = Guid.NewGuid().ToString("N");
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                waitingForPermission = true;
                activity.RequestPermissions([global::Android.Manifest.Permission.PostNotifications],Request);
            }
            else StartFrom(activity);
        }
        catch (Exception ex) { Failed(ex); }
    }

    internal static void PermissionResult(MainActivity activity, Permission[] grants)
    {
        if (!waitingForPermission || visible != activity) return;
        waitingForPermission = false;
        if (grants.Length != 1 || grants[0] != Permission.Granted)
        {
            Disable(NotificationsRequired);
            return;
        }
        try { StartFrom(activity); }
        catch (Exception ex) { Failed(ex); }
    }

    private static void StartFrom(MainActivity activity)
    {
        if (!CanNotify(activity)) { Disable(NotificationsRequired); return; }
        using var start = new Intent(activity,typeof(ConnectedDeviceService)).PutExtra("session",requested);
        if (activity.StartForegroundService(start) == null)
            throw new InvalidOperationException("No connection service component");
    }

    private static void Failed(Exception ex)
    {
        global::Android.Util.Log.Warn("Relaydo", "Connection service: " + ex.GetType().Name);
        Disable(Locale.Text("Android не разрешил фоновую связь. Откройте Relaydo и попробуйте ещё раз.",
            "Android could not start the background connection. Open Relaydo and try again."));
    }

    private static void Disable(string? message = null)
    {
        requested = null;
        waitingForPermission = false;
        if (running is { } service)
        {
            service.Detach();
            service.StopSelf();
        }
        UpdateNetwork();
        BackgroundMode.Refresh();
        if (message != null && visible != null)
            Toast.MakeText(visible,message,ToastLength.Long)?.Show();
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        // Never start from a stale intent or after a cancelled permission request.
        if (requested is not { } session || intent?.GetStringExtra("session") != session || running != null)
        {
            if (running == null) StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        try
        {
            if (!Paired || !CanNotify(this))
            {
                Disable(!Paired ? PairFirst : NotificationsRequired);
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            string stop = "com.relaydo.app.STOP_CONNECTION." + session;
            var receiver = new Events(this,stop);
            using var filter = new IntentFilter(stop);
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                filter.AddAction(NotificationManager.ActionAppBlockStateChanged!);
                filter.AddAction(NotificationManager.ActionNotificationChannelBlockStateChanged!);
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(receiver,filter,ReceiverFlags.NotExported);
            else RegisterReceiver(receiver,filter);
            events = receiver;
            var notification = Indicator(stop);
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(Request,notification,ForegroundService.TypeConnectedDevice);
            else StartForeground(Request,notification);
            running = this;
            AppRuntime.Current!.Peers.Changed += OnPeersChanged;
            Locale.Changed.AddHandler(OnLanguageChanged);
            UpdateNetwork();
            BackgroundMode.Refresh();
        }
        catch (Exception ex)
        {
            Failed(ex);
            StopSelf(startId);
        }
        return StartCommandResult.NotSticky;
    }

    private Notification Indicator(string action)
    {
        var manager = Notifications(this);
        using var channel = new NotificationChannel(Channel,
            Locale.Text("Фоновая связь","Background connection"),NotificationImportance.Low);
        channel.SetShowBadge(false);
        manager.CreateNotificationChannel(channel);
        const PendingIntentFlags flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        using var end = new Intent(action).SetPackage(PackageName);
        var stop = PendingIntent.GetBroadcast(this,Request,end,flags);
        using var open = new Intent(this,typeof(MainActivity));
        var builder = new Notification.Builder(this,Channel)
            .SetSmallIcon(Resource.Drawable.relaydo_status)
            .SetColor(Color.ParseColor("#275DF5").ToArgb())
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetContentTitle(Locale.Text("Relaydo · На связи","Relaydo · Staying connected"))
            .SetContentText(Locale.Text("Фоновая связь с сопряжёнными устройствами","Background connection to paired devices"))
            .SetContentIntent(PendingIntent.GetActivity(this,Request,open,flags))
            .SetDeleteIntent(stop)
            .AddAction(new Notification.Action.Builder((global::Android.Graphics.Drawables.Icon?)null,
                Locale.Text("Остановить","Stop"),stop).Build());
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
        return builder.Build();
    }

    private sealed class Events(ConnectedDeviceService owner, string stop) : BroadcastReceiver
    {
        internal readonly string Stop = stop;

        public override void OnReceive(Context? context, Intent? intent)
        {
            if (running == owner && (intent?.Action == Stop || !CanNotify(owner))) Disable();
        }
    }

    private void OnPeersChanged(object? sender, Unit? args) =>
        Main.Post(() => { if (running == this && !Paired) Disable(); });

    private void OnLanguageChanged(object? sender, Unit? args) =>
        Main.Post(() =>
        {
            if (running != this || events == null) return;
            try { Notifications(this).Notify(Request,Indicator(events.Stop)); }
            catch (Exception ex) { Failed(ex); }
        });

    private void Detach()
    {
        if (events != null)
        {
            UnregisterReceiver(events);
            events.Dispose();
            events = null;
        }
        if (running != this) return;
        running = null;
        AppRuntime.Current!.Peers.Changed -= OnPeersChanged;
        Locale.Changed.RemoveHandler(OnLanguageChanged);
        StopForeground(StopForegroundFlags.Remove);
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        if (running == this) Disable();
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        if (running == this)
        {
            requested = null;
            Detach();
            UpdateNetwork();
            BackgroundMode.Refresh();
        }
        else Detach();
        base.OnDestroy();
    }
}
