using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SkiaSharp;

namespace Relaydo.Platform.Desktop.Windows;

/// One frame of the primary display, requested only while the host is sharing.
[SupportedOSPlatform("windows")]
public static class PrimaryScreen
{
    private const uint Copy = 0x00CC0020, CaptureLayered = 0x40000000;
    private const int Halftone = 4;
    private const int InputDesktop = 6;
    private const int MaxFrame = 512 * 1024;

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Основной экран Windows недоступен. Демонстрация остановлена.");
    }

    internal static void CheckDesktop() =>
        Check(GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), InputDesktop,
            out int active, sizeof(int), out _) && active != 0);

    internal static (int, int) VideoSize()
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        Check(w > 0 && h > 0);
        double scale = Math.Min(1, Math.Min(1280.0 / w, 800.0 / h));
        return ((int)(w * scale) & ~15, (int)(h * scale) & ~15);
    }

    public static byte[] Capture() => CaptureVideo(0, 0, null);

    internal static byte[] CaptureVideo(int targetWidth, int targetHeight, Func<IntPtr, byte[]>? encode)
    {
        CheckDesktop();
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        Check(w > 0 && h > 0);
        double scale = Math.Min(1, Math.Min(1280.0 / w, 800.0 / h));
        int width = Math.Max(1, (int)(w * scale)), height = Math.Max(1, (int)(h * scale));
        if (encode != null)
        {
            Check(VideoSize() == (targetWidth, targetHeight));
            width = targetWidth;
            height = targetHeight;
        }
        var header = new BitmapInfo
        {
            Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32
        };

        IntPtr screen = GetDC(IntPtr.Zero);
        Check(screen != IntPtr.Zero);
        IntPtr memory = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            memory = CreateCompatibleDC(screen);
            Check(memory != IntPtr.Zero);
            bitmap = CreateDIBSection(screen, ref header, 0, out var pixels, IntPtr.Zero, 0);
            Check(bitmap != IntPtr.Zero && pixels != IntPtr.Zero);
            previous = SelectObject(memory, bitmap);
            Check(previous != IntPtr.Zero);
            SetStretchBltMode(memory, encode != null ? 3 : Halftone);
            SetBrushOrgEx(memory, 0, 0, IntPtr.Zero);
            Check(StretchBlt(memory, 0, 0, width, height, screen, 0, 0, w, h, Copy | CaptureLayered));
            var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            if (GetCursorInfo(ref cursor) && cursor.Flags == 1 && cursor.X >= 0 && cursor.X < w && cursor.Y >= 0 && cursor.Y < h)
            {
                int size = Math.Max(12, (int)(GetSystemMetrics(13) * scale));
                DrawIconEx(memory, (int)(cursor.X * scale), (int)(cursor.Y * scale), cursor.Handle, size, size, 0, IntPtr.Zero, 3);
            }
            Check(GdiFlush());
            CheckDesktop();
            if (encode != null) return encode(pixels);
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var image = SKImage.FromPixels(info, pixels, width * 4);
            for (int quality = 78; quality >= 30; quality -= 24)
            {
                using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (jpeg is { Size: > 0 and <= MaxFrame }) return jpeg.ToArray();
            }
            throw new InvalidOperationException("Кадр слишком большой");
        }
        finally
        {
            if (previous != IntPtr.Zero) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 44)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public ushort Planes, BitCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size, Flags;
        public IntPtr Handle;
        public int X, Y;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern bool GetUserObjectInformationW(IntPtr desktop, int index, out int value, int size, out int needed);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, uint step, IntPtr brush, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr target, int x, int y, int w, int h, IntPtr source, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
