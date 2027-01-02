using System;
using System.Runtime.InteropServices;

namespace Relaydo.Platform.Desktop.Linux;

/// Native calls shared by the portal source and in-memory codec pipelines.
internal static class GStreamer
{
    internal const string Gst = "libgstreamer-1.0.so.0";
    internal const string App = "libgstapp-1.0.so.0";
    internal const string Video = "libgstvideo-1.0.so.0";
    internal const int Playing = 4;
    internal const int Null = 1;
    internal const uint ErrorOrEos = 1 | 2;
    internal const int Read = 1;

    internal static bool Available(params string[] plugins)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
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
            foreach (var plugin in plugins)
            {
                nint element = gst_element_factory_make(plugin, 0);
                if (element == 0) return false;
                g_object_unref(element);
            }
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    // Public GstMapInfo layout, including its private and reserved pointer arrays.
    [StructLayout(LayoutKind.Sequential)]
    internal struct MapInfo
    {
        internal nint Memory;
        internal int Flags;
        internal nint Data;
        internal nuint Size, MaxSize;
        internal nint User0, User1, User2, User3, Reserved0, Reserved1, Reserved2, Reserved3;
    }

    [DllImport("libgobject-2.0.so.0")] internal static extern void g_object_unref(nint obj);
    [DllImport("libglib-2.0.so.0")] internal static extern void g_error_free(nint error);
    [DllImport(Gst)] private static extern int gst_init_check(nint argc, nint argv, out nint error);
    [DllImport(Gst)] private static extern nint gst_element_factory_make(string factory, nint name);
    [DllImport(Gst)] internal static extern nint gst_parse_launch(string pipeline, out nint error);
    [DllImport(Gst)] internal static extern nint gst_bin_get_by_name(nint bin, string name);
    [DllImport(Gst)] internal static extern nint gst_element_get_bus(nint pipeline);
    [DllImport(Gst)] internal static extern int gst_element_set_state(nint element, int state);
    [DllImport(Gst)] internal static extern nint gst_bus_pop_filtered(nint bus, uint mask);
    [DllImport(Gst)] internal static extern void gst_mini_object_unref(nint obj);
    [DllImport(App)] internal static extern nint gst_app_sink_try_pull_sample(nint sink, ulong timeoutNs);
    [DllImport(Gst)] internal static extern nint gst_sample_get_caps(nint sample);
    [DllImport(Gst)] internal static extern nint gst_sample_get_buffer(nint sample);
    [DllImport(Gst)] internal static extern nint gst_caps_get_structure(nint caps, uint index);
    [DllImport(Gst)] internal static extern int gst_structure_get_int(nint structure, string name, out int value);
    [DllImport(Gst)] internal static extern int gst_buffer_map(nint buffer, out MapInfo info, int flags);
    [DllImport(Gst)] internal static extern void gst_buffer_unmap(nint buffer, ref MapInfo info);
    [DllImport(Video)] internal static extern nint gst_buffer_get_video_meta(nint buffer);
    [DllImport(Video)] internal static extern int gst_video_meta_map(nint meta, uint plane, out MapInfo map, out nint data, out int stride, int flags);
    [DllImport(Video)] internal static extern int gst_video_meta_unmap(nint meta, uint plane, ref MapInfo map);
    [DllImport(Gst)] internal static extern nint gst_buffer_new_allocate(nint allocator, nuint size, nint parameters);
    [DllImport(Gst)] internal static extern nuint gst_buffer_fill(nint buffer, nuint offset, byte[] data, nuint size);
    [DllImport(Gst)] internal static extern nuint gst_buffer_get_size(nint buffer);
    [DllImport(Gst)] internal static extern nuint gst_buffer_extract(nint buffer, nuint offset, [Out] byte[] data, nuint size);
    [DllImport(Gst)] internal static extern int gst_element_send_event(nint element, nint message);
    [DllImport(Gst)] internal static extern void gst_util_set_object_arg(nint obj, string name, string value);
    [DllImport(App)] internal static extern int gst_app_src_push_buffer(nint source, nint buffer);
    [DllImport(Video)] internal static extern nint gst_video_event_new_upstream_force_key_unit(ulong runningTime, int headers, uint count);
}
