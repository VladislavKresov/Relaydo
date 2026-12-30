using System;
using System.Runtime.InteropServices;

namespace Relaydo.Platform.Desktop.Linux;

/// Optional MIT-SHM 1.2 acceleration over the private local X connection.
/// Use the server's anonymous file descriptor, never a public SysV segment.
/// XCB checked replies keep a rejected SHM request out of the application's
/// process-wide Xlib error handler. Plain XGetImage remains the fallback.
internal sealed class X11SharedImage : IDisposable
{
    private const string Shm = "libxcb-shm.so.0";
    private readonly nint connection;
    private readonly uint root, segment;
    private readonly int size;
    internal nint Pixels { get; private set; }

    private X11SharedImage(nint connection, uint root, uint segment, int size, nint pixels)
    {
        this.connection = connection;
        this.root = root;
        this.segment = segment;
        this.size = size;
        Pixels = pixels;
    }

    internal static X11SharedImage? TryCreate(X11Display display, int size)
    {
        if (!Environment.Is64BitProcess || !display.Supports("MIT-SHM")) return null;
        try
        {
            nint c = XGetXCBConnection(display.Handle);
            if (c == 0) return null;
            nint version = xcb_shm_query_version_reply(c, xcb_shm_query_version(c), 0);
            if (version == 0) return null;
            bool modern = Marshal.ReadInt16(version, 8) == 1 && Marshal.ReadInt16(version, 10) >= 2;
            free(version);
            if (!modern) return null;
            uint id = xcb_generate_id(c);
            var cookie = xcb_shm_create_segment(c, id, (uint)size, 0);
            nint reply = xcb_shm_create_segment_reply(c, cookie, 0);
            if (reply == 0) return null;
            nint pixels = 0;
            try
            {
                if (Marshal.ReadByte(reply, 1) != 1) return null;
                nint descriptors = xcb_shm_create_segment_reply_fds(c, reply);
                if (descriptors == 0) return null;
                int fd = Marshal.ReadInt32(descriptors);
                try
                {
                    if (lseek(fd, 0, 2) < size) return null;
                    const int Read = 1, Shared = 1;
                    nint mapping = mmap(0, (nuint)size, Read, Shared, fd, 0);
                    if (mapping == -1 || mapping == 0) return null;
                    pixels = mapping;
                    return new X11SharedImage(c, (uint)display.Root, id, size, mapping);
                }
                finally { close(fd); }
            }
            finally
            {
                free(reply);
                if (pixels == 0) xcb_shm_detach(c, id);
            }
        }
        catch (Exception ex) when (X11Display.Missing(ex)) { return null; }
    }

    internal bool Read(X11Display.Area area)
    {
        var request = xcb_shm_get_image(connection, root, (short)area.X, (short)area.Y,
            (ushort)area.Width, (ushort)area.Height, uint.MaxValue, 2, segment, 0);
        nint reply = xcb_shm_get_image_reply(connection, request, 0);
        if (reply == 0) return false;
        int bytes = Marshal.ReadInt32(reply, 12);
        free(reply);
        return bytes == size;
    }

    public void Dispose()
    {
        if (Pixels == 0) return;
        xcb_shm_detach(connection, segment);
        munmap(Pixels, (nuint)size);
        Pixels = 0;
    }

    [DllImport("libX11-xcb.so.1")] private static extern nint XGetXCBConnection(nint display);
    [DllImport("libxcb.so.1")] private static extern uint xcb_generate_id(nint c);
    [DllImport(Shm)] private static extern uint xcb_shm_query_version(nint c);
    [DllImport(Shm)] private static extern nint xcb_shm_query_version_reply(nint c, uint cookie, nint error);
    [DllImport(Shm)] private static extern uint xcb_shm_create_segment(nint c, uint id, uint size, byte readOnly);
    [DllImport(Shm)] private static extern nint xcb_shm_create_segment_reply(nint c, uint cookie, nint error);
    [DllImport(Shm)] private static extern nint xcb_shm_create_segment_reply_fds(nint c, nint reply);
    [DllImport(Shm)] private static extern uint xcb_shm_get_image(nint c, uint root, short x, short y, ushort w, ushort h, uint mask, byte format, uint id, uint offset);
    [DllImport(Shm)] private static extern nint xcb_shm_get_image_reply(nint c, uint cookie, nint error);
    [DllImport(Shm)] private static extern uint xcb_shm_detach(nint c, uint id);
    [DllImport("libc")] private static extern nint mmap(nint address, nuint length, int protection, int flags, int fd, long offset);
    [DllImport("libc")] private static extern int munmap(nint address, nuint length);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc")] private static extern long lseek(int fd, long offset, int whence);
    [DllImport("libc")] private static extern void free(nint p);
}
