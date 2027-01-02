using System;

namespace Relaydo.Android;

internal readonly record struct ProjectionSize(int Width, int Height)
{
    internal ProjectionSize Fit(int longest)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height);
        int shortest = longest switch { 1920 => 1080, 1280 => 800, _ => 480 };
        double scale = Math.Min(1, Math.Min((double)longest / Math.Max(Width, Height),
            (double)shortest / Math.Min(Width, Height)));
        // AVC input surfaces require even dimensions, including narrow split-screen windows.
        return new(Math.Max(16, (int)Math.Round(Width * scale) & ~1),
            Math.Max(16, (int)Math.Round(Height * scale) & ~1));
    }

    // Existing MediaCodec surfaces keep their dimensions when a shared app rotates.
    internal (int x, int y, int width, int height) Viewport(int targetWidth, int targetHeight)
    {
        double scale = Math.Min((double)targetWidth / Width, (double)targetHeight / Height);
        int width = Math.Max(1, (int)Math.Round(Width * scale));
        int height = Math.Max(1, (int)Math.Round(Height * scale));
        return ((targetWidth - width) / 2, (targetHeight - height) / 2, width, height);
    }
}
