using System;
using Android.App;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.Logging;
using Relaydo.Core;
using Relaydo.Platform;

namespace Relaydo.Android;

[Application]
public class Application : AvaloniaAndroidApplication<App>
{
    protected Application(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // Runs once per process, before the first activity: the place to build platform services.
        var dataDir = FilesDir?.AbsolutePath ?? throw new InvalidOperationException("No app files directory");
        var platform = new PlatformServices(
            "Android",
            dataDir,
            DefaultDeviceName(),
            new AndroidKeyStoreKeyStore(System.IO.Path.Combine(dataDir, "keys")),
            new ILoggerProvider[] { new LogcatLoggerProvider() });
        var runtime = AppRuntime.Initialize(platform);
        BackgroundMode.Register(ConnectedDeviceService.IsEnabled,ConnectedDeviceService.SetEnabled);
        DeviceNotifications.Attach(this,runtime);
        runtime.Access.Enable(ScreenService.RequestAccess);
        if (runtime.RemoteDesktop is { } desktop) ScreenService.Attach(desktop.Value);
        if (runtime.Clipboard is { } clipboard)
            clipboard.Value.AttachClipboard(new AndroidClipboard(this));

        return base.CustomizeAppBuilder(builder).WithInterFont();
    }

    private static string DefaultDeviceName()
    {
        var manufacturer = Build.Manufacturer ?? "";
        var model = Build.Model ?? "Android";
        return model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase) || manufacturer.Length == 0
            ? model
            : $"{manufacturer} {model}";
    }
}
