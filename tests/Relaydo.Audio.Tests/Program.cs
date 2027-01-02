using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using Relaydo.Platform.Desktop.Linux;

// Only run against the disposable server created by run.sh.
var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
if (!OperatingSystem.IsLinux() || runtime?.StartsWith("/tmp/relaydo-audio.", StringComparison.Ordinal) != true ||
    Environment.GetEnvironmentVariable("PULSE_SERVER") != $"unix:{runtime}/pulse/native")
    throw new InvalidOperationException("Run the isolated tests via bash tests/Relaydo.Audio.Tests/run.sh.");
if (!LinuxAudio.CanCapture || !LinuxAudio.CanPlay)
    throw new InvalidOperationException("The PulseAudio client library could not be loaded.");

// A 1 kHz tone sampled at 24 kHz. Only the output monitor carries this
// signal. run.sh sets an independent, silent source as the default input.
const int Period = 24;
byte[] tone = new byte[480 * 2];
for (int i = 0; i < tone.Length / 2; i++)
    BinaryPrimitives.WriteInt16LittleEndian(tone.AsSpan(i * 2), (short)(12000 * Math.Sin(Math.Tau * i / Period)));

using var monitor = new LinuxAudio(true);
using var player = new LinuxAudio(false);
var timer = Stopwatch.StartNew();
int samples = 0, detected = 0;
double sine = 0, cosine = 0;
while (timer.Elapsed < TimeSpan.FromSeconds(7))
{
    player.Write(tone);
    Thread.Sleep(10);
    byte[] data = monitor.Read();
    if (data.Length % 2 != 0 || data.Length > 120 * 48)
        throw new InvalidOperationException($"Unexpected PCM chunk size {data.Length}.");
    for (int i = 0; i < data.Length; i += 2)
    {
        short pcm = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i));
        double angle = Math.Tau * (samples % Period) / Period;
        sine += pcm * Math.Sin(angle);
        cosine += pcm * Math.Cos(angle);
        // Match ten consecutive 10 ms windows regardless of latency and phase.
        if (++samples % 240 != 0) continue;
        double amplitude = Math.Sqrt(sine * sine + cosine * cosine) / 120;
        sine = cosine = 0;
        detected = amplitude > 1000 ? detected + 1 : 0;
        if (detected >= 10)
        {
            Console.WriteLine($"System audio loopback passed after {samples} samples.");
            return;
        }
    }
}
throw new InvalidOperationException($"Playback tone missing from the output monitor ({samples} samples read).");
