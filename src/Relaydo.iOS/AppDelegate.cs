using System;
using System.IO;
using Avalonia;
using Avalonia.iOS;
using Foundation;
using Microsoft.Extensions.Logging;
using Relaydo.Core;
using Relaydo.Platform;
using UIKit;

namespace Relaydo.iOS;

[Register("AppDelegate")]
#pragma warning disable CA1711 // Identifiers should not have incorrect suffix
public partial class AppDelegate : AvaloniaAppDelegate<App>
#pragma warning restore CA1711
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // Application Support is private to the app and not visible in the Files app.
        var support = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dataDir = Path.Combine(support, "Relaydo");
        var platform = new PlatformServices(
            "iOS",
            dataDir,
            UIDevice.CurrentDevice.Name,
            new KeychainKeyStore(),
            Array.Empty<ILoggerProvider>());
        AppRuntime.Initialize(platform);

        return base.CustomizeAppBuilder(builder).WithInterFont();
    }
}
