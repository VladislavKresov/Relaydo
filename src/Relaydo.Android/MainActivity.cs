using Android.App;
using Android.Content;
using Android.Content.PM;
using Avalonia.Android;

namespace Relaydo.Android;

[Activity(
    Label = "Relaydo",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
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
}
