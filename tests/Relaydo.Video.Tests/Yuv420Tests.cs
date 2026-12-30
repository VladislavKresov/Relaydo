using System;
using Relaydo.Android;
using Xunit;
using Plane = Relaydo.Android.Yuv420.Plane;

namespace Relaydo.Video.Tests;

public class Yuv420Tests
{
    // Keep an independent scalar reference. Check channel order and alpha too.
    private static void Compare(int width, int height, Plane y, Plane u, Plane v)
    {
        var pixels = new byte[width*height*4];
        Yuv420.Convert(width,height,y,u,v,pixels);
        static byte Clip(int n) => (byte)Math.Clamp(n>>8,0,255);
        for (int row = 0; row < height; row++)
        for (int x = 0; x < width; x++)
        {
            int c = 298*(y.Data[row*y.Row + x*y.Step]-16)+128;
            int cb = u.Data[row/2*u.Row + x/2*u.Step]-128;
            int cr = v.Data[row/2*v.Row + x/2*v.Step]-128;
            int i = 4*(row*width+x);
            if (pixels[i] != Clip(c + 516*cb) || pixels[i+1] != Clip(c - 100*cb - 208*cr) ||
                pixels[i+2] != Clip(c + 409*cr) || pixels[i+3] != 255)
                Assert.Fail($"Unexpected BGRA at ({x}, {row})");
        }
    }

    [Fact]
    public void EveryYuvTripleMatchesBt601()
    {
        // Each 2x2 block has its own U,V pair and four distinct Y samples.
        var y = new Plane(new byte[512*512],512,1);
        var u = new Plane(new byte[256*256],256,1);
        var v = new Plane(new byte[256*256],256,1);
        for (int i = 0; i < u.Data.Length; i++)
        {
            u.Data[i] = (byte)i;
            v.Data[i] = (byte)(i>>8);
        }
        for (int level = 0; level < 256; level += 4)
        {
            for (int i = 0; i < y.Data.Length; i++)
                y.Data[i] = (byte)(level + (i&1) + ((i/512 & 1)<<1));
            Compare(512,512,y,u,v);
        }
    }

    [Theory]
    [InlineData(2,2,1,1,1)]
    [InlineData(8,6,1,1,1)]
    [InlineData(16,10,1,2,2)]
    [InlineData(18,14,1,2,2)]
    [InlineData(934,1920,1,2,2)]
    [InlineData(854,480,1,1,1)]
    [InlineData(34,18,2,1,3)]
    public void HandlesPaddedRowsAndTightLastSample(int width, int height, int py, int pu, int pv)
    {
        var random = new Random(14);
        Plane Make(int w, int h, int step, int padding)
        {
            int row = w*step + padding;
            var data = new byte[(h-1)*row + (w-1)*step + 1];
            random.NextBytes(data);
            return new Plane(data,row,step);
        }
        Compare(width,height,Make(width,height,py,4),Make(width/2,height/2,pu,6),Make(width/2,height/2,pv,2));
    }

    [Fact]
    public void RejectsMalformedPlanesBeforeWriting()
    {
        var pixels = new byte[16*16*4];
        var y = new Plane(new byte[256],16,1);
        var uv = new Plane(new byte[64],8,1);
        void Reject(Plane plane) =>
            Assert.Throws<InvalidOperationException>(() => Yuv420.Convert(16,16,y,plane,uv,pixels));
        Reject(uv with { Data = new byte[63] });
        Reject(uv with { Row = 7 });
        Reject(uv with { Step = 0 });
        Reject(uv with { Row = int.MaxValue });
        Reject(uv with { Step = int.MaxValue });
        Assert.Throws<InvalidOperationException>(() => Yuv420.Convert(16,16,y,uv,uv,pixels[..^1]));
        Assert.Throws<InvalidOperationException>(() => Yuv420.Convert(15,16,y,uv,uv,pixels));
        Assert.All(pixels,value => Assert.Equal(0,value));
    }
}
