using System;
using System.Linq;
using Android.Media;
using Android.Views;
using Relaydo.Core;

namespace Relaydo.Android;

internal sealed class PhoneEncoder : IDesktopEncoder
{
    private readonly MediaCodec codec;
    private readonly MediaCodec.BufferInfo info = new();
    private readonly Surface? surface;
    private readonly Action<Surface?> connect;
    private readonly Action check;
    private byte[] config = [];
    public int Width { get; }
    public int Height { get; }

    internal PhoneEncoder(int width, int height, Action<Surface?> connect, Action check)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) throw new NotSupportedException();
        (Width,Height,this.connect,this.check) = (width,height,connect,check);
        using var codecs = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        var hardware = codecs.GetCodecInfos()!.First(c => OperatingSystem.IsAndroidVersionAtLeast(29) && c.IsEncoder && c.IsHardwareAccelerated &&
            c.GetSupportedTypes()!.Contains("video/avc"));
        codec = MediaCodec.CreateByCodecName(hardware.Name!)!;
        try
        {
            using var format = MediaFormat.CreateVideoFormat("video/avc", width, height);
            format.SetInteger("color-format", 0x7f000789); // COLOR_FormatSurface
            format.SetInteger("bitrate", width*height > 1280*800 ? 12000000 : width*height <= 854*480 ? 2100000 : 6000000);
            format.SetInteger("frame-rate", 60);
            format.SetInteger("i-frame-interval", 1);
            format.SetInteger("max-bframes", 0);
            format.SetLong("repeat-previous-frame-after", 100000);
            codec.Configure(format,null,null,MediaCodecConfigFlags.Encode);
            surface = codec.CreateInputSurface()!;
            codec.Start();
            connect(surface);
        }
        catch { Dispose(); throw; }
    }

    public byte[] Capture()
    {
        check();
        for (int attempt=0;attempt<4;attempt++)
        {
            int id = (int)codec.DequeueOutputBuffer(info, 2000);
            if (id == -1) return [];
            if (id < 0) continue;
            try
            {
                using var buf = codec.GetOutputBuffer(id)!;
                buf.Position(info.Offset);
                if (info.Size < 1 || info.Size > 512*1024) throw new InvalidOperationException();
                var bytes = new byte[info.Size];
                buf.Get(bytes);
                if ((info.Flags & MediaCodecBufferFlags.CodecConfig) != 0) { config = bytes; continue; }
                return (info.Flags & MediaCodecBufferFlags.KeyFrame) != 0 ? [..config,..bytes] : bytes;
            }
            finally { codec.ReleaseOutputBuffer(id,false); }
        }
        return [];
    }

    public void Dispose()
    {
        try { connect(null); } catch { }
        surface?.Release();
        codec.Release();
        codec.Dispose();
        info.Dispose();
    }
}

internal sealed class PhoneDecoder : IDesktopDecoder
{
    private readonly int width, height;
    private readonly MediaCodec codec;
    private readonly MediaCodec.BufferInfo info = new();
    private readonly byte[] pixels;
    private readonly byte[][] planes = [[],[],[]];
    private long pts;

    internal PhoneDecoder(int width,int height)
    {
        (this.width,this.height) = (width,height);
        pixels = new byte[width*height*4];
        codec = MediaCodec.CreateDecoderByType("video/avc")!;
        try
        {
            using var format = MediaFormat.CreateVideoFormat("video/avc",width,height);
            format.SetInteger("color-format",0x7f420888); // COLOR_FormatYUV420Flexible
            format.SetInteger("max-input-size",512*1024);
            if (OperatingSystem.IsAndroidVersionAtLeast(30)) format.SetInteger("low-latency",1);
            codec.Configure(format,null,null,MediaCodecConfigFlags.None);
            codec.Start();
        }
        catch { Dispose(); throw; }
    }

    public byte[] Decode(byte[] frame)
    {
        try { return DecodeAccessUnit(frame); }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("Relaydo", $"H.264 decoder {width}x{height}: {ex.GetType().Name} {ex.Message}");
            throw;
        }
    }

    private byte[] DecodeAccessUnit(byte[] frame)
    {
        var index = codec.DequeueInputBuffer(80000);
        if (index < 0) throw new InvalidOperationException("No input buffer");
        using var input = codec.GetInputBuffer(index)!;
        input.Clear();
        input.Put(frame);
        codec.QueueInputBuffer(index,0,frame.Length,pts,MediaCodecBufferFlags.None);
        pts += 16667;
        int id = (int)codec.DequeueOutputBuffer(info,8000);
        if (id == -2) id = (int)codec.DequeueOutputBuffer(info,8000);
        if (id < 0) return [];
        try
        {
            using var image = codec.GetOutputImage(id)!;
            var p = image.GetPlanes()!;
            using var crop = image.CropRect;
            if (image.Width < width || image.Height < height || image.Width > ((width+15)&~15) ||
                image.Height > ((height+15)&~15) || p.Length != 3 || crop?.Left > 0 || crop?.Top > 0)
                throw new InvalidOperationException($"Unexpected layout {image.Width}x{image.Height}, {p.Length} planes");
            for (int i=0;i<3;i++)
            {
                using var buf = p[i].Buffer!;
                int size = buf.Remaining();
                if (size > 4*1024*1024) throw new InvalidOperationException();
                if (planes[i].Length != size) planes[i] = new byte[size];
                buf.Get(planes[i]);
            }
            int sy = p[0].RowStride, su = p[1].RowStride, sv = p[2].RowStride;
            int py = p[0].PixelStride, pu = p[1].PixelStride, pv = p[2].PixelStride;
            static byte Clip(int n) => (byte)Math.Clamp(n>>8,0,255);
            System.Threading.Tasks.Parallel.For(0, 4, band =>
            {
                int first = band*height/4, end = (band+1)*height/4;
                int pos = 4*first*width;
                var (luma,cb,cr) = (planes[0],planes[1],planes[2]);
                for (int y=first;y<end;y++)
                for (int x=0;x<width;x++)
                {
                    int c=298*(luma[y*sy+x*py]-16)+128;
                    int u=cb[y/2*su+x/2*pu]-128, v=cr[y/2*sv+x/2*pv]-128;
                    pixels[pos++] = Clip(c+516*u);
                    pixels[pos++] = Clip(c-100*u-208*v);
                    pixels[pos++] = Clip(c+409*v);
                    pixels[pos++] = 255;
                }
            });
            return pixels;
        }
        finally { codec.ReleaseOutputBuffer(id,false); }
    }

    public void Dispose()
    {
        codec.Release();
        codec.Dispose();
        info.Dispose();
    }
}
