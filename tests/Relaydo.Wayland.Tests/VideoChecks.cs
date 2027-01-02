using System;
using System.IO;
using Relaydo.Core;
using Relaydo.Platform.Desktop.Linux;

internal static class VideoChecks
{
    // CI runs headless. Use a real low-latency AVC encoder in the production
    // pipeline, after a deliberately missing first candidate. Never used by hosts.
    internal static string[] Encoders =>
        ["relaydomissingencoder", "x264enc tune=zerolatency speed-preset=ultrafast bframes=0 key-int-max=30"];

    private static bool HasNal(byte[] data, int type)
    {
        for (int i = 3; i < data.Length; i++)
            if (data[i - 3] == 0 && data[i - 2] == 0 && data[i - 1] == 1 && (data[i] & 31) == type)
                return true;
        return false;
    }

    internal static void Verify(IDesktopEncoder encoder, int width, int height, bool red)
    {
        if (!LinuxVideo.CanDecode || encoder.Width != width || encoder.Height != height)
            throw new InvalidDataException("H.264 unavailable or unexpected dimensions.");
        using var decoder = LinuxVideo.Decoder(width, height);
        bool first = true, decoded = false, requested = false;
        int sync = 0;
        for (int i = 0; i < 50; i++)
        {
            var data = encoder.Capture();
            if (data.Length == 0) continue;
            bool idr = HasNal(data, 5);
            if (data.Length > 524288 || (!idr && (first || !HasNal(data, 1))) ||
                (idr && (!HasNal(data, 7) || !HasNal(data, 8))))
                throw new InvalidDataException("Expected Relaydo Annex B access units with SPS/PPS at every IDR.");
            first = false;
            if (idr) sync++;
            var bgra = decoder.Decode(data);
            if (bgra.Length == 0) continue;
            int pixel = 4 * (24 * width + 24);
            if (bgra.Length != 4 * width * height || bgra[pixel + 3] != 255 ||
                (red ? bgra[pixel + 2] < 190 || bgra[pixel] > 70 : bgra[pixel] < 190 || bgra[pixel + 2] > 70))
                throw new InvalidDataException("Decoded pixels do not match the test source.");
            decoded = true;
            if (!requested)
            {
                ((IDesktopRateControl)encoder).ConfigureStream(75, false);
                ((IDesktopKeyFrames)encoder).RequestKeyFrame();
                requested = true;
            }
            else if (sync >= 2) break;
        }
        if (!decoded || sync < 2) throw new InvalidDataException("H.264 decoder or keyframe recovery stalled.");
        Console.WriteLine($"Passed H.264 Annex B and BGRA round trip at {width}x{height}.");
    }
}
