using System;
using System.Runtime.InteropServices;
using System.Threading;
using Relaydo.Core;
using SkiaSharp;
using static Relaydo.Platform.Desktop.Linux.X11Display;

namespace Relaydo.Platform.Desktop.Linux;

/// Called by the desktop service only after the local owner approves a share.
/// Probes query capabilities, never pixels. There is no background capture loop.
public static class X11Screen
{
    private static readonly object Gate = new();
    private static Source? source;
    private static readonly Timer Idle = new(_ => { lock (Gate) Close(); }, null, -1, -1);

    // Call before Avalonia initializes Xlib.
    public static bool InitializeThreads() => X11Display.InitializeThreads();
    public static bool IsAvailable => Probe(false);
    public static bool CanControl => Probe(true);

    private static bool Probe(bool control)
    {
        try
        {
            using var display = new X11Display();
            display.Primary();
            using var bitmap = new SKBitmap(1, 1);
            return !control || X11InputSink.Supported(display);
        }
        catch (Exception ex) when (Missing(ex) || ex is InvalidOperationException or TypeInitializationException)
        {
            return false;
        }
    }

    private static void Close()
    {
        source?.Dispose();
        source = null;
    }

    public static void CheckDesktop() => Read(0, 0);
    public static byte[] Capture() => Read(1280, 800);
    public static byte[] CaptureEconomy() => Read(854, 480);
    public static byte[] CaptureFullHD() => Read(1920, 1080);

    public static IDesktopEncoder Encoder() => CreateEncoder(1280, 800);
    public static IDesktopEncoder FullHD() => CreateEncoder(1920, 1080);
    public static IDesktopEncoder Economy() => CreateEncoder(854, 480);

    internal static IDesktopEncoder CreateEncoder(int maxSide, int shortSide, string[]? codecs = null)
    {
        var area = WithSource(s => s.Display.Primary());
        var (w, h) = LinuxVideo.Size(area.Width, area.Height, maxSide, shortSide);
        return LinuxVideo.CreateEncoder(w, h, target => WithSource(s => s.Capture(maxSide, shortSide, target)),
            CheckDesktop, codecs);
    }

    private static byte[] Read(int maxWidth, int maxHeight) =>
        WithSource(s => maxWidth == 0 ? [] : s.Capture(maxWidth, maxHeight));

    private static T WithSource<T>(Func<Source, T> read)
    {
        lock (Gate)
        {
            try
            {
                source ??= new Source();
                source.Display.CheckUnlocked();
                var result = read(source);
                Idle.Change(3000, Timeout.Infinite);
                return result;
            }
            catch { Close(); throw; }
        }
    }

    private sealed class Source : IDisposable
    {
        internal readonly X11Display Display = new();
        private bool? cursor;
        private X11SharedImage? shared;
        private bool tryShared = true;
        private Image layout;

