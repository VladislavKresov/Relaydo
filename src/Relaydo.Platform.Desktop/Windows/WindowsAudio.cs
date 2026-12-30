using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsAudio : IDesktopAudio
{
    private IntPtr device;
    private readonly byte[] buffer = new byte[5760];

    public WindowsAudio(bool recording) =>
        Marshal.ThrowExceptionForHR(audio_open(recording ? 1 : 0, out device));

    public byte[] Read()
    {
        PrimaryScreen.CheckDesktop();
        int n = audio_read(device, buffer, buffer.Length);
        if (n < 0) Marshal.ThrowExceptionForHR(n);
        return buffer.AsSpan(0, n).ToArray();
    }

    public void Write(byte[] data) => Marshal.ThrowExceptionForHR(audio_write(device, data, data.Length));

    public void Dispose()
    {
        audio_close(device);
        device = IntPtr.Zero;
    }

    private const string Bridge = "Relaydo.Video.dll";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern int audio_open(int recording, out IntPtr device);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern int audio_read(IntPtr device, [Out] byte[] data, int length);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern int audio_write(IntPtr device, byte[] data, int length);
    [DllImport(Bridge), DefaultDllImportSearchPaths(Search)]
    private static extern void audio_close(IntPtr device);
}
