using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop.Linux;

public enum WaylandStatus { NoSession, MediaUnavailable, PortalUnavailable, NoMonitor, ViewOnly, Ready }

/// One invitation, one monitor and one fresh portal consent. Capture delegates
/// must stay bound to the approved share, including in the frame cache.
[SupportedOSPlatform("linux")]
public sealed class WaylandDesktop : IDesktopInput
{
    private static readonly Lazy<WaylandStatus> Support = new(() =>
    {
        if (!OperatingSystem.IsLinux() || (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
            !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)))
            return WaylandStatus.NoSession;
        try
        {
            if (!WaylandPipeWire.Probe()) return WaylandStatus.MediaUnavailable;
        }
        catch (Exception) { return WaylandStatus.MediaUnavailable; }

        try
        {
            var (view, control) = Task.Run(WaylandPortal.ProbeAsync).GetAwaiter().GetResult();
            if (!view) return WaylandStatus.NoMonitor;
            return control ? WaylandStatus.Ready : WaylandStatus.ViewOnly;
        }
        catch (Exception) { return WaylandStatus.PortalUnavailable; }
    });

    public static WaylandStatus Status => Support.Value;
    public static bool IsAvailable => Status is WaylandStatus.Ready or WaylandStatus.ViewOnly;
    public static bool CanControl => Status == WaylandStatus.Ready;

    private readonly Task _ended;
    private readonly bool _control;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _inputGate = new();
    private WaylandPortal? _portal;
    private WaylandPipeWire? _pipe;

    private WaylandDesktop(bool control, Task ended)
    {
        _control = control;
        _ended = ended;
    }

    public Task Closed => _closed.Task;

    public static async Task<WaylandDesktop> StartAsync(bool control, Task ended)
    {
        ArgumentNullException.ThrowIfNull(ended);
        if (ended.IsCompleted) throw new OperationCanceledException();
        if (!IsAvailable || (control && !CanControl))
            throw new NotSupportedException("The selected portal capability is unavailable.");
        var host = new WaylandDesktop(control, ended);
        _ = host.ObserveEndAsync();
        _ = Task.Run(host.RunAsync);
        try
        {
            await host._ready.Task.WaitAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
            host.CheckDesktop();
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private async Task ObserveEndAsync()
    {
        await Task.WhenAny(_ended, Closed).ConfigureAwait(false);
        Dispose();
    }

    private async Task RunAsync()
    {
        try
        {
            using var portal = new WaylandPortal();
            using var fd = await portal.OpenAsync(_control, Dispose, _stop.Token);
            CheckDesktop();
            lock (_inputGate) _portal = portal;
            try
            {
                await Task.Factory.StartNew(() =>
                {
                    using var login = new LoginSession();
                    long nextCheck = 0;
                    using var pipe = new WaylandPipeWire(fd, portal.Node, portal.Serial);
                    try
                    {
                        while (!_ended.IsCompleted && !Closed.IsCompleted)
                        {
                            // A compositor can freeze a stream on lock without closing the portal.
                            if (Environment.TickCount64 >= nextCheck)
                            {
                                if (!login.Unlocked) throw new OperationCanceledException("Desktop locked.");
                                nextCheck = Environment.TickCount64 + 100;
                            }
                            if (!pipe.Poll() || _ready.Task.IsCompleted) continue;
                            _pipe = pipe;
                            _ready.TrySetResult();
                        }
                    }
                    finally
                    {
                        if (_ready.Task.IsCompleted) Dispose();
                    }
                }, _stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally
            {
                lock (_inputGate)
                {
                    try { if (_control) portal.Release(); }
                    finally { _portal = null; }
                }
            }
        }
        catch (Exception ex) { _ready.TrySetException(ex); }
        finally { Dispose(); }
    }

    public void CheckDesktop()
    {
        if (_ended.IsCompleted || Closed.IsCompleted) throw new OperationCanceledException("The screen share ended.");
    }

    public byte[] Capture() => Capture(1280, 800);
    public byte[] CaptureFullHD() => Capture(1920, 1080);
    public byte[] CaptureEconomy() => Capture(854, 480);

    public IDesktopEncoder Encoder() => CreateEncoder(1280, 800);
    public IDesktopEncoder FullHD() => CreateEncoder(1920, 1080);
    public IDesktopEncoder Economy() => CreateEncoder(854, 480);

    internal IDesktopEncoder CreateEncoder(int maxSide, int shortSide, string[]? codecs = null)
    {
        CheckDesktop();
        var pipe = _pipe!;
        var (w, h) = pipe.VideoSize(maxSide, shortSide);
        return LinuxVideo.CreateEncoder(w, h, target => pipe.Capture(maxSide, shortSide, target), CheckDesktop, codecs);
    }

    private byte[] Capture(int maxSide, int shortSide)
    {
        CheckDesktop();
        byte[] frame = _pipe!.Capture(maxSide, shortSide);
        CheckDesktop();
        return frame;
    }

    public void Apply(DesktopInput input)
    {
        lock (_inputGate)
        {
            CheckDesktop();
            if (!_control || _portal == null) throw new UnauthorizedAccessException("Control not granted.");
            _portal.Apply(input);
        }
    }

    public void Dispose()
    {
        if (_closed.TrySetResult())
        {
            _ready.TrySetCanceled();
            _stop.Cancel();
        }
    }
}
