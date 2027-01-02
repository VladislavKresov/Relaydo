using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Relaydo.Core;
using SkiaSharp;
using static Relaydo.Platform.Desktop.Linux.GStreamer;

[assembly: InternalsVisibleTo("Relaydo.Wayland.Tests")]
[assembly: InternalsVisibleTo("Relaydo.X11.Tests")]

namespace Relaydo.Platform.Desktop.Linux;

/// One in-memory pipeline per DesktopStreams producer or viewer. Input is supplied
/// only by the approved share. No display, PipeWire remote or file is opened here.
public static class LinuxVideo
{
    private const int MaxFrame = 524288;
    private const string AnnexB = "video/x-h264,stream-format=byte-stream,alignment=au";
    private static readonly string[] Hardware =
    [
        "nvh264enc gop-size=30 bframes=0 zerolatency=true rc-mode=cbr",
        "vah264enc key-int-max=30 b-frames=0",
        "vah264lpenc key-int-max=30 b-frames=0",
        "vaapih264enc keyframe-period=30 max-bframes=0 rate-control=cbr"
    ];

    private static readonly Lazy<bool> DecodeSupport = new(() =>
        Available("appsrc", "h264parse", "avdec_h264", "videoconvert", "appsink"));

    public static bool CanDecode => DecodeSupport.Value;

    public static IDesktopDecoder Decoder(int width, int height)
    {
        Validate(width, height);
        if (!CanDecode) throw new NotSupportedException("No GStreamer H.264 decoder.");
        return new VideoDecoder(width, height);
    }

    internal static (int Width, int Height) Size(int w, int h, int maxSide, int shortSide)
    {
        double scale = Math.Min(1, Math.Min((double)maxSide / Math.Max(w, h), (double)shortSide / Math.Min(w, h)));
        return ((int)(w * scale) & ~1, (int)(h * scale) & ~1);
    }

