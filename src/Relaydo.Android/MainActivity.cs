using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net.Wifi;
using Relaydo.Core;
using Avalonia.Android;

namespace Relaydo.Android;

[Activity(
    Label = "Relaydo",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/relaydo",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
// relaydo://pair?… from a QR code scanned by the camera app opens the app and starts pairing.
[IntentFilter(
    new[] { Intent.ActionView },
    Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "relaydo",
    DataHost = "pair")]
public class MainActivity : AvaloniaMainActivity
{
    private WifiManager.MulticastLock? discovery;
    private static volatile bool focused;

    protected override void OnCreate(global::Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState == null) DeviceNotifications.Open(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        DeviceNotifications.Open(intent);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        focused = hasFocus;
        if (hasFocus)
        {
            ScreenService.TryPresent();
            DeviceNotifications.AskOnce();
        }
    }

    internal static bool IsFocused => focused;

    protected override void OnResume()
    {
        base.OnResume();
        ScreenService.Resume(this);
    }

    protected override void OnPause()
    {
        ScreenService.Pause(this);
        base.OnPause();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode,resultCode,data);
        ScreenService.ResultReceived(this,requestCode,resultCode,data);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, global::Android.Content.PM.Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode,permissions,grantResults);
        if (requestCode == 5482) ScreenService.Select(this);
        else if (requestCode == ConnectedDeviceService.Request)
            ConnectedDeviceService.PermissionResult(this,grantResults);
    }

    protected override void OnStart()
    {
        base.OnStart();
        if (ApplicationContext?.GetSystemService(Context.WifiService) is WifiManager wifi)
        {
            discovery = wifi.CreateMulticastLock("Relaydo.Discovery");
            try { discovery?.Acquire(); }
            catch (Java.Lang.SecurityException) { discovery?.Dispose(); discovery = null; }
        }
        ConnectedDeviceService.Started(this);
    }

    protected override void OnStop()
    {
        focused = false;
        AppRuntime.Current?.RemoteDesktop?.Value.EndViewing();
        if (discovery?.IsHeld == true) discovery.Release();
        discovery?.Dispose();
        discovery = null;
        ConnectedDeviceService.Stopped(this);
        base.OnStop();
    }
}
