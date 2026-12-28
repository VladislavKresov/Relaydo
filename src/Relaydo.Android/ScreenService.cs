using System;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Display;
using Android.Media;
using Android.Media.Projection;
using Android.OS;
using Android.Views;
using Microsoft.FSharp.Core;
using Relaydo.Core;
using SkiaSharp;

namespace Relaydo.Android;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaProjection)]
public sealed class ScreenService : Service
{
    private const int Request = 5482;
    private const string Channel = "relaydo.screen";
    private const string End = "com.relaydo.app.STOP_SCREEN";
    private static volatile MainActivity? foreground;
    private static ScreenShare? pending;
    private static ScreenShare? selecting;
    private static volatile ScreenService? current;
    private static AlertDialog? prompt;
    private static string? nonce;
    private readonly object gate = new();
    private ScreenShare? share;
    private MediaProjection? projection;
    private VirtualDisplay? display;
    private ImageReader? reader;
    private ProjectionCallback? callback;
    private int width, height;
    private int screenWidth, screenHeight;
    private byte[]? last;

    internal static void Attach(RemoteDesktopService service)
    {
        service.EnableControl(FuncConvert.FromAction<ScreenShare>(Invite),
            FuncConvert.FromFunc<byte[]>(() => Active.Jpeg()));
        service.SetFullHD(() => Active.Encoder(),() => Active.Jpeg());
        service.OpenControlSettings = () =>
        {
            if (foreground is not { } activity) return;
            try { activity.StartActivity(new Intent(global::Android.Provider.Settings.ActionAccessibilitySettings)); }
            catch (ActivityNotFoundException)
            {
                global::Android.Widget.Toast.MakeText(activity,"Откройте настройки специальных возможностей Android.",
                    global::Android.Widget.ToastLength.Long)?.Show();
            }
        };
        service.SetEncoder(() => Active.Encoder());
        service.SetDecoder((w,h) => new PhoneDecoder(w,h));
    }

    private static ScreenService Active => current ?? throw new InvalidOperationException("Показ экрана остановлен");
    internal static void Resume(MainActivity activity) => foreground = activity;
    internal static void Pause(MainActivity activity)
    {
        if (foreground == activity) foreground = null;
    }

    private static void Invite(ScreenShare request)
    {
        var activity = foreground;
        if (activity == null || !MainActivity.IsFocused)
            throw new InvalidOperationException("Откройте Relaydo на телефоне и повторите запрос.");
        if (request.Control && !RemoteGestures.Available)
            throw new InvalidOperationException("На телефоне откройте «Ещё» → «Специальные возможности», включите службу Relaydo и повторите запрос.");
        activity.RunOnUiThread(async () =>
        {
            if (request.Ended.IsCompleted || activity != foreground || selecting != null || current != null)
            {
                request.Stop();
                return;
            }
            pending = request;
            try
            {
                var warning = request.Control
                    ? "Пользователь увидит весь экран, сможет нажимать кнопки, открывать приложения и вводить текст. Подтверждайте только знакомое устройство. Показ можно остановить в уведомлении Relaydo."
                    : "Будет видно выбранное окно или весь экран, включая уведомления. Управление недоступно.";
                var dlg = new AlertDialog.Builder(activity)
                    .SetTitle(request.Control ? "Разрешить управление телефоном?" : "Показать экран устройства?")!
                    .SetMessage($"{request.Name}\nКод устройства  {Relaydo.ViewModels.Format.shortId(request.DeviceId)}\n\n{warning}")!
                    .SetNegativeButton("Отклонить", (_,_) => request.Stop())!
                    .SetPositiveButton(request.Control ? "Разрешить управление" : "Продолжить", (_,_) =>
                    {
                        if (request.Ended.IsCompleted || pending != request) return;
                        try
                        {
                            selecting = request;
                            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                                activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
                                activity.RequestPermissions([global::Android.Manifest.Permission.PostNotifications], Request);
                            else Select(activity);
                        }
                        catch { selecting = null; request.Stop(); }
                    })!.Create()!;
                prompt = dlg;
                dlg.CancelEvent += (_,_) => request.Stop();
                dlg.Show();
                await request.Ended.ConfigureAwait(false);
                activity.RunOnUiThread(() =>
                {
                    if (pending == request)
                    {
                        pending = null;
                        nonce = null;
                        prompt?.Dismiss();
                        prompt = null;
                    }
                    if (current?.share == request) current.Shutdown();
                });
            }
            catch { request.Stop(); }
        });
    }