    private static void Validate(int w, int h)
    {
        if (w is < 16 or > 1920 || h is < 16 or > 1920 || w * h > 1920 * 1080 || ((w | h) & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(w), "Invalid H.264 frame size.");
    }

    internal static IDesktopEncoder CreateEncoder(int w, int h, Action<SKPixmap> capture, Action check, string[]? codecs)
    {
        Validate(w, h);
        if (!Available("appsrc", "videoconvert", "h264parse", "appsink"))
            throw new NotSupportedException("Missing GStreamer H.264 support.");
        return new VideoEncoder(w, h, capture, check, codecs ?? Hardware);
    }

    private sealed class VideoEncoder : IDesktopEncoder, IDesktopKeyFrames, IDesktopRateControl
    {
        private readonly Action<SKPixmap> _capture;
        private readonly Action _check;
        private readonly string[] _codecs;
        private readonly SKImageInfo _image;
        private readonly int _kbps;
        private int _rate = 100;
        private int _next;
        private bool _started;
        private Pipeline _pipeline;

        internal VideoEncoder(int w, int h, Action<SKPixmap> capture, Action check, string[] codecs)
        {
            _image = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
            _capture = capture;
            _check = check;
            _codecs = codecs;
            _kbps = w * h > 1280 * 800 ? 10000 : w * h > 854 * 480 ? 5500 : 2000;
            _pipeline = OpenNext();
        }

        public int Width => _image.Width;
        public int Height => _image.Height;

        private Pipeline OpenNext()
        {
            int fps = Width * Height <= 854 * 480 ? 30 : 60;
            while (_next < _codecs.Length)
            {
                string encoder = _codecs[_next++];
                try
                {
                    return new Pipeline($"video/x-raw,format=BGRA,width={Width},height={Height},framerate={fps}/1",
                        "videoconvert ! video/x-raw,format=NV12 ! " +
                        $"{encoder} name=codec bitrate={_kbps * _rate / 100} ! " +
                        $"h264parse config-interval=-1 ! {AnnexB}");
                }
                catch (CodecException) when (_next < _codecs.Length) { }
            }
            throw new NotSupportedException("No H.264 hardware encoder.");
        }

        public void RequestKeyFrame() => _pipeline.ForceKeyFrame();

        public void ConfigureStream(int ratePercent, bool allowIdle)
        {
            int next = Math.Clamp(ratePercent, 35, 100);
            if (next != _rate)
            {
                _rate = next;
                _pipeline.SetBitrate(_kbps * next / 100);
            }
        }

        public byte[] Capture()
        {
            _check();
            byte[] result;
            try
            {
                result = _pipeline.Encode(_image, _capture);
            }
            catch (CodecException) when (!_started && _next < _codecs.Length)
            {
                // A registered driver may reject the profile when the first buffer
                // arrives. Never mix two encoders once an access unit was returned.
                _pipeline.Dispose();
                _pipeline = OpenNext();
                return [];
            }
            _check(); // A portal may have been revoked while the codec was running.
            if (result.Length > 0) _started = true;
            return result;
        }

        public void Dispose() => _pipeline.Dispose();
    }

    private sealed class VideoDecoder : IDesktopDecoder
    {
        private readonly byte[] _pixels;
        private readonly Pipeline _pipeline;

        internal VideoDecoder(int w, int h)
        {
            _pixels = new byte[4 * w * h];
            _pipeline = new Pipeline(AnnexB, "h264parse ! avdec_h264 name=codec max-threads=1 ! videoconvert ! " +
                $"video/x-raw,format=BGRA,width={w},height={h}");
        }

        public byte[] Decode(byte[] frame)
        {
            if (frame.Length is < 1 or > MaxFrame) throw new ArgumentOutOfRangeException(nameof(frame));
            return _pipeline.Decode(frame, _pixels);
        }

        public void Dispose() => _pipeline.Dispose();
    }

    private sealed class CodecException(string message) : InvalidOperationException(message);

    private sealed class Pipeline : IDisposable
    {
        private nint _pipeline, _source, _codec, _sink, _bus;
        private int _pending;
        private uint _key;

        internal Pipeline(string caps, string chain)
        {
            // Fixed local descriptions only. Data from the peer goes into buffers.
            string spec = $"appsrc name=input is-live=true do-timestamp=true format=time caps=\"{caps}\" ! " +
                chain + " ! appsink name=output max-buffers=2 sync=false wait-on-eos=false enable-last-sample=false";
            try
            {
                _pipeline = gst_parse_launch(spec, out var error);
                if (error != 0)
                {
                    g_error_free(error);
                    throw new CodecException("Cannot construct GStreamer H.264 pipeline.");
                }
                if (_pipeline == 0 || (_source = gst_bin_get_by_name(_pipeline, "input")) == 0 ||
                    (_codec = gst_bin_get_by_name(_pipeline, "codec")) == 0 ||
                    (_sink = gst_bin_get_by_name(_pipeline, "output")) == 0 ||
                    (_bus = gst_element_get_bus(_pipeline)) == 0 || gst_element_set_state(_pipeline, Playing) == 0)
                    throw new CodecException("Cannot start GStreamer H.264 pipeline.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void ForceKeyFrame()
        {
            ObjectDisposedException.ThrowIf(_pipeline == 0, this);
            var request = gst_video_event_new_upstream_force_key_unit(ulong.MaxValue, 1, ++_key);
            if (request != 0) gst_element_send_event(_codec, request);
        }

        internal void SetBitrate(int kbps)
        {
            ObjectDisposedException.ThrowIf(_pipeline == 0, this);
            gst_util_set_object_arg(_codec, "bitrate", kbps.ToString(CultureInfo.InvariantCulture));
        }

        private nint Allocate(int length)
        {
            ObjectDisposedException.ThrowIf(_pipeline == 0, this);
            nint message = gst_bus_pop_filtered(_bus, ErrorOrEos);
            if (message != 0)
            {
                gst_mini_object_unref(message);
                throw new CodecException("H.264 stream stopped.");
            }
            // Never drop a dependent access unit or let appsrc grow without limit.
            if (_pending >= 8) throw new CodecException("H.264 pipeline stalled.");
            nint buffer = gst_buffer_new_allocate(0, (nuint)length, 0);
            if (buffer == 0) throw new CodecException("Cannot allocate video buffer.");
            return buffer;
        }

        internal byte[] Encode(SKImageInfo image, Action<SKPixmap> capture)
        {
            nint buffer = Allocate(image.BytesSize);
            try
            {
                const int write = 2;
                if (gst_buffer_map(buffer, out var map, write) == 0)
                    throw new CodecException("Cannot map H.264 input.");
                try
                {
                    if (map.Data == 0 || map.Size < (nuint)image.BytesSize)
                        throw new CodecException("Incomplete H.264 input.");
                    using var target = new SKPixmap(image, map.Data, image.RowBytes);
                    capture(target);
                }
                finally { gst_buffer_unmap(buffer, ref map); }
                return Process(ref buffer, null);
            }
            finally { if (buffer != 0) gst_mini_object_unref(buffer); }
        }

        internal byte[] Decode(byte[] data, byte[] pixels)
        {
            nint buffer = Allocate(data.Length);
            try
            {
                if (gst_buffer_fill(buffer, 0, data, (nuint)data.Length) != (nuint)data.Length)
                    throw new CodecException("Incomplete access unit.");
                return Process(ref buffer, pixels);
            }
            finally { if (buffer != 0) gst_mini_object_unref(buffer); }
        }

        private byte[] Process(ref nint buffer, byte[]? pixels)
        {
            int status = gst_app_src_push_buffer(_source, buffer);
            buffer = 0; // appsrc takes ownership even on error.
            if (status != 0) throw new CodecException("H.264 input rejected.");
            _pending++;
            nint sample = gst_app_sink_try_pull_sample(_sink, 12_000_000);
            if (sample == 0) return [];
            try
            {
                _pending--;
                nint output = gst_sample_get_buffer(sample);
                nuint length = output == 0 ? 0 : gst_buffer_get_size(output);
                if (length == 0 || (pixels == null ? length > MaxFrame : length != (nuint)pixels.Length))
                    throw new CodecException("Invalid H.264 output size.");
                var result = pixels ?? new byte[(int)length];
                if (gst_buffer_extract(output, 0, result, length) != length)
                    throw new CodecException("Incomplete H.264 output.");
                return result;
            }
            finally { gst_mini_object_unref(sample); }
        }

        public void Dispose()
        {
            if (_pipeline != 0) gst_element_set_state(_pipeline, Null);
            if (_bus != 0) g_object_unref(_bus);
            if (_sink != 0) g_object_unref(_sink);
            if (_codec != 0) g_object_unref(_codec);
            if (_source != 0) g_object_unref(_source);
            if (_pipeline != 0) g_object_unref(_pipeline);
            _pipeline = _source = _codec = _sink = _bus = 0;
        }
    }
}
