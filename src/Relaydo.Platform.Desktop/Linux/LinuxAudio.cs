using System;
using System.Runtime.InteropServices;
using System.Threading;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop.Linux;

/// Runs exclusively on DesktopAudio's worker. PulseAudio and PipeWire-Pulse both expose
/// output monitors. Never connect to the default input and never follow a device move.
public sealed class LinuxAudio : IDesktopAudio
{
    private const string Pulse = "libpulse.so.0";
    private const uint DontMove = 0x0200, AdjustLatency = 0x2000;
    private const int BytesPerMs = 48; // s16le / mono / 24 kHz
    private readonly bool capture;
    private readonly byte[] samples = new byte[120 * BytesPerMs];
    private nint loop, context, stream;

    public static bool CanPlay { get; } = Available();
    public static bool CanCapture => CanPlay;
    private static bool Available()
    {
        if (!OperatingSystem.IsLinux() || !NativeLibrary.TryLoad(Pulse, out var lib)) return false;
        NativeLibrary.Free(lib);
        return true;
    }

    public LinuxAudio(bool capture)
    {
        this.capture = capture;
        try
        {
            loop = pa_mainloop_new();
            Check(loop != 0);
            context = pa_context_new(pa_mainloop_get_api(loop), "Relaydo");
            Check(context != 0 && pa_context_connect(context, 0, 1, 0) >= 0);
            WaitReady(false);
            var format = new SampleSpec { Format = 3, Rate = 24000, Channels = 1 };
            stream = pa_stream_new(context, capture ? "Shared system audio" : "Remote desktop", in format, 0);
            Check(stream != 0);
            var buffer = new BufferAttr {
                MaxLength = 250 * BytesPerMs, Target = 80 * BytesPerMs, PreBuffer = 30 * BytesPerMs,
                MinRequest = 10 * BytesPerMs, Fragment = 15 * BytesPerMs
            };
            Check(capture
                ? pa_stream_connect_record(stream, "@DEFAULT_MONITOR@", in buffer, DontMove | AdjustLatency) >= 0
                : pa_stream_connect_playback(stream, 0, in buffer, AdjustLatency, 0, 0) >= 0);
            WaitReady(true);
            VerifyMonitor();
        }
        catch { Dispose(); throw; }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("System audio is unavailable.");
    }

    private void VerifyMonitor()
    {
        if (capture) Check(Marshal.PtrToStringUTF8(pa_stream_get_device_name(stream))
            ?.EndsWith(".monitor", StringComparison.Ordinal) == true);
    }

    private void WaitReady(bool connectingStream)
    {
        long end = Environment.TickCount64 + 1500;
        int ready = connectingStream ? 2 : 4;
        while (true)
        {
            int state = connectingStream ? pa_stream_get_state(stream) : pa_context_get_state(context);
            if (state == ready) return;
            Check(state < ready && Environment.TickCount64 < end);
            if (Pump() == 0) Thread.Sleep(2);
        }
    }

    private int Pump()
    {
        int work = pa_mainloop_iterate(loop, 0, out _);
        Check(work >= 0);
        return work;
    }

    private void Update()
    {
        for (int i = 0; i < 32 && Pump() != 0; i++) { }
        Check(pa_stream_get_state(stream) == 2);
    }

    public byte[] Read()
    {
        Check(capture && stream != 0);
        Update();
        VerifyMonitor();
        int used = 0;
        while (true)
        {
            Check(pa_stream_peek(stream, out var data, out var bytes) >= 0);
            if (bytes == 0) break;
            Check(bytes % 2 == 0 && bytes <= int.MaxValue);
            // Drop old samples on stalls. A null data pointer denotes a hole (silence).
            int count = Math.Min((int)bytes, samples.Length);
            int keep = Math.Min(used, samples.Length - count);
            if (keep < used) Buffer.BlockCopy(samples, used - keep, samples, 0, keep);
            if (data == 0) Array.Clear(samples, keep, count);
            else Marshal.Copy(data + ((int)bytes - count), samples, keep, count);
            used = keep + count;
            Check(pa_stream_drop(stream) >= 0);
        }
        return samples.AsSpan(0, used).ToArray();
    }

    public unsafe void Write(byte[] data)
    {
        Check(!capture && stream != 0 && data.Length % 2 == 0);
        long end = Environment.TickCount64 + 250;
        fixed (byte* bytes = data)
        {
            int offset = 0;
            while (offset < data.Length)
            {
                Update();
                nuint available = pa_stream_writable_size(stream);
                Check(available != nuint.MaxValue);
                if (available == 0)
                {
                    if (Environment.TickCount64 >= end) return;
                    Thread.Sleep(2);
                    continue;
                }
                int count = (int)Math.Min(available, (nuint)(data.Length - offset));
                Check(pa_stream_write(stream, (nint)(bytes + offset), (nuint)count, 0, 0, 0) >= 0);
                offset += count;
            }
        }
        Update();
    }

    public void Dispose()
    {
        if (stream != 0) { pa_stream_disconnect(stream); pa_stream_unref(stream); stream = 0; }
        if (context != 0) { pa_context_disconnect(context); pa_context_unref(context); context = 0; }
        if (loop != 0) { pa_mainloop_free(loop); loop = 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleSpec { internal int Format; internal uint Rate; internal byte Channels; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferAttr { internal uint MaxLength, Target, PreBuffer, MinRequest, Fragment; }

    [DllImport(Pulse)] private static extern nint pa_mainloop_new();
    [DllImport(Pulse)] private static extern nint pa_mainloop_get_api(nint loop);
    [DllImport(Pulse)] private static extern int pa_mainloop_iterate(nint loop, int block, out int result);
    [DllImport(Pulse)] private static extern void pa_mainloop_free(nint loop);
    [DllImport(Pulse)] private static extern nint pa_context_new(nint api, string name);
    [DllImport(Pulse)] private static extern int pa_context_connect(nint context, nint server, int flags, nint spawn);
    [DllImport(Pulse)] private static extern int pa_context_get_state(nint context);
    [DllImport(Pulse)] private static extern void pa_context_disconnect(nint context);
    [DllImport(Pulse)] private static extern void pa_context_unref(nint context);
    [DllImport(Pulse)] private static extern nint pa_stream_new(nint context, string name, in SampleSpec spec, nint map);
    [DllImport(Pulse)] private static extern int pa_stream_connect_record(nint stream, string name, in BufferAttr buffer, uint flags);
    [DllImport(Pulse)] private static extern int pa_stream_connect_playback(nint stream, nint name, in BufferAttr buffer, uint flags, nint volume, nint sync);
    [DllImport(Pulse)] private static extern int pa_stream_get_state(nint stream);
    [DllImport(Pulse)] private static extern nint pa_stream_get_device_name(nint stream);
    [DllImport(Pulse)] private static extern int pa_stream_peek(nint stream, out nint data, out nuint bytes);
    [DllImport(Pulse)] private static extern int pa_stream_drop(nint stream);
    [DllImport(Pulse)] private static extern nuint pa_stream_writable_size(nint stream);
    [DllImport(Pulse)] private static extern int pa_stream_write(nint stream, nint data, nuint bytes, nint free, long offset, int seek);
    [DllImport(Pulse)] private static extern int pa_stream_disconnect(nint stream);
    [DllImport(Pulse)] private static extern void pa_stream_unref(nint stream);
}