    internal static void Select(MainActivity activity)
    {
        if (selecting == null || selecting.Ended.IsCompleted) { selecting = null; return; }
        try
        {
            var manager = (MediaProjectionManager)activity.GetSystemService(MediaProjectionService)!;
            var intent = selecting.Control && OperatingSystem.IsAndroidVersionAtLeast(34)
                ? manager.CreateScreenCaptureIntent(MediaProjectionConfig.CreateConfigForDefaultDisplay())
                : manager.CreateScreenCaptureIntent();
            activity.StartActivityForResult(intent, Request);
        }
        catch { selecting.Stop(); selecting = null; }
    }

    internal static void ResultReceived(MainActivity activity, int code, Result result, Intent? data)
    {
        if (code != Request) return;
        var request = selecting;
        selecting = null;
        if (request == null || request != pending || request.Ended.IsCompleted) return;
        if (result != Result.Ok || data == null) { request.Stop(); return; }
        try
        {
            nonce = Guid.NewGuid().ToString();
            var intent = new Intent(activity, typeof(ScreenService));
            intent.PutExtra("session", nonce);
            intent.PutExtra("capture", data);
            activity.StartForegroundService(intent);
        }
        catch { request.Stop(); }
    }

    private Notification Indicator()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, "Показ экрана", NotificationImportance.Default));
        var end = new Intent(this, typeof(ScreenService)).SetAction(End).PutExtra("session", nonce);
        var stop = PendingIntent.GetService(this, Request, end, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        return new Notification.Builder(this, Channel)
            .SetSmallIcon(Resource.Drawable.icon)
            .SetOngoing(true)
            .SetContentTitle(share!.Control ? "Relaydo · Удалённое управление" : "Relaydo · Идёт показ экрана")
            .SetContentText(share!.Name)
            .AddAction(new Notification.Action.Builder((global::Android.Graphics.Drawables.Icon?)null,"Остановить",stop).Build())
            .Build();
    }

    public override IBinder? OnBind(Intent? intent) => null;
    public override void OnTaskRemoved(Intent? rootIntent)
    {
        Shutdown();
        base.OnTaskRemoved(rootIntent);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == End)
        {
            if (intent.GetStringExtra("session") == nonce) Shutdown();
            if (current == null) StopSelf();
            return StartCommandResult.NotSticky;
        }
        if (current != null) return StartCommandResult.NotSticky;
        try
        {
            if (nonce == null || intent?.GetStringExtra("session") != nonce || pending == null || pending.Ended.IsCompleted)
                throw new InvalidOperationException();
            share = pending;
            current = this;
            var notification = Indicator();
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(Request, notification, ForegroundService.TypeMediaProjection);
            else StartForeground(Request, notification);
#pragma warning disable CA1422
            using var data = (Intent)intent.GetParcelableExtra("capture")!;
#pragma warning restore CA1422
            var manager = (MediaProjectionManager)GetSystemService(MediaProjectionService)!;
            projection = manager.GetMediaProjection((int)Result.Ok, data) ?? throw new InvalidOperationException();
            callback = new ProjectionCallback(this);
            projection.RegisterCallback(callback, new Handler(Looper.MainLooper!));
            var metrics = Resources!.DisplayMetrics!;
            var activity = foreground ?? throw new InvalidOperationException();
            var windows = activity.WindowManager!;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bounds = windows.MaximumWindowMetrics!.Bounds;
                screenWidth = bounds.Width();
                screenHeight = bounds.Height();
            }
            else
            {
                using var size = new Point();
                windows.DefaultDisplay!.GetRealSize(size);
                screenWidth = size.X;
                screenHeight = size.Y;
            }
            var scale = Math.Min(1, Math.Min((share.FullHD ? 1920.0 : 1280.0)/Math.Max(screenWidth,screenHeight),
                                             (share.FullHD ? 1080.0 : 800.0)/Math.Min(screenWidth,screenHeight)));
            width = Math.Max(16, (int)Math.Round(screenWidth*scale) & ~1);
            height = Math.Max(16, (int)Math.Round(screenHeight*scale) & ~1);
            reader = ImageReader.NewInstance(width,height,(ImageFormatType)Format.Rgba8888,3);
            display = projection.CreateVirtualDisplay("Relaydo",width,height,(int)metrics.DensityDpi,
                (DisplayFlags)16 /* VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR */,reader!.Surface,null,null) ?? throw new InvalidOperationException();
            var dlg = new AlertDialog.Builder(activity)
                .SetTitle(share.Control ? "Идёт удалённое управление" : "Идёт показ экрана")!
                .SetMessage(share.Name + "\nМожно свернуть Relaydo и открыть нужное приложение.")!
                .SetPositiveButton("Остановить", (_,_) => Shutdown())!.Create()!;
            dlg.CancelEvent += (_,_) => Shutdown();
            prompt = dlg;
            dlg.Show();
            Check();
            var approved = share.Control
                ? share.ApproveControl(RemoteGestures.Begin(share,screenWidth,screenHeight,Check))
                : share.Approve();
            if (!approved) Shutdown();
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("Relaydo", "Screen start: " + ex.GetType().Name + " " + ex.Message);
            Shutdown();
        }
        return StartCommandResult.NotSticky;
    }

    private sealed class ProjectionCallback(ScreenService owner) : MediaProjection.Callback
    {
        public override void OnStop() => owner.Shutdown();
        public override void OnCapturedContentResize(int width, int height)
        {
            // A cropped app or a changed orientation cannot be mapped to this input surface.
            if (owner.share?.Control == true && (width != owner.screenWidth || height != owner.screenHeight))
                owner.Shutdown();
        }
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (newConfig != null && share?.Control == true && (screenWidth > screenHeight) !=
            (newConfig.Orientation == global::Android.Content.Res.Orientation.Landscape)) Shutdown();
    }

    private void Check()
    {
        if (current != this || share == null || share.Ended.IsCompleted ||
            ((KeyguardManager)GetSystemService(KeyguardService)!).IsKeyguardLocked ||
            !((PowerManager)GetSystemService(PowerService)!).IsInteractive)
            throw new InvalidOperationException("Телефон заблокирован или показ экрана остановлен.");
    }

    private IDesktopEncoder Encoder()
    {
        lock (gate)
        {
            Check();
            return new PhoneEncoder(width,height, surface =>
            {
                lock (gate)
                {
                    if (current == this && display != null) display.Surface = surface ?? reader!.Surface;
                }
            },Check);
        }
    }

    private byte[] Jpeg()
    {
        lock (gate)
        {
            Check();
            for (int attempt=0; attempt<100; attempt++)
            {
                using var image = reader!.AcquireLatestImage();
                if (image == null)
                {
                    if (last != null) return last;
                    Thread.Sleep(10);
                    continue;
                }
                try
                {
                    using var plane = image.GetPlanes()![0];
                    using var buf = plane.Buffer!;
                    if (plane.PixelStride != 4 || plane.RowStride < width*4 ||
                        buf.Remaining() < (height-1)*plane.RowStride+width*4) throw new InvalidOperationException();
                    var bytes = new byte[buf.Remaining()];
                    buf.Get(bytes);
                    using var pixels = SKData.CreateCopy(bytes);
                    using var frame = SKImage.FromPixels(new SKImageInfo(width,height,SKColorType.Rgba8888,SKAlphaType.Opaque),
                        pixels,plane.RowStride);
                    for (int quality=84;quality>=12;quality-=18)
                    {
                        using var jpg = frame.Encode(SKEncodedImageFormat.Jpeg,quality);
                        if (jpg is { Size: > 0 and <= 524288 }) return last = jpg.ToArray();
                    }
                }
                // Disposing the JNI wrapper alone does not return the buffer to ImageReader.
                finally { image.Close(); }
                break;
            }
            throw new InvalidOperationException("Нет кадра Android");
        }
    }

    private void Shutdown()
    {
        share?.Stop();
        lock (gate)
        {
            if (current == this) current = null;
            display?.Release();
            display = null;
            reader?.Close();
            reader = null;
            last = null;
            if (projection != null)
            {
                if (callback != null) projection.UnregisterCallback(callback);
                projection.Stop();
                projection = null;
            }
        }
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnDestroy()
    {
        if (current == this) Shutdown();
        base.OnDestroy();
    }
}
