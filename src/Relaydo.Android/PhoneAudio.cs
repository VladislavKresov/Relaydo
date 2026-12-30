using System;
using Android.Media;
using Android.Media.Projection;
using Relaydo.Core;

namespace Relaydo.Android;

internal sealed class PhoneAudio : IDesktopAudio
{
    private readonly AudioRecord? capture;
    private readonly AudioTrack? player;
    private readonly Action? check;
    private readonly byte[] buffer = new byte[5760];

    internal PhoneAudio(MediaProjection? projection = null, Action? check = null)
    {
        this.check = check;
        using var format = new AudioFormat.Builder()
            .SetEncoding(Encoding.Pcm16bit)!
            .SetChannelMask(projection == null ? ChannelOut.Mono : (ChannelOut)ChannelIn.Mono)!
            .SetSampleRate(24000)!.Build()!;
        try
        {
            if (projection == null)
            {
                using var attrs = new AudioAttributes.Builder()!.SetUsage(AudioUsageKind.Media)!.Build()!;
                player = new AudioTrack.Builder().SetAudioAttributes(attrs)!.SetAudioFormat(format)!
                    .SetBufferSizeInBytes(Math.Max(5760, AudioTrack.GetMinBufferSize(24000,ChannelOut.Mono,Encoding.Pcm16bit)))!
                    .Build()!;
                player.Play();
            }
            else
            {
                if (!OperatingSystem.IsAndroidVersionAtLeast(29)) throw new NotSupportedException();
                using var config = new AudioPlaybackCaptureConfiguration.Builder(projection)
                    .AddMatchingUsage(AudioUsageKind.Media)!.AddMatchingUsage(AudioUsageKind.Game)!
                    .AddMatchingUsage(AudioUsageKind.Unknown)!.Build()!;
                capture = new AudioRecord.Builder().SetAudioPlaybackCaptureConfig(config)!
                    .SetAudioFormat(format)!
                    .SetBufferSizeInBytes(Math.Max(5760, AudioRecord.GetMinBufferSize(24000,ChannelIn.Mono,Encoding.Pcm16bit)))!
                    .Build()!;
                capture.StartRecording();
            }
        }
        catch { Dispose(); throw; }
    }

    public byte[] Read()
    {
        check!();
        int n = capture!.Read(buffer,0,buffer.Length,1); // READ_NON_BLOCKING
        if (n < 0) throw new InvalidOperationException("Системный звук недоступен");
        return buffer.AsSpan(0,n).ToArray();
    }

    public void Write(byte[] data)
    {
        if (player!.Write(data,0,data.Length) < 0) throw new InvalidOperationException("Ошибка аудиовыхода");
    }

    public void Dispose()
    {
        capture?.Release();
        capture?.Dispose();
        player?.Release();
        player?.Dispose();
    }
}
