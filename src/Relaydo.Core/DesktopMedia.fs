namespace Relaydo.Core

open System
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels

/// Mono signed PCM, little-endian, 24 kHz. Only the system playback mix is captured.
type IDesktopAudio =
    inherit IDisposable
    abstract Read: unit -> byte[]
    abstract Write: byte[] -> unit

/// Keep device I/O on one thread. Never queue old sound behind slow video or network traffic.
type internal DesktopAudio(factory: Func<IDesktopAudio>, recording: bool) =
    let queue = Channel.CreateBounded<byte[]>(BoundedChannelOptions(4, FullMode = BoundedChannelFullMode.DropOldest))
    let mutable stopped = 0
    let run () =
        try
            use device = factory.Invoke()
            while Volatile.Read(&stopped) = 0 do
                if recording then
                    Thread.Sleep 30
                    if Volatile.Read(&stopped) = 0 then queue.Writer.TryWrite(device.Read()) |> ignore
                elif queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult() then
                    match queue.Reader.TryRead() with
                    | true, data -> device.Write data
                    | _ -> ()
        with ex -> queue.Writer.TryComplete(ex) |> ignore

    let worker = Task.Factory.StartNew(Action run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
    let validate (packet: byte[]) =
        if packet.Length > 5760 || packet.Length % 2 <> 0 then invalidOp "Неверный аудиопакет"

    member _.Next(token: CancellationToken) =
        task {
            let! first = queue.Reader.ReadAsync token
            validate first
            let packets = ResizeArray<byte[]>()
            packets.Add first
            let mutable total = first.Length
            let mutable more = true
            while more && total < 4320 do
                match queue.Reader.TryRead() with
                | true, data ->
                    validate data
                    packets.Add data
                    total <- total + data.Length
                | _ -> more <- false
            return Array.concat packets
        }

    member _.Play(data: byte[]) =
        if data.Length > 10080 || data.Length % 2 <> 0 then invalidOp "Неверный аудиопакет"
        if worker.IsCompleted || (data.Length > 0 && not (queue.Writer.TryWrite data)) then
            invalidOp "Воспроизведение недоступно"

    interface IDisposable with
        member _.Dispose() =
            Interlocked.Exchange(&stopped, 1) |> ignore
            queue.Writer.TryComplete() |> ignore

type DesktopQuality =
    | Auto = 0
    | FullHD = 1
    | HD = 2
    | Economy = 3

/// Each viewer measures its own delivery rate, including decode and display time.
/// Require two poor or four healthy intervals to avoid switching on a single stall.
type internal QualityPolicy() =
    let mutable level = 1
    let mutable streak = 0
    let mutable since = 0L
    let mutable frames = 0
    member _.Sample(now: int64, jpeg: bool) =
        frames <- frames + 1
        let elapsed = now - since
        if elapsed >= 1500L then
            let fps = 1000. * float frames / float elapsed
            let low, high = if jpeg then 9., 16. else 19., 27.
            streak <-
                if fps < low then min 0 streak - 1
                elif fps >= high then max 0 streak + 1
                else 0
            if streak <= -2 || streak >= 4 then
                level <- Math.Clamp(level - sign streak, 1, 3)
                streak <- 0
            frames <- 0
            since <- now
    member _.Select(mode: DesktopQuality) =
        if mode = DesktopQuality.Auto then byte level else byte mode

/// Client-side settings can be changed without closing an active stream.
type DesktopOptions(quality: DesktopQuality, audio: bool) =
    let mutable selected = int quality
    let mutable muted = 0
    let mutable failed = 0
    member _.Audio = audio
    member _.AudioFailed = Volatile.Read(&failed) <> 0
    member internal _.FailAudio() = Volatile.Write(&failed, 1)
    member _.Muted
        with get() = Volatile.Read(&muted) <> 0
        and set value = Volatile.Write(&muted, if value then 1 else 0)
    member _.Quality
        with get() = enum<DesktopQuality>(Volatile.Read(&selected))
        and set (value: DesktopQuality) = Volatile.Write(&selected, int value)