        internal byte[] Capture(int maxWidth, int maxHeight, SKPixmap? video = null)
        {
            var area = Display.Primary();
            if (video != null)
            {
                Require(LinuxVideo.Size(area.Width, area.Height, maxWidth, maxHeight) == (video.Width, video.Height));
                using var surface = SKSurface.Create(video.Info, video.GetPixels(), video.RowBytes);
                DrawScreen(surface.Canvas, area, video.Info);
                DrawCursor(surface.Canvas, area, (float)video.Width / area.Width);
                Require(Display.Primary() == area);
                return [];
            }
            if (area.Height > area.Width) (maxWidth, maxHeight) = (maxHeight, maxWidth);
            double scale = Math.Min(1, Math.Min((double)maxWidth / area.Width, (double)maxHeight / area.Height));
            var info = new SKImageInfo(Math.Max(1, (int)(area.Width * scale)), Math.Max(1, (int)(area.Height * scale)),
                SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var output = new SKBitmap(info);
            using (var canvas = new SKCanvas(output))
            {
                DrawScreen(canvas, area, info);
                DrawCursor(canvas, area, (float)scale);
            }
            using var image = SKImage.FromBitmap(output);
            for (int quality = 86; quality >= 14; quality -= 18)
            {
                using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (jpeg is { Size: > 0 and <= 512 * 1024 })
                {
                    Display.CheckUnlocked();
                    Require(Display.Primary() == area);
                    return jpeg.ToArray();
                }
            }
            throw new InvalidOperationException("Кадр слишком большой");
        }

        private void DrawScreen(SKCanvas canvas, Area area, SKImageInfo target)
        {
            nint raw = 0;
            try
            {
                if (shared != null && (area.Width != layout.Width || area.Height != layout.Height || !shared.Read(area)))
                {
                    shared.Dispose();
                    shared = null;
                }
                nint pixels;
                if (shared == null)
                {
                    raw = XGetImage(Display.Handle, Display.Root, area.X, area.Y, area.Width, area.Height, nuint.MaxValue, 2);
                    Require(raw != 0);
                    layout = Marshal.PtrToStructure<Image>(raw);
                    pixels = layout.Data;
                    layout.Data = 0;
                    Require(pixels != 0 && layout.Width == area.Width && layout.Height == area.Height &&
                            layout.Offset == 0 && layout.Order == 0 && layout.Bits == 32 &&
                            layout.Red == 0xff0000 && layout.Green == 0xff00 && layout.Blue == 0xff &&
                            layout.Stride == area.Width * 4);
                    // The initial XImage establishes the server's real pixel layout.
                    if (tryShared)
                    {
                        shared = X11SharedImage.TryCreate(Display, layout.Stride * area.Height);
                        tryShared = shared != null;
                    }
                }
                else pixels = shared.Pixels;

                var info = new SKImageInfo(area.Width, area.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using var source = SKImage.FromPixels(info, pixels, layout.Stride);
                using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
                canvas.DrawImage(source, SKRect.Create(target.Width, target.Height),
                    new SKSamplingOptions(SKFilterMode.Linear), paint);
            }
            finally { if (raw != 0) XDestroyImage(raw); }
        }

        // XFixes stores premultiplied ARGB in an array of native unsigned longs.
        private unsafe void DrawCursor(SKCanvas canvas, Area area, float scale)
        {
            cursor ??= Display.Supports("XFIXES");
            if (!cursor.Value) return;
            nint raw = 0;
            try
            {
                raw = XFixesGetCursorImage(Display.Handle);
                if (raw == 0) return;
                var c = Marshal.PtrToStructure<PointerImage>(raw);
                if (c.X < area.X || c.X >= area.X + area.Width || c.Y < area.Y || c.Y >= area.Y + area.Height ||
                    c.Pixels == 0 || c.Width is 0 or > 512 || c.Height is 0 or > 512) return;
                using var icon = new SKBitmap(c.Width, c.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                var pixels = (uint*)icon.GetPixels();
                for (int i = 0; i < c.Width * c.Height; i++) pixels[i] = (uint)((nuint*)c.Pixels)[i];
                using var image = SKImage.FromBitmap(icon);
                canvas.DrawImage(image, SKRect.Create((c.X - area.X - c.HotX) * scale, (c.Y - area.Y - c.HotY) * scale,
                    c.Width * scale, c.Height * scale), new SKSamplingOptions(SKFilterMode.Linear));
            }
            catch (Exception ex) when (Missing(ex)) { cursor = false; }
            finally { if (raw != 0) XFree(raw); }
        }

        public void Dispose()
        {
            shared?.Dispose();
            Display.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Image
    {
        public int Width, Height, Offset, Format;
        public nint Data;
        public int Order, Unit, BitOrder, Pad, Depth, Stride, Bits;
        public nuint Red, Green, Blue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerImage
    {
        public short X, Y;
        public ushort Width, Height, HotX, HotY;
        public nuint Serial;
        public nint Pixels;
    }

    [DllImport(Xlib)] private static extern nint XGetImage(nint d, nuint root, int x, int y, int width, int height, nuint mask, int format);
    [DllImport(Xlib)] private static extern int XDestroyImage(nint image);
    [DllImport(Xlib)] private static extern int XFree(nint memory);
    [DllImport("libXfixes.so.3")] private static extern nint XFixesGetCursorImage(nint d);
}
