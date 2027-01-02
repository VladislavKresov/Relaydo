using System;
using System.IO;
using System.Threading.Tasks;
using Relaydo.Core;
using Relaydo.Platform.Desktop.Linux;
using SkiaSharp;

if (OperatingSystem.IsLinux() && args is ["--notifications"] &&
    Environment.GetEnvironmentVariable("RELAYDO_PRIVATE_NOTIFICATIONS") == "1")
{
    using var notifications = new LinuxNotifications();
    int activated = 0;
    async Task Expect(string text)
    {
        if (await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(7)) != text)
            throw new InvalidDataException($"Missing notification event: {text}");
    }

    var message = new AppNotification("message", NotificationKind.Message, "test", "<PC & phone>", false, null);
    notifications.Show(message, "Message", "Open", () => System.Threading.Interlocked.Increment(ref activated));
    await Expect("message-closed");
    if (System.Threading.Volatile.Read(ref activated) != 1)
        throw new InvalidDataException("Default action did not activate the message exactly once.");

    var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var request = new AppNotification("access", NotificationKind.Access, "test", "Laptop", false, ended.Task);
    notifications.Show(request, "Access", "Open", () => System.Threading.Interlocked.Increment(ref activated));
    await Expect("request-shown");
    ended.SetResult();
    await Expect("request-closed");
    if (System.Threading.Volatile.Read(ref activated) != 1)
        throw new InvalidDataException("An expired request activated the app.");
    Console.WriteLine("Passed Linux notification action and request withdrawal on a private D-Bus.");
    return;
}

if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("RELAYDO_PRIVATE_PORTAL") != "1")
    throw new InvalidOperationException("Run through tests/Relaydo.Wayland.Tests/run.sh.");
if (!WaylandDesktop.IsAvailable || !WaylandDesktop.CanControl)
    throw new InvalidOperationException("Test portal or GStreamer unavailable.");

static void Frame(byte[] jpeg, int width, int height)
{
    using var image = SKBitmap.Decode(jpeg);
    var pixel = image.GetPixel(10, 10);
    if (image.Width != width || image.Height != height || pixel.Red < 220 || pixel.Green > 25 || pixel.Blue > 25)
        throw new InvalidDataException($"Unexpected video frame: {image.Width}x{image.Height}, {pixel}");
}

var lifetime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
try
{
    using var denied = await WaylandDesktop.StartAsync(true, lifetime.Task);
    throw new InvalidOperationException("User cancellation was ignored.");
}
catch (OperationCanceledException) { }
try
{
    using var partial = await WaylandDesktop.StartAsync(true, lifetime.Task);
    throw new InvalidOperationException("Missing keyboard permission was ignored.");
}
catch (UnauthorizedAccessException) { }
Console.WriteLine("Passed cancellation and partial grant checks.");

var endView = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var viewer = await WaylandDesktop.StartAsync(false, endView.Task);
try
{
    using var missing = viewer.CreateEncoder(1280, 800, ["relaydomissingencoder"]);
    throw new InvalidDataException("Unexpected codec available.");
}
catch (InvalidOperationException) { }
// Missing hardware must leave the JPEG source usable on the same grant.
Frame(viewer.Capture(), 1280, 720);
Frame(viewer.CaptureEconomy(), 853, 480);
using var viewerVideo = viewer.CreateEncoder(854, 480, VideoChecks.Encoders);
VideoChecks.Verify(viewerVideo, 852, 480, true);
try
{
    viewer.Apply(new DesktopInput(InputKind.Move, 0, 0, 0));
    throw new InvalidOperationException("View-only session accepted input.");
}
catch (UnauthorizedAccessException) { }
Console.WriteLine("Passed ScreenCast, PipeWire pixels, scaling and view-only checks.");

using var controller = await WaylandDesktop.StartAsync(true, lifetime.Task);
Frame(controller.CaptureFullHD(), 1280, 720);
using var controllerVideo = controller.CreateEncoder(1920, 1080, VideoChecks.Encoders);
VideoChecks.Verify(controllerVideo, 1280, 720, true);
controller.Apply(new DesktopInput(InputKind.Down, 65535, 65535, 1));
controller.Apply(new DesktopInput(InputKind.KeyDown, 0, 0, 'A'));
controller.Apply(new DesktopInput(InputKind.Reset, 0, 0, 0));
controller.Apply(new DesktopInput(InputKind.Character, 0, 0, 'я'));
// The mock portal revokes this specific session after checking the event order.
await controller.Closed.WaitAsync(TimeSpan.FromSeconds(4));
try
{
    controllerVideo.Capture();
    throw new InvalidOperationException("Revoked portal H.264 frame leaked.");
}
catch (OperationCanceledException) { }
try
{
    controller.Capture();
    throw new InvalidOperationException("Revoked portal frame leaked.");
}
catch (OperationCanceledException) { }
try
{
    controller.Apply(new DesktopInput(InputKind.Move, 0, 0, 0));
    throw new InvalidOperationException("Revoked portal accepted input.");
}
catch (OperationCanceledException) { }
Frame(viewer.Capture(), 1280, 720);
((IDesktopKeyFrames)viewerVideo).RequestKeyFrame();
viewerVideo.Capture(); // The second portal was closed independently.
endView.SetResult();
await viewer.Closed.WaitAsync(TimeSpan.FromSeconds(2));
Console.WriteLine("Passed controller events, portal revocation, session isolation and local stop.");
