using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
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
    private static RemoteDesktopService? desktop;
    private static bool remember;
    private AlertDialog? indicator;
    private static string? nonce;
    private readonly object gate = new();
    private readonly List<ScreenShare> viewers = new();
    private volatile bool multi;
    private MediaProjection? projection;
    private VirtualDisplay? display;
    private ImageReader? reader;
    private ProjectionCallback? callback;
    private int width, height;
    private int screenWidth, screenHeight;
    private readonly Dictionary<int,byte[]> cache = new();
    private SKImage? latest;

    internal static void Attach(RemoteDesktopService service)
    {
        desktop = service;
        service.SetAudioPlayer(() => new PhoneAudio());
        if (OperatingSystem.IsAndroidVersionAtLeast(29)) service.SetAudioCapture(() => Active.Audio());
        service.EnableControl(FuncConvert.FromAction<ScreenShare>(Invite),
            FuncConvert.FromFunc<byte[]>(() => Active.Jpeg(1280)));
        service.EnableInvitations(FuncConvert.FromAction<ScreenShare>(Invite));
        service.SetFullHD(() => Active.Encoder(1920),() => Active.Jpeg(1920));
        service.SetEconomy(() => Active.Encoder(854),() => Active.Jpeg(854));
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
        service.SetEncoder(() => Active.Encoder(1280));
        service.SetDecoder((w,h) => new PhoneDecoder(w,h));
    }

    private static ScreenService Active => current ?? throw new InvalidOperationException("Показ экрана остановлен");
    internal static void Resume(MainActivity activity) => foreground = activity;
    internal static void Pause(MainActivity activity)
    {
        if (foreground == activity) foreground = null;
    }

    internal static void RequestAccess(AccessInvitation invite)
    {
        var activity = foreground ?? throw new InvalidOperationException("Откройте Relaydo на телефоне.");
        activity.RunOnUiThread(async () =>
        {
            if (invite.Ended.IsCompleted || activity != foreground || pending != null) { invite.Reject(); return; }
            try
            {
                var always = AlwaysBox(activity);
                var dlg = new AlertDialog.Builder(activity)
                    .SetTitle("Запрос доступа")!
                    .SetMessage($"{invite.Name}\nКод устройства  {Relaydo.ViewModels.Format.shortId(invite.DeviceId)}\n\n{invite.Label}\n\nПраво сохранится до отзыва в карточке устройства.")!
                    .SetNegativeButton("Отклонить", (_,_) => invite.Reject())!
                    .SetPositiveButton("Выдать право", (_,_) => invite.Approve(always.Checked))!;
                if (invite.Desktop) dlg.SetView(always);
                var dialog = dlg.Create()!;
                dialog.CancelEvent += (_,_) => invite.Reject();
                dialog.Show();
                await invite.Ended.ConfigureAwait(false);
                activity.RunOnUiThread(() => dialog.Dismiss());
            }
            catch { invite.Reject(); }
        });
    }

    private static global::Android.Widget.CheckBox AlwaysBox(MainActivity activity) =>
        new(activity) { Text = "Разрешать всегда без запроса Relaydo" };

    private static void Invite(ScreenShare request)
    {
        var activity = foreground;
        if (activity == null && !(request.AutoApproved && current != null))
            throw new InvalidOperationException("Откройте Relaydo на телефоне и повторите запрос.");
        if (request.Control && !RemoteGestures.Available)
            throw new InvalidOperationException("На телефоне включите службу Relaydo в специальных возможностях и повторите запрос.");
        if (request.Control && current != null)
            throw new InvalidOperationException("Остановите текущий показ и начните с сеанса управления.");
        new Handler(Looper.MainLooper!).Post(async () =>
        {
            if (activity == null && current is { } host &&
                !((NotificationManager)host.GetSystemService(NotificationService)!).AreNotificationsEnabled())
            {
                request.Stop();
                return;
            }
            if (request.Ended.IsCompleted || selecting != null || pending != null ||
                (request.Control && current != null) || (current == null && (activity == null || activity != foreground || !MainActivity.IsFocused)))
            {
                request.Stop();
                return;
            }
            pending = request;
            IDisposable? pause = null;
            AlertDialog? prompt = null;
            try
            {
                void Accept(bool always)
                {
                    if (request.Ended.IsCompleted || pending != request) return;
                    try
                    {
                        if (current != null && !NeedsAudioPermission(current,request))
                        {
                            current.Join(request,always);
                            return;
                        }
                        if (activity == null || activity != foreground) { request.Stop(); return; }
                        remember = always;
                        selecting = request;
                        var permissions = new List<string>();
                        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                            activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
                            permissions.Add(global::Android.Manifest.Permission.PostNotifications);
                        if (NeedsAudioPermission(activity,request)) permissions.Add(global::Android.Manifest.Permission.RecordAudio);
                        if (permissions.Count > 0) activity.RequestPermissions(permissions.ToArray(),Request);
                        else Select(activity);
                    }
                    catch { selecting = null; request.Stop(); }
                }
                if (request.AutoApproved) Accept(false);
                else
                {
                    if (activity == null || activity != foreground) { request.Stop(); return; }
                    pause = desktop!.PauseInput();
                    string warning = request.Control
                        ? "Устройство увидит весь экран, сможет нажимать кнопки, открывать приложения и вводить текст."
                        : "Будет видно выбранное окно или весь экран. Управление недоступно.";
                    if (request.Audio) warning += " Также будет слышен системный звук. Для этого Android требует разрешение на запись звука. Микрофон не используется.";
                    if (request.NeedsPermission) warning += " Право сохранится. Без отметки ниже каждый сеанс нужно подтверждать.";
                    var always = AlwaysBox(activity);
                    prompt = new AlertDialog.Builder(activity)
                        .SetTitle(request.Control ? "Разрешить управление телефоном?" : "Показать экран устройства?")!
                        .SetMessage($"{request.Name}\nКод устройства  {Relaydo.ViewModels.Format.shortId(request.DeviceId)}\n\n{warning}\n\nAndroid подтверждает каждый новый показ отдельно.")!
                        .SetView(always)!
                        .SetNegativeButton("Отклонить", (_,_) => request.Stop())!
                        .SetPositiveButton("Продолжить", (_,_) => Accept(always.Checked))!.Create()!;
                    prompt.CancelEvent += (_,_) => request.Stop();
                    prompt.Show();
                }
                await request.Decided.ConfigureAwait(false);
            }
            catch { request.Stop(); }
            finally
            {
                new Handler(Looper.MainLooper!).Post(() =>
                {
                    pause?.Dispose();
                    prompt?.Dismiss();
                    if (pending == request) pending = null;
                    // Keep the system picker bound to the original request until its callback.
                });
            }
        });
    }

    private static bool NeedsAudioPermission(Context context, ScreenShare request) =>
        request.Audio && context.CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) != global::Android.Content.PM.Permission.Granted;

    internal static void Select(MainActivity activity)
    {
        if (selecting == null || selecting.Ended.IsCompleted) { selecting = null; return; }
        try
        {
            if (NeedsAudioPermission(activity,selecting)) throw new InvalidOperationException("Нет разрешения на системный звук.");
            if (current != null)
            {
                var request = selecting;
                selecting = null;
                current.Join(request,remember);
                return;
            }
            var manager = (MediaProjectionManager)activity.GetSystemService(MediaProjectionService)!;
            var intent = selecting.Control && OperatingSystem.IsAndroidVersionAtLeast(34)
                ? manager.CreateScreenCaptureIntent(MediaProjectionConfig.CreateConfigForDefaultDisplay())
                : manager.CreateScreenCaptureIntent();
            activity.StartActivityForResult(intent, Request);
        }
        catch { selecting?.Stop(); pending?.Stop(); selecting = null; }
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
            .SetContentTitle(viewers.Any(v => v.Control) ? "Relaydo · Удалённое управление" : "Relaydo · Идёт показ экрана")
            .SetContentText(viewers.Count == 0 ? pending?.Name : string.Join(", ",viewers.Select(v => v.Name + (v.Audio ? " + звук" : ""))))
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
            var share = pending;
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
            var scale = Math.Min(1, Math.Min(1920.0/Math.Max(screenWidth,screenHeight),
                                             1080.0/Math.Min(screenWidth,screenHeight)));
            width = Math.Max(16, (int)Math.Round(screenWidth*scale) & ~1);
            height = Math.Max(16, (int)Math.Round(screenHeight*scale) & ~1);
            reader = ImageReader.NewInstance(width,height,(ImageFormatType)Format.Rgba8888,3);
            display = projection.CreateVirtualDisplay("Relaydo",width,height,(int)metrics.DensityDpi,
                (DisplayFlags)16 /* VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR */,reader!.Surface,null,null) ?? throw new InvalidOperationException();
            indicator = new AlertDialog.Builder(activity)
                .SetTitle("Идёт показ экрана")!
                .SetMessage(share.Name)!
                .SetPositiveButton("Остановить показ для всех", (_,_) => Shutdown())!.Create()!;
            indicator.CancelEvent += (_,_) => Shutdown();
            indicator.Show();
            Join(share,remember);
            if (viewers.Count == 0) Shutdown();
        }
        catch (Exception ex)
        {
            pending?.Stop();
            global::Android.Util.Log.Warn("Relaydo", "Screen start: " + ex.GetType().Name + " " + ex.Message);
            Shutdown();
        }
        return StartCommandResult.NotSticky;
    }

    private void Join(ScreenShare request, bool always)
    {
        if (request.Ended.IsCompleted || current != this || (viewers.Count > 0 && request.Control))
        {
            request.Stop();
            return;
        }
        try
        {
            lock (gate)
            {
                viewers.Add(request);
                if (viewers.Count > 1)
                {
                    // A projection owns only one output surface. All participants now
                    // read the latest image, without sharing H.264 prediction state.
                    multi = true;
                    ReaderSurface();
                }
            }
            Check();
            RefreshIndicator();
            if (always && !request.Remember()) throw new InvalidOperationException();
            var ok = request.Control
                ? request.ApproveControl(RemoteGestures.Begin(request,screenWidth,screenHeight,Check))
                : request.Approve();
            if (!ok) request.Stop();
        }
        catch { request.Stop(); }
        _ = request.Ended.ContinueWith(_ => new Handler(Looper.MainLooper!).Post(() =>
        {
            if (current != this) return;
            lock (gate) viewers.Remove(request);
            if (viewers.Count == 0) Shutdown();
            else RefreshIndicator();
        }));
    }

    private void RefreshIndicator()
    {
        var names = string.Join("\n", viewers.Select(v => v.Name + (v.Control ? " • управление" : " • просмотр") + (v.Audio ? " + звук" : "")));
        indicator?.SetMessage(names + "\n\nМожно свернуть Relaydo и открыть нужное приложение.");
        indicator?.SetTitle($"Идёт показ экрана • {viewers.Count}");
        ((NotificationManager)GetSystemService(NotificationService)!).Notify(Request,Indicator());
    }

    private sealed class ProjectionCallback(ScreenService owner) : MediaProjection.Callback
    {
        public override void OnStop() => owner.Shutdown();
        public override void OnCapturedContentResize(int width, int height)
        {
            if (owner.viewers.Any(v => v.Control) && (width != owner.screenWidth || height != owner.screenHeight))
                owner.Shutdown();
        }
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (newConfig != null && viewers.Any(v => v.Control) && (screenWidth > screenHeight) !=
            (newConfig.Orientation == global::Android.Content.Res.Orientation.Landscape)) Shutdown();
    }

    private void Check()
    {
        if (current != this || ((KeyguardManager)GetSystemService(KeyguardService)!).IsKeyguardLocked ||
            !((PowerManager)GetSystemService(PowerService)!).IsInteractive)
            throw new InvalidOperationException("Телефон заблокирован или показ экрана остановлен.");
    }

    private IDesktopAudio Audio()
    {
        lock (gate)
        {
            Check();
            return new PhoneAudio(projection ?? throw new InvalidOperationException(),Check);
        }
    }

    private (int w,int h) Resolution(int size)
    {
        var shortSide = size switch { 1920 => 1080, 1280 => 800, _ => 480 };
        var scale = Math.Min(1,Math.Min((double)size/Math.Max(width,height),(double)shortSide/Math.Min(width,height)));
        return (Math.Max(16,(int)(width*scale) & ~1),Math.Max(16,(int)(height*scale) & ~1));
    }

    private void ReaderSurface()
    {
        if (display == null || reader == null) return;
        display.Resize(width,height,(int)Resources!.DisplayMetrics!.DensityDpi);
        display.Surface = reader.Surface;
    }

    private IDesktopEncoder Encoder(int size)
    {
        lock (gate)
        {
            Check();
            if (multi) throw new NotSupportedException();
            var (w,h) = Resolution(size);
            return new PhoneEncoder(w,h, surface =>
            {
                lock (gate)
                {
                    if (current != this || display == null) return;
                    if (surface == null) ReaderSurface();
                    else
                    {
                        display.Resize(w,h,(int)Resources!.DisplayMetrics!.DensityDpi);
                        display.Surface = surface;
                    }
                }
            },() =>
            {
                Check();
                if (multi) throw new NotSupportedException();
            });
        }
    }

    private byte[] Jpeg(int size)
    {
        lock (gate)
        {
            Check();
            for (int attempt=0;attempt<100;attempt++)
            {
                using var image = reader!.AcquireLatestImage();
                if (image == null)
                {
                    if (latest != null) break;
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
                    latest?.Dispose();
                    cache.Clear();
                    latest = SKImage.FromPixels(new SKImageInfo(width,height,SKColorType.Rgba8888,SKAlphaType.Opaque),
                        pixels,plane.RowStride);
                }
                finally { image.Close(); }
                break;
            }
            if (latest == null) throw new InvalidOperationException("Нет кадра Android");
            if (cache.TryGetValue(size,out var bytesReady)) return bytesReady;
            var (w,h) = Resolution(size);
            using var scaled = w == width && h == height ? null :
                SKSurface.Create(new SKImageInfo(w,h,SKColorType.Rgba8888,SKAlphaType.Opaque));
            scaled?.Canvas.DrawImage(latest, new SKRect(0,0,w,h), new SKSamplingOptions(SKFilterMode.Linear));
            using var smaller = scaled?.Snapshot();
            for (int quality=84;quality>=12;quality-=18)
            {
                using var jpg = (smaller ?? latest).Encode(SKEncodedImageFormat.Jpeg,quality);
                if (jpg is { Size: > 0 and <= 524288 }) return cache[size] = jpg.ToArray();
            }
            throw new InvalidOperationException("Нет кадра Android");
        }
    }

    private void Shutdown()
    {
        foreach (var viewer in viewers.ToArray()) viewer.Stop();
        viewers.Clear();
        indicator?.Dismiss();
        indicator = null;
        lock (gate)
        {
            if (current == this) { current = null; nonce = null; }
            display?.Release();
            display = null;
            reader?.Close();
            reader = null;
            latest?.Dispose();
            latest = null;
            cache.Clear();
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
