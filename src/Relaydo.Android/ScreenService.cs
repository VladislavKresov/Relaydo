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
using Locale = global::Relaydo.Locale;

namespace Relaydo.Android;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaProjection)]
public sealed class ScreenService : Service
{
    private const int Request = 5482;
    private const string Channel = "relaydo.screen";
    private const string End = "com.relaydo.app.STOP_SCREEN";
    private static readonly Handler Main = new(Looper.MainLooper!);
    private static volatile MainActivity? foreground;
    private static Action<MainActivity>? deferred;
    private static ScreenShare? pending;
    private static ScreenShare? selecting;
    private static ScreenShare? starting;
    private static volatile ScreenService? current;
    private static RemoteDesktopService? desktop;
    private static bool remember;
    private AlertDialog? indicator;
    private static string? nonce;
    private readonly object gate = new();
    private readonly List<ScreenShare> viewers = new();
    private ProjectionTexture? gpu;
    private Surface? direct;
    private Surface? jpegTarget;
    private long jpegTimestamp;
    private bool gpuUnavailable;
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
        service.UseSystemPicker();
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
                global::Android.Widget.Toast.MakeText(activity,Locale.Text("Откройте настройки специальных возможностей Android.","Open Android accessibility settings."),
                    global::Android.Widget.ToastLength.Long)?.Show();
            }
        };
        service.SetCaptureGuard(() => Active.Check());
        service.SetEncoder(() => Active.Encoder(1280));
        service.SetDecoder((w,h) => new PhoneDecoder(w,h));
    }

    private static ScreenService Active => current ?? throw new InvalidOperationException("Показ экрана остановлен");
    internal static void Resume(MainActivity activity)
    {
        foreground = activity;
        current?.ShowIndicator(activity);
        TryPresent();
    }
    internal static void Pause(MainActivity activity)
    {
        if (foreground != activity) return;
        foreground = null;
        current?.HideIndicator();
    }

    // The existing RPC deadline and disconnect signal own this single pending slot.
    // Opening a notification brings back the prompt. It never grants any access.
    private static void WhenVisible(System.Threading.Tasks.Task ended, Action reject, Action<MainActivity> show)
    {
        if (ended.IsCompleted) return;
        if (deferred != null || pending != null || selecting != null) { reject(); return; }
        deferred = show;
        TryPresent();
        if (deferred == show)
            _ = ended.ContinueWith(_ => Main.Post(() => { if (deferred == show) deferred = null; }));
    }

    internal static void TryPresent()
    {
        if (deferred is not { } show || foreground is not { IsFinishing:false, IsDestroyed:false } activity ||
            !(MainActivity.IsFocused || current?.indicator?.IsShowing == true)) return;
        deferred = null;
        show(activity);
    }

    internal static void RequestAccess(AccessInvitation invite) =>
        Main.Post(() => WhenVisible(invite.Ended, invite.Reject, async activity =>
        {
            if (invite.Ended.IsCompleted || activity != foreground || pending != null) { invite.Reject(); return; }
            try
            {
                string detail = Relaydo.ViewModels.LocalText.permission(invite.Label) + "\n\n" +
                    Locale.Text("Разрешение сохранится до отзыва в карточке устройства.",
                        "Access stays enabled until you revoke it in the device settings.");
                var dialog = AccessDialogs.Prompt(activity, Locale.Text("Запрос доступа","Access request"),
                    invite.Name, Relaydo.ViewModels.Format.shortId(invite.DeviceId), detail, invite.Desktop,
                    Locale.Text("Разрешить","Allow"), invite.Approve, invite.Reject);
                dialog.Show();
                await invite.Ended.ConfigureAwait(false);
                activity.RunOnUiThread(() => dialog.Dismiss());
            }
            catch { invite.Reject(); }
        }));

    private bool CanAnnounceViewer()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        return manager.AreNotificationsEnabled() &&
            manager.GetNotificationChannel(Channel)?.Importance != NotificationImportance.None;
    }

    private static void Invite(ScreenShare request)
    {
        if (request.Control && !RemoteGestures.Available)
            throw new InvalidOperationException("На телефоне включите службу Relaydo в специальных возможностях и повторите запрос.");
        if (request.Control && current != null)
            throw new InvalidOperationException("Остановите текущий показ и начните с сеанса управления.");
        Main.Post(() =>
        {
            if (request.Ended.IsCompleted || selecting != null || pending != null || (request.Control && current != null))
            {
                request.Stop();
                return;
            }
            if (request.AutoApproved && current is { } host && !NeedsAudioPermission(host,request)
                && (foreground != null || host.CanAnnounceViewer()))
            {
                host.Join(request,false);
                return;
            }
            WhenVisible(request.Decided,request.Stop,activity => Present(activity,request));
        });
    }

    private static async void Present(MainActivity activity, ScreenShare request)
    {
        if (request.Ended.IsCompleted || (request.Control && current != null)) { request.Stop(); return; }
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
                    if (activity != foreground) { request.Stop(); return; }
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
                if (activity != foreground) { request.Stop(); return; }
                pause = desktop!.PauseInput();
                string warning = request.Control
                    ? Locale.Text("Пользователь увидит весь экран, сможет нажимать кнопки, открывать приложения и вводить текст.",
                        "This user can see your entire screen, tap buttons, open apps and enter text.")
                    : Locale.Text("Будет видно выбранное окно или весь экран. Управление недоступно.",
                        "The selected app or your entire screen will be visible. Remote control is disabled.");
                if (request.Audio)
                    warning += Locale.Text(" Также будет слышен системный звук. Android требует разрешение на запись звука. Микрофон не используется.",
                        " System audio will also be shared. Android requires audio recording permission. Your microphone stays off.");
                if (request.NeedsPermission)
                    warning += Locale.Text("\n\nРазрешение сохранится. Без отметки ниже каждый сеанс нужно подтверждать.",
                        "\n\nThis permission will be saved. Unless you check the box below, each session requires approval.");
                warning += Locale.Text("\n\nAndroid подтверждает каждый новый показ отдельно.",
                    "\n\nAndroid requires separate approval for each new screen share.");
                var title = request.Control
                    ? Locale.Text("Разрешить управление телефоном?","Allow remote control of this phone?")
                    : Locale.Text("Показать экран устройства?","Share your screen?");
                prompt = AccessDialogs.Prompt(activity, title, request.Name, Relaydo.ViewModels.Format.shortId(request.DeviceId),
                    warning, true, Locale.Text("Продолжить","Continue"), Accept, request.Stop);
                prompt.Show();
            }
            await request.Decided.ConfigureAwait(false);
        }
        catch { request.Stop(); }
        finally
        {
            Main.Post(() =>
            {
                pause?.Dispose();
                prompt?.Dismiss();
                if (pending == request) pending = null;
                if (starting == request) starting = null;
                // Keep the system picker bound to the original request until its callback.
            });
        }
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
            starting = request;
            nonce = Guid.NewGuid().ToString();
            using var intent = new Intent(activity, typeof(ScreenService));
            intent.PutExtra("session", nonce);
            intent.PutExtra("capture", data);
            // Android can already have resumed the shared app when our service starts.
            // Read the initial display bounds from this activity while it is still valid.
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bounds = activity.WindowManager!.MaximumWindowMetrics!.Bounds;
                intent.PutExtra("width",bounds.Width());
                intent.PutExtra("height",bounds.Height());
            }
            else
            {
                using var size = new Point();
                activity.WindowManager!.DefaultDisplay!.GetRealSize(size);
                intent.PutExtra("width",size.X);
                intent.PutExtra("height",size.Y);
            }
            if (activity.StartForegroundService(intent) == null) request.Stop();
        }
        catch { request.Stop(); }
    }

    private Notification Indicator()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, Locale.Text("Показ экрана","Screen sharing"), NotificationImportance.Default));
        var end = new Intent(this, typeof(ScreenService)).SetAction(End).PutExtra("session", nonce);
        var stop = PendingIntent.GetService(this, Request, end, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var open = new Intent(this, typeof(MainActivity));
        return new Notification.Builder(this, Channel)
            .SetContentIntent(PendingIntent.GetActivity(this, Request, open, PendingIntentFlags.Immutable))
            .SetOnlyAlertOnce(true)
            .SetVisibility(NotificationVisibility.Private)
            .SetSmallIcon(Resource.Drawable.relaydo_status)
            .SetOngoing(true)
            .SetColor(Color.ParseColor("#A62138").ToArgb())
            .SetContentTitle(viewers.Any(v => v.Control)
                ? Locale.Text("Relaydo · Удалённое управление","Relaydo · Remote control active")
                : Locale.Text("Relaydo · Идёт показ экрана","Relaydo · Sharing your screen"))
            .SetContentText(viewers.Count == 0 ? pending?.Name : string.Join(", ",viewers.Select(ViewerLabel)))
            .AddAction(new Notification.Action.Builder((global::Android.Graphics.Drawables.Icon?)null,
                Locale.Text("Остановить","Stop"),stop).Build())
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
        // A delayed service intent must never authorize a later invitation.
        if (nonce == null || intent?.GetStringExtra("session") != nonce || starting is not { } share ||
            share != pending || share.Ended.IsCompleted)
        {
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        starting = null;
        try
        {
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
            projection.RegisterCallback(callback, Main);
            var metrics = Resources!.DisplayMetrics!;
            screenWidth = intent.GetIntExtra("width",0);
            screenHeight = intent.GetIntExtra("height",0);
            (width,height) = new ProjectionSize(screenWidth,screenHeight).Fit(1920);
            reader = ImageReader.NewInstance(width,height,(ImageFormatType)Format.Rgba8888,3);
            display = projection.CreateVirtualDisplay("Relaydo",width,height,(int)metrics.DensityDpi,
                (DisplayFlags)16 /* VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR */,reader!.Surface,null,null) ?? throw new InvalidOperationException();
            Join(share,remember);
            if (viewers.Count == 0) Shutdown();
            else if (foreground != null) ShowIndicator(foreground);
        }
        catch (Exception ex)
        {
            share.Stop();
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
            viewers.Add(request);
            Check();
            RefreshIndicator();
            if (always && !request.Remember()) throw new InvalidOperationException();
            var ok = request.Control
                ? request.ApproveControl(RemoteGestures.Begin(request,screenWidth,screenHeight,Check))
                : request.Approve();
            if (!ok) request.Stop();
        }
        catch { request.Stop(); }
        _ = request.Ended.ContinueWith(_ => Main.Post(() =>
        {
            if (current != this) return;
            lock (gate) viewers.Remove(request);
            if (viewers.Count == 0) Shutdown();
            else RefreshIndicator();
        }));
    }

    private static string ViewerLabel(ScreenShare viewer) =>
        viewer.Name + (viewer.Control ? Locale.Text(" • управление"," • control") : Locale.Text(" • просмотр"," • view only"))
            + (viewer.Audio ? Locale.Text(" + звук"," + audio") : "");

    private void ShowIndicator(MainActivity activity)
    {
        if (indicator != null || viewers.Count == 0 || activity.IsFinishing || activity.IsDestroyed) return;
        indicator = AccessDialogs.Indicator(activity,viewers[0].Name,Shutdown);
        UpdateViewerNames();
        indicator.Show();
    }

    private void HideIndicator()
    {
        indicator?.Dismiss();
        indicator = null;
    }

    private void UpdateViewerNames()
    {
        string names = string.Join("\n",viewers.Select(ViewerLabel));
        indicator?.SetMessage(names + Locale.Text("\n\nМожно свернуть Relaydo и открыть нужное приложение.",
            "\n\nYou can minimize Relaydo and open another app."));
        string state = viewers.Any(v => v.Control)
            ? Locale.Text("Удалённое управление","Remote control active")
            : Locale.Text("Идёт показ экрана","Sharing your screen");
        indicator?.SetTitle($"{state} • {viewers.Count}");
    }

    private void RefreshIndicator()
    {
        if (indicator != null) UpdateViewerNames();
        ((NotificationManager)GetSystemService(NotificationService)!).Notify(Request,Indicator());
    }

    private sealed class ProjectionCallback(ScreenService owner) : MediaProjection.Callback
    {
        public override void OnStop()
        {
            if (owner.callback == this) owner.Shutdown();
        }

        public override void OnCapturedContentResize(int width, int height)
        {
            if (owner.callback != this || width <= 0 || height <= 0) return;
            if (owner.viewers.Any(v => v.Control))
            {
                // Touch coordinates must stay mapped to the entire original display.
                if (width != owner.screenWidth || height != owner.screenHeight) owner.Shutdown();
                return;
            }
            try { owner.ResizeProjection(new ProjectionSize(width,height).Fit(1920)); }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("Relaydo", "Projection resize: " + ex.GetType().Name);
                owner.Shutdown();
            }
        }
    }

    private void ResizeProjection(ProjectionSize size)
    {
        lock (gate)
        {
            // The direct fallback has a fixed codec surface. Android fits content to it.
            if (display == null || direct != null || size == new ProjectionSize(width,height)) return;
            // Keep the original consent token and virtual display. Android 14+ prohibits reuse.
            display.Surface = null;
            if (jpegTarget != null) gpu?.Detach(jpegTarget);
            jpegTarget = null;
            jpegTimestamp = 0;
            reader?.Close();
            reader = null;
            cache.Clear();
            latest?.Dispose();
            latest = null;
            (width,height) = size;
            if (gpu != null) gpu.Resize(size);
            else reader = ImageReader.NewInstance(width,height,(ImageFormatType)Format.Rgba8888,3);
            display.Resize(width,height,(int)Resources!.DisplayMetrics!.DensityDpi);
            display.Surface = gpu?.Input ?? reader!.Surface;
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

    private ProjectionSize Resolution(int size) => new ProjectionSize(width,height).Fit(size);

    private void ReaderSurface()
    {
        if (display == null || reader == null) return;
        direct = null;
        display.Resize(width,height,(int)Resources!.DisplayMetrics!.DensityDpi);
        display.Surface = reader.Surface;
    }

    private void StartTexture(Surface output)
    {
        var scene = new ProjectionTexture(width,height);
        try
        {
            scene.Attach(output);
            display!.Surface = scene.Input;
            gpu = scene;
            // Do not feed stale images from the initial projection to later JPEG viewers.
            reader?.Close();
            reader = null;
            latest?.Dispose();
            latest = null;
            cache.Clear();
        }
        catch { scene.Dispose(); throw; }
    }

    private IDesktopEncoder Encoder(int size)
    {
        lock (gate)
        {
            Check();
            var (w,h) = Resolution(size);
            Surface? target = null;
            return new PhoneEncoder(w,h, surface =>
            {
                lock (gate)
                {
                    if (current != this || display == null) return;
                    if (surface == null)
                    {
                        if (target != null) gpu?.Detach(target);
                        if (target != null && target == direct) ReaderSurface();
                        return;
                    }
                    target = surface;
                    if (gpu != null) { gpu.Attach(surface); return; }
                    if (!gpuUnavailable)
                    {
                        try { StartTexture(surface); return; }
                        catch (Exception ex)
                        {
                            gpuUnavailable = true;
                            global::Android.Util.Log.Warn("Relaydo", "EGL: " + ex.Message);
                        }
                    }
                    // Older drivers can still share a single direct codec between viewers.
                    if (direct != null) throw new NotSupportedException();
                    display.Resize(w,h,(int)Resources!.DisplayMetrics!.DensityDpi);
                    display.Surface = direct = surface;
                }
            },previous =>
            {
                lock (gate)
                {
                    Check();
                    if (gpu != null) return gpu.Draw(target!,w,h,previous);
                    if (target != direct) throw new NotSupportedException();
                    return 0L;
                }
            });
        }
    }

    private byte[] Jpeg(int size)
    {
        lock (gate)
        {
            Check();
            if (direct != null) ReaderSurface();
            if (gpu != null)
            {
                reader ??= ImageReader.NewInstance(width,height,(ImageFormatType)Format.Rgba8888,3);
                jpegTarget ??= reader!.Surface!;
                // A static projection needs no GPU readback or JPEG compression.
                jpegTimestamp = gpu.Draw(jpegTarget,width,height,jpegTimestamp);
            }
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
                    // Copy once into Skia before the reader releases the direct buffer.
                    var address = buf.GetDirectBufferAddress();
                    if (address == IntPtr.Zero) throw new InvalidOperationException("Нет пикселей Android");
                    var snapshot = SKImage.FromPixelCopy(new SKImageInfo(width,height,SKColorType.Rgba8888,SKAlphaType.Opaque),
                        address + buf.Position(),plane.RowStride) ?? throw new InvalidOperationException("Нет кадра Android");
                    latest?.Dispose();
                    cache.Clear();
                    latest = snapshot;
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
        HideIndicator();
        lock (gate)
        {
            if (current == this) { current = null; nonce = null; }
            display?.Release();
            display = null;
            direct = null;
            gpu?.Dispose();
            gpu = null;
            jpegTarget = null;
            jpegTimestamp = 0;
            reader?.Close();
            reader = null;
            latest?.Dispose();
            latest = null;
            cache.Clear();
            if (projection != null)
            {
                if (callback != null) projection.UnregisterCallback(callback);
                callback = null;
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
