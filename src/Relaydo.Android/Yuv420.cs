using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Relaydo.Android;

/// MediaCodec flexible YUV 4:2:0 to opaque BGRA. Use the
/// limited-range BT.601 coefficients and round before clamping.
internal static class Yuv420
{
    internal readonly record struct Plane(byte[] Data, int Row, int Step)
    {
        internal void Validate(int width, int height)
        {
            long last = (width-1L)*Step;
            if (Step < 1 || Row <= last || (height-1L)*Row + last >= Data.Length)
                throw new InvalidOperationException("Invalid YUV plane layout");
        }
    }

    internal static void Convert(int width, int height, Plane y, Plane u, Plane v, byte[] bgra)
    {
        if (width <= 0 || height <= 0 || ((width|height)&1) != 0 ||
            bgra.Length != checked(width*height*4) || !BitConverter.IsLittleEndian)
            throw new InvalidOperationException("Invalid BGRA layout");
        y.Validate(width,height);
        u.Validate(width/2,height/2);
        v.Validate(width/2,height/2);

        // A pair of rows shares the same chroma samples. Keep whole pairs together.
        int bands = Math.Min(4,Math.Min(Environment.ProcessorCount,height/2));
        Parallel.For(0,bands,band =>
        {
            int first = band*(height/2)/bands, end = (band+1)*(height/2)/bands;
            var pixels = MemoryMarshal.Cast<byte,uint>(bgra.AsSpan());
            for (int row = first; row < end; row++)
            {
                var top = y.Data.AsSpan(2*row*y.Row);
                var bottom = top[y.Row..];
                var cb = u.Data.AsSpan(row*u.Row);
                var cr = v.Data.AsSpan(row*v.Row);
                var a = pixels.Slice(2*row*width,width);
                var b = pixels.Slice((2*row+1)*width,width);
                for (int x = 0; x < width; x += 2)
                {
                    int du = cb[x/2*u.Step]-128, dv = cr[x/2*v.Step]-128;
                    int blue = 516*du, green = -100*du - 208*dv, red = 409*dv;
                    int i = x*y.Step;
                    a[x]   = Pixel(top[i],blue,green,red);
                    a[x+1] = Pixel(top[i+y.Step],blue,green,red);
                    b[x]   = Pixel(bottom[i],blue,green,red);
                    b[x+1] = Pixel(bottom[i+y.Step],blue,green,red);
                }
            }
        });
    }

    // Before clamping the three BT.601 channels span [-277,534]. This 1 KiB
    // table replaces three unpredictable branches per pixel on Android Mono.
    private const int Bias = 320;
    private static readonly byte[] clip = BuildClip();

    private static byte[] BuildClip()
    {
        var table = new byte[1024];
        for (int i = 0; i < table.Length; i++)
            table[i] = (byte)Math.Clamp(i-Bias,0,255);
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Pixel(byte y, int blue, int green, int red)
    {
        int c = 298*(y-16) + 128 + (Bias<<8);
        var table = clip;
        return 0xff000000u | (uint)table[(c+blue)>>8] |
               (uint)table[(c+green)>>8]<<8 | (uint)table[(c+red)>>8]<<16;
    }
}
