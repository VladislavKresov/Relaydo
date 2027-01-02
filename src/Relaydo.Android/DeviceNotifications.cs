using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Relaydo.Core;
using Permission = Android.Content.PM.Permission;

namespace Relaydo.Android;

/// Local notifications for events delivered by the existing paired-device connection.
/// Notification taps are navigation only. Approval stays in the activity and Android picker.
internal static class DeviceNotifications
{
    private const int Request = 5484;
    private const string Messages = "relaydo.messages";
    private const string Requests = "relaydo.requests";
    private const string Asked = "asked-notification-permission";
    private static readonly Handler Main = new(Looper.MainLooper!);
    // MainActivity is exported for QR links. Only accept notification routes from this process.
    private static readonly string OpenAction = "com.relaydo.app.OPEN." + Guid.NewGuid().ToString("N");
    private static bool asked;

    internal static void Attach(Context app, AppRuntime runtime)
    {
        runtime.Node.PairingCompleted += (_,_) => Main.Post(AskOnce);
        runtime.Notifications.Received += (_,notice) =>
        {
            // Give an already authorized spectator a chance to join an active projection.
            // If Android still needs consent, the decision remains pending.
            if (notice.AutoApproved) Main.PostDelayed(() => Show(app,notice),200);
            else Main.Post(() => Show(app,notice));
        };
    }

    internal static void AskOnce()
    {
        if (asked || !OperatingSystem.IsAndroidVersionAtLeast(33) ||
            ConnectedDeviceService.Visible is not { IsFinishing:false, IsDestroyed:false } activity ||
            !MainActivity.IsFocused || !ConnectedDeviceService.Paired) return;
        asked = true;
        try
        {
            var preferences = activity.GetSharedPreferences("alerts", FileCreationMode.Private)!;
            if (preferences.GetBoolean(Asked,false)) return;
            if (activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
                activity.RequestPermissions([global::Android.Manifest.Permission.PostNotifications],Request);
            preferences.Edit()!.PutBoolean(Asked,true)!.Apply();
        }
        catch (Exception ex) { Log(ex); }
    }

    private static async void Show(Context context, AppNotification notice)
    {
        // The activity can be started but no longer focused during a switch to Home.
        if ((ConnectedDeviceService.Visible != null && MainActivity.IsFocused) || notice.Ended?.IsCompleted == true) return;
        try
        {
            var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
            if (!manager.AreNotificationsEnabled()) return;
            bool message = notice.Kind == NotificationKind.Message;
            string channelId = message ? Messages : Requests;
            string channelTitle = message ? Locale.Text("Сообщения","Messages") : Locale.Text("Запросы","Requests");
            using var channel = new NotificationChannel(channelId,channelTitle,
                message ? NotificationImportance.Default : NotificationImportance.High);
            manager.CreateNotificationChannel(channel);
            if (manager.GetNotificationChannel(channelId)?.Importance == NotificationImportance.None) return;

            string title = notice.Kind switch
            {
                NotificationKind.Message => Locale.Text("Новое сообщение","New message"),
                NotificationKind.Pairing => Locale.Text("Запрос на сопряжение","Pairing request"),
                NotificationKind.Desktop => Locale.Text("Запрос показа экрана","Screen sharing request"),
                _ => Locale.Text("Запрос доступа","Access request")
            };
            // Distinct intents per request, one replaceable notification per conversation.
            using var open = new Intent(context,typeof(MainActivity)).SetAction(OpenAction)
                .AddCategory(notice.Id)
                .PutExtra("device",notice.DeviceId)
                .PutExtra("kind",(int)notice.Kind);
            using var tap = PendingIntent.GetActivity(context,Request,open,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            using var builder = new Notification.Builder(context,channelId)
                .SetSmallIcon(Resource.Drawable.relaydo_status)
                .SetColor(Color.ParseColor("#275DF5").ToArgb())
                .SetContentTitle(title)
                .SetContentText(notice.Name)
                .SetCategory(message ? Notification.CategoryMessage : Notification.CategoryEvent)
                .SetVisibility(NotificationVisibility.Private)
                .SetAutoCancel(true)
                .SetOnlyAlertOnce(message)
                .SetContentIntent(tap);
            if (!message) builder.SetTimeoutAfter(90000); // Backstop if Android kills the process.
            using var notification = builder.Build();
            manager.Notify(notice.Id,Request,notification);
            if (notice.Ended is { } ended)
            {
                try { await ended.ConfigureAwait(false); }
                finally { manager.Cancel(notice.Id,Request); }
            }
        }
        catch (Exception ex) { Log(ex); }
    }

    internal static void Open(Intent? intent)
    {
        if (intent?.Action != OpenAction || intent.GetStringExtra("device") is not { } device) return;
        var kind = (NotificationKind)intent.GetIntExtra("kind",-1);
        if (!Enum.IsDefined(kind)) return;
        Main.Post(() => AppRuntime.Current?.Notifications.Open(kind,device));
    }

    private static void Log(Exception ex) =>
        global::Android.Util.Log.Warn("Relaydo", "Notification: " + ex.GetType().Name);
}
