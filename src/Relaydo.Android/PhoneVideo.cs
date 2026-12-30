using System;
using System.Linq;
using System.Runtime.InteropServices;
using Android.Media;
using Android.Views;
using Relaydo.Core;

namespace Relaydo.Android;

internal sealed class PhoneEncoder : IDesktopEncoder, IDesktopKeyFrames, IDesktopRateControl
{
    private readonly MediaCodec codec;
    private readonly MediaCodec.BufferInfo info = new();
    private readonly Surface? surface;
    private readonly Action<Surface?> connect;
    private readonly Func<long,long> render;
    private bool idle;
    private int rate = 100;
    private long timestamp, submitted;
    private int Bitrate => Width*Height > 1280*800 ? 12000000 : Width*Height <= 854*480 ? 2100000 : 6000000;
    private byte[] config = [];
    public int Width { get; }
    public int Height { get; }

    internal PhoneEncoder(int width, int height, Action<Surface?> connect, Func<long,long> render)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) throw new NotSupportedException();
        (Width,Height,this.connect,this.render) = (width,height,connect,render);
        using var codecs = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        var hardware = codecs.GetCodecInfos()!.First(c => OperatingSystem.IsAndroidVersionAtLeast(29) && c.IsEncoder && c.IsHardwareAccelerated &&
            c.GetSupportedTypes()!.Contains("video/avc"));
        codec = MediaCodec.CreateByCodecName(hardware.Name!)!;
        try
        {
            using var format = MediaFormat.CreateVideoFormat("video/avc", width, height);
            format.SetInteger("color-format", 0x7f000789); // COLOR_FormatSurface
            format.SetInteger("bitrate", Bitrate);
            format.SetInteger("frame-rate", 60);
            format.SetInteger("i-frame-interval", 1);
            format.SetInteger("max-bframes", 0);
            // Direct projection, on devices without EGL, also needs an idle refresh.
            format.SetLong("repeat-previous-frame-after", 450000);
            codec.Configure(format,null,null,MediaCodecConfigFlags.Encode);
            surface = codec.CreateInputSurface()!;
            codec.Start();
            connect(surface);
        }
        catch { Dispose(); throw; }
    }

    public void ConfigureStream(int ratePercent, bool allowIdle)
    {
        idle = allowIdle;
        int next = Math.Clamp(ratePercent,35,100);
        if (rate == next) return;
        using var args = new global::Android.OS.Bundle();
        args.PutInt(MediaCodec.ParameterKeyVideoBitrate!, Bitrate / 100 * next);
        codec.SetParameters(args);
        rate = next;
    }

    public void RequestKeyFrame()
    {
        timestamp = 0;
        using var args = new global::Android.OS.Bundle();
        args.PutInt(MediaCodec.ParameterKeyRequestSyncFrame!,0);
        codec.SetParameters(args);
    }

    public byte[] Capture()
    {
        long now = Environment.TickCount64;
        long previous = idle && now-submitted < 450 ? timestamp : 0;
        timestamp = render(previous);
        bool unchanged = previous != 0 && timestamp == previous;
        if (!unchanged) submitted = now;
        for (int attempt=0;attempt<4;attempt++)
        {
            int id = (int)codec.DequeueOutputBuffer(info, unchanged ? 0 : 2000);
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
            Yuv420.Plane Read(int i)
            {
                using var plane = p[i];
                using var buf = plane.Buffer!;
                int size = buf.Remaining();
                if (size < 1 || size > 4*1024*1024) throw new InvalidOperationException("Invalid plane size");
                if (planes[i].Length != size) planes[i] = new byte[size];
                var data = planes[i];
                // Direct buffers belong to the codec. Copy only their accessible range,
                // while the image is alive, without an intermediate Java byte array.
                var address = buf.IsDirect ? buf.GetDirectBufferAddress() : IntPtr.Zero;
                if (address != IntPtr.Zero)
                {
                    int start = buf.Position();
                    if (start < 0 || start > buf.Capacity()-size) throw new InvalidOperationException("Invalid plane bounds");
                    Marshal.Copy(address + start,data,0,size);
                    GC.KeepAlive(buf);
                }
                else buf.Get(data);
                return new Yuv420.Plane(data,plane.RowStride,plane.PixelStride);
            }
            Yuv420.Convert(width,height,Read(0),Read(1),Read(2),pixels);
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
