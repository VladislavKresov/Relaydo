using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsVideo : IDesktopEncoder, IDesktopDecoder, IDesktopKeyFrames, IDesktopRateControl
{
    private IntPtr codec;
    private readonly byte[] buffer;
    private readonly bool encoding;
    private readonly bool fullHD, economy;
    private bool gpu;
    private long lastOutput;
    private bool timer;
    private int rate = 100;
    public int Width { get; }
    public int Height { get; }

    private WindowsVideo(int width, int height, bool encode, bool fullHD = false, bool economy = false)
    {
        this.fullHD = fullHD;
        this.economy = economy;
        (Width, Height, encoding) = (width, height, encode);
        buffer = new byte[encode ? 512 * 1024 : width * height * 4];
        if (encode)
        {
            PrimaryScreen.CheckDesktop();
            gpu = video_open(width,height,2,out codec) >= 0;
            lastOutput = Environment.TickCount64;
        }
        if (!gpu) Marshal.ThrowExceptionForHR(video_open(width,height,encode ? 1 : 0,out codec));
        if (encode) timer = timeBeginPeriod(1) == 0;
    }

    public static IDesktopEncoder Encoder() => CreateEncoder(false);
    public static IDesktopEncoder FullHD() => CreateEncoder(true);
    public static IDesktopEncoder Economy() => CreateEncoder(false, true);
    private static IDesktopEncoder CreateEncoder(bool fullHD, bool economy = false)
    {
        var (w, h) = PrimaryScreen.VideoSize(fullHD, economy);
        return new WindowsVideo(w, h, true, fullHD, economy);
    }

    public static IDesktopDecoder Decoder(int width, int height) => new WindowsVideo(width, height, false);

    public void ConfigureStream(int ratePercent, bool allowIdle)
    {
        rate = Math.Clamp(ratePercent,35,100);
        if (encoding && codec != IntPtr.Zero) video_configure(codec,rate,allowIdle ? 1 : 0);
    }

    public void RequestKeyFrame()
    {
        if (encoding && codec != IntPtr.Zero) video_request_keyframe(codec);
    }

    public byte[] Capture()
    {
        ObjectDisposedException.ThrowIf(codec == IntPtr.Zero, this);
        if (gpu)
        {
            PrimaryScreen.CheckDesktop();
            if (PrimaryScreen.VideoSize(fullHD,economy) != (Width,Height))
                throw new InvalidOperationException("Изменилось разрешение экрана.");
            int n = video_capture(codec,buffer,buffer.Length);
            if (n > 0) lastOutput = Environment.TickCount64;
            if (n >= 0 && Environment.TickCount64 - lastOutput < 1500)
                return buffer.AsSpan(0,n).ToArray();
            // A display reset or unsupported driver can invalidate duplication while
            // the standard Media Foundation encoder remains usable with GDI input.
            video_close(codec);
            gpu = false;
            codec = IntPtr.Zero;
            PrimaryScreen.CheckDesktop();
            Marshal.ThrowExceptionForHR(video_open(Width,Height,1,out codec));
            ConfigureStream(rate,false);
        }
        return PrimaryScreen.CaptureVideo(Width,Height,fullHD,ptr =>
        {
            int n = Process(ptr,Width * Height * 4);
            return buffer.AsSpan(0,n).ToArray();
        },economy);
    }

    public unsafe byte[] Decode(byte[] frame)
    {
        fixed (byte* ptr = frame)
        {
            int n = Process((IntPtr)ptr, frame.Length);
            // The caller copies to an Avalonia bitmap before requesting the next decode.
            return n == buffer.Length ? buffer : Array.Empty<byte>();
        }
    }

    private int Process(IntPtr frame, int length)
    {
        ObjectDisposedException.ThrowIf(codec == IntPtr.Zero, this);
        int n = video_process(codec, frame, length, buffer, buffer.Length);
        if (n < 0) Marshal.ThrowExceptionForHR(n);
        return n;
    }

    public void Dispose()
    {
        if (codec != IntPtr.Zero) video_close(codec);
        codec = IntPtr.Zero;
        if (timer) { timeEndPeriod(1); timer = false; }
    }

    private const string Bridge = "Relaydo.Video.dll";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern int video_open(int width, int height, int encode, out IntPtr codec);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern int video_capture(IntPtr codec, [Out] byte[] output, int capacity);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern void video_configure(IntPtr codec, int ratePercent, int allowIdle);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern int video_process(IntPtr codec, IntPtr frame, int size, [Out] byte[] output, int capacity);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern void video_request_keyframe(IntPtr codec);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern void video_close(IntPtr codec);
    [DllImport("winmm.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint timeBeginPeriod(uint value);
    [DllImport("winmm.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint timeEndPeriod(uint value);
}
