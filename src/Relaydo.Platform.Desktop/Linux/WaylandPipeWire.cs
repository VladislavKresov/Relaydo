using System;
using static Relaydo.Platform.Desktop.Linux.GStreamer;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;

namespace Relaydo.Platform.Desktop.Linux;

/// A single appsink owned by one portal session. Never opens a default PipeWire remote.
internal sealed class WaylandPipeWire : IDisposable
{
    private nint _pipeline, _sink, _bus, _sample;
    private readonly object _gate = new();
    private byte[]? _lastFrame;
    private int _profile;

    internal static bool Probe() => Available("pipewiresrc", "videoconvert", "appsink");

    internal WaylandPipeWire(SafeFileHandle fd, uint node, ulong? serial)
    {
        if (fd.IsInvalid || fd.IsClosed || node == uint.MaxValue)
            throw new InvalidOperationException("Invalid portal stream.");
        // PipeWire duplicates this descriptor. The caller holds it until the pipeline has stopped.
        var target = serial.HasValue ? $"target-object={serial.Value}" : $"path={node}";
        var spec = $"pipewiresrc fd={fd.DangerousGetHandle().ToInt32()} {target} ! " +
                   "videoconvert ! video/x-raw,format=BGRA ! " +
                   "appsink name=frames drop=true max-buffers=1 sync=false wait-on-eos=false enable-last-sample=false";
        try
        {
            _pipeline = gst_parse_launch(spec, out var error);
            if (error != 0)
            {
                g_error_free(error);
                throw new InvalidOperationException("PipeWire pipeline could not be created.");
            }
            if (_pipeline == 0 || (_sink = gst_bin_get_by_name(_pipeline, "frames")) == 0 ||
                (_bus = gst_element_get_bus(_pipeline)) == 0 || gst_element_set_state(_pipeline, Playing) == 0)
                throw new InvalidOperationException("PipeWire stream could not start.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool Poll()
    {
        nint message = gst_bus_pop_filtered(_bus, ErrorOrEos);
        if (message != 0)
        {
            gst_mini_object_unref(message);
            throw new InvalidOperationException("PipeWire stream ended.");
        }
        nint next = gst_app_sink_try_pull_sample(_sink, 40_000_000); // 40 ms, or immediately on a frame
        if (next == 0) return false;
        lock (_gate)
        {
            if (_sample != 0) gst_mini_object_unref(_sample);
            _sample = next;
            _lastFrame = null;
        }
        return true;
    }

    private (int Width, int Height) Dimensions()
    {
        if (_sample == 0) throw new InvalidOperationException("No screen frame.");
        var caps = gst_sample_get_caps(_sample);
        var info = caps == 0 ? 0 : gst_caps_get_structure(caps, 0);
        if (info == 0 || gst_structure_get_int(info, "width", out int w) == 0 ||
            gst_structure_get_int(info, "height", out int h) == 0 ||
            w is < 1 or > 16384 || h is < 1 or > 16384)
            throw new InvalidOperationException("Invalid PipeWire frame dimensions.");
        return (w, h);
    }

    internal (int Width, int Height) VideoSize(int maxSide, int shortSide)
    {
        lock (_gate)
        {
            var (w, h) = Dimensions();
            return LinuxVideo.Size(w, h, maxSide, shortSide);
        }
    }

    internal byte[] Capture(int maxSide, int shortSide, SKPixmap? video = null)
    {
        lock (_gate)
        {
            if (video == null && _lastFrame is not null && _profile == maxSide) return _lastFrame;
            var (w, h) = Dimensions();
            var buffer = gst_sample_get_buffer(_sample);
            if (buffer == 0) throw new InvalidOperationException("Missing PipeWire frame buffer.");

            // Preserve row padding and offsets supplied by the producer. With no video
            // metadata raw BGRA uses tightly packed rows by GStreamer's default layout.
            nint meta = gst_buffer_get_video_meta(buffer);
            nint pixels;
            int stride;
            MapInfo map;
            if (meta != 0)
            {
                if (gst_video_meta_map(meta, 0, out map, out pixels, out stride, Read) == 0)
                    throw new InvalidOperationException("Cannot map PipeWire video plane.");
            }
            else
            {
                if (gst_buffer_map(buffer, out map, Read) == 0)
                    throw new InvalidOperationException("Cannot read PipeWire buffer.");
                stride = w * 4;
                pixels = map.Data;
            }
            try
            {
                long offset = pixels - map.Data;
                if (pixels == 0 || map.Data == 0 || stride < w * 4 || offset < 0 ||
                    (ulong)offset + (ulong)stride * (uint)(h - 1) + (uint)w * 4 > map.Size)
                    throw new InvalidOperationException("Invalid PipeWire row layout.");
                var scale = Math.Min(1, Math.Min((double)maxSide / Math.Max(w,h), (double)shortSide / Math.Min(w,h)));
                var image = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using var source = new SKPixmap(image, pixels, stride);
                if (video != null)
                {
                    if (LinuxVideo.Size(w, h, maxSide, shortSide) != (video.Width, video.Height) ||
                        !source.ScalePixels(video, new SKSamplingOptions(SKFilterMode.Linear)))
                        throw new InvalidOperationException("Cannot resize PipeWire video frame.");
                    return [];
                }
                using var bitmap = scale < 1 ? new SKBitmap(image.WithSize(Math.Max(1, (int)(w * scale)), Math.Max(1, (int)(h * scale)))) : null;
                using var target = bitmap?.PeekPixels();
                if (target != null && !source.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear)))
                    throw new InvalidOperationException("Cannot resize PipeWire frame.");
                for (int quality = 86; quality >= 14; quality -= 18)
                {
                    using var data = (target ?? source).Encode(SKEncodedImageFormat.Jpeg, quality);
                    if (data is { Size: > 0 and <= 524288 })
                    {
                        _profile = maxSide;
                        return _lastFrame = data.ToArray();
                    }
                }
                throw new InvalidOperationException("Screen frame too large.");
            }
            finally
            {
                if (meta != 0) gst_video_meta_unmap(meta, 0, ref map);
                else gst_buffer_unmap(buffer, ref map);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _lastFrame = null;
            if (_sample != 0) gst_mini_object_unref(_sample);
            _sample = 0;
        }
        if (_pipeline != 0) gst_element_set_state(_pipeline, Null);
        if (_sink != 0) g_object_unref(_sink);
        if (_bus != 0) g_object_unref(_bus);
        if (_pipeline != 0) g_object_unref(_pipeline);
        _pipeline = _sink = _bus = 0;
    }
}
