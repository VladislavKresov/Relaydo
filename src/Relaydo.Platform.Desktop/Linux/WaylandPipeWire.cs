using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;

namespace Relaydo.Platform.Desktop.Linux;

/// A single appsink owned by one portal session. Never opens a default PipeWire remote.
internal sealed class WaylandPipeWire : IDisposable
{
    private const string Gst = "libgstreamer-1.0.so.0";
    private const string App = "libgstapp-1.0.so.0";
    private const string Video = "libgstvideo-1.0.so.0";
    private const int Playing = 4;
    private const int Null = 1;
    private const uint ErrorOrEos = 1 | 2;
    private const int Read = 1;
    private nint _pipeline, _sink, _bus, _sample;
    private readonly object _gate = new();
    private byte[]? _lastFrame;
    private int _profile;

    internal static bool Probe()
    {
        if (gst_init_check(0, 0, out var error) == 0)
        {
            if (error != 0) g_error_free(error);
            return false;
        }
        foreach (var library in new[] { Video, App })
        {
            if (!NativeLibrary.TryLoad(library, out var handle)) return false;
            NativeLibrary.Free(handle);
        }
        foreach (var plugin in new[] { "pipewiresrc", "videoconvert", "appsink" })
        {
            nint element = gst_element_factory_make(plugin, 0);
            if (element == 0) return false;
            g_object_unref(element);
        }
        return true;
    }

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

    internal byte[] Capture(int maxSide, int shortSide)
    {
        lock (_gate)
        {
            if (_sample == 0) throw new InvalidOperationException("No screen frame.");
            if (_lastFrame is not null && _profile == maxSide) return _lastFrame;

            var caps = gst_sample_get_caps(_sample);
            var buffer = gst_sample_get_buffer(_sample);
            var info = caps == 0 ? 0 : gst_caps_get_structure(caps, 0);
            if (buffer == 0 || info == 0 || gst_structure_get_int(info, "width", out int w) == 0 ||
                gst_structure_get_int(info, "height", out int h) == 0 ||
                w is < 1 or > 16384 || h is < 1 or > 16384)
                throw new InvalidOperationException("Invalid PipeWire frame dimensions.");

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

    // Public GstMapInfo layout, including its private and reserved pointer arrays.
    [StructLayout(LayoutKind.Sequential)]
    private struct MapInfo
    {
        internal nint Memory;
        internal int Flags;
        internal nint Data;
        internal nuint Size, MaxSize;
        internal nint User0, User1, User2, User3, Reserved0, Reserved1, Reserved2, Reserved3;
    }

    [DllImport("libgobject-2.0.so.0")] private static extern void g_object_unref(nint obj);
    [DllImport("libglib-2.0.so.0")] private static extern void g_error_free(nint error);
    [DllImport(Gst)] private static extern int gst_init_check(nint argc, nint argv, out nint error);
    [DllImport(Gst)] private static extern nint gst_element_factory_make(string factory, nint name);
    [DllImport(Gst)] private static extern nint gst_parse_launch(string pipeline, out nint error);
    [DllImport(Gst)] private static extern nint gst_bin_get_by_name(nint bin, string name);
    [DllImport(Gst)] private static extern nint gst_element_get_bus(nint pipeline);
    [DllImport(Gst)] private static extern int gst_element_set_state(nint element, int state);
    [DllImport(Gst)] private static extern nint gst_bus_pop_filtered(nint bus, uint mask);
    [DllImport(Gst)] private static extern void gst_mini_object_unref(nint obj);
    [DllImport(App)] private static extern nint gst_app_sink_try_pull_sample(nint sink, ulong timeoutNs);
    [DllImport(Gst)] private static extern nint gst_sample_get_caps(nint sample);
    [DllImport(Gst)] private static extern nint gst_sample_get_buffer(nint sample);
    [DllImport(Gst)] private static extern nint gst_caps_get_structure(nint caps, uint index);
    [DllImport(Gst)] private static extern int gst_structure_get_int(nint structure, string name, out int value);
    [DllImport(Gst)] private static extern int gst_buffer_map(nint buffer, out MapInfo info, int flags);
    [DllImport(Gst)] private static extern void gst_buffer_unmap(nint buffer, ref MapInfo info);
    [DllImport(Video)] private static extern nint gst_buffer_get_video_meta(nint buffer);
    [DllImport(Video)] private static extern int gst_video_meta_map(nint meta, uint plane, out MapInfo map, out nint data, out int stride, int flags);
    [DllImport(Video)] private static extern int gst_video_meta_unmap(nint meta, uint plane, ref MapInfo map);
}
