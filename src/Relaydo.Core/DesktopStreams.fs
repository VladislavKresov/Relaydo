namespace Relaydo.Core

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Diagnostics

type IDesktopEncoder =
    inherit IDisposable
    abstract Width: int
    abstract Height: int
    /// One Annex B access unit, or empty while the encoder is warming up.
    abstract Capture: unit -> byte[]

/// Optional: an encoder may ignore the request. Always check the actual bitstream.
type IDesktopKeyFrames =
    abstract RequestKeyFrame: unit -> unit

/// Optional live encoder controls. Only negotiated viewers understand idle ticks.
type IDesktopRateControl =
    abstract ConfigureStream: ratePercent:int * allowIdle:bool -> unit

/// SPS/PPS belong to this encoder lifetime. Some drivers emit them only at startup.
type internal AvcHeaders() =
    let mutable sps = [||]
    let mutable pps = [||]

    member _.Prepare(data: byte[]) =
        let mutable idr, hasSps, hasPps = false,false,false
        let mutable pos = 0
        let mutable start = -1
        let mutable kind = 0
        let finish stop =
            if start >= 0 && stop - start <= 65536 then
                if kind = 7 then
                    sps <- data[start..stop-1]
                    hasSps <- true
                elif kind = 8 then
                    pps <- data[start..stop-1]
                    hasPps <- true
        // Search for the Annex B prefix with the SIMD-backed span search, skipping
        // the slice body. The last zero of a four-byte prefix belongs to the prefix.
        while pos + 3 < data.Length do
            let offset = data.AsSpan(pos).IndexOf(1uy)
            if offset < 0 then pos <- data.Length
            else
                let i = pos + offset
                if i >= 2 && i+1 < data.Length && data[i-1] = 0uy && data[i-2] = 0uy then
                    let prefix = if i >= 3 && data[i-3] = 0uy then i-3 else i-2
                    finish prefix
                    start <- prefix
                    kind <- int data[i+1] &&& 31
                    if kind = 5 then idr <- true
                    pos <- i+2
                else pos <- i+1
        finish data.Length
        if idr && sps.Length > 0 && pps.Length > 0 then
            if hasSps && hasPps then true, data
            else true, Array.concat [sps;pps;data]
        else false, data

type internal FrameCursor() =
    member val Group = 0 with get,set
    member val Sequence = 0L with get,set
    member val SyncSince: int64 voption = ValueNone with get,set
    member val FailedProfile = 0uy with get,set
    member val Feedback: byte voption = ValueNone with get,set
    member val LastPacket = 0L with get,set

[<Struct; RequireQualifiedAccess>]
type internal FrameRead =
    | Ready of packet: byte[]
    | Pending of wait: TimeSpan
    | UseJpeg

/// Called only under the host capture semaphore. Each reader advances independently.
/// The ring contains encoded access units, never raw pixels or per-viewer copies.
type private FrameGroup(profile: byte, factory: Func<IDesktopEncoder> option, jpeg: unit -> byte[]) =
    let video = factory.IsSome
    let history = Array.zeroCreate<byte[]> (if video then 6 else 1)
    let headers = AvcHeaders()
    let period = Stopwatch.Frequency / (if not video then 20L elif profile = 3uy then 30L else 60L)
    let mutable encoder: IDesktopEncoder option = None
    let mutable failed = false
    let mutable nextDue = 0L
    let mutable nextSync = 0L
    let mutable count = 0L
    let mutable emptySince = ValueNone
    let mutable key = -1L
    let readers = HashSet<FrameCursor>()
    let mutable settings = ValueNone
    let mutable nextRate = 0L
    let idle = [|2uy;0uy|]
    let configure now =
        match encoder with
        | Some (:? IDesktopRateControl as control) ->
            let mutable best = 3uy
            let mutable allowIdle = true
            for reader in readers do
                match reader.Feedback with
                | ValueSome step -> best <- min best step
                | ValueNone -> best <- 0uy; allowIdle <- false
            let rate = match best with 0uy -> 100 | 1uy -> 75 | 2uy -> 55 | _ -> 35
            let proposed = ValueSome(struct(rate,allowIdle))
            let idleChanged =
                match settings with
                | ValueSome(struct(_,previous)) -> previous <> allowIdle
                | _ -> true
            if settings <> proposed && (idleChanged || now >= nextRate) then
                try control.ConfigureStream(rate,allowIdle) with _ -> ()
                settings <- proposed
                nextRate <- now + Stopwatch.Frequency
        | _ -> ()
    let slot sequence = int (sequence % int64 history.Length)
    let close () =
        let old = encoder
        encoder <- None
        try old |> Option.iter _.Dispose() with _ -> ()

    let capture now =
        if not video then
            let bytes = jpeg ()
            if bytes.Length < 1 || bytes.Length > 524288 then invalidOp "Неверный размер JPEG"
            history[0] <- Array.append [|0uy|] bytes
            count <- count + 1L
        else
            try
                if encoder.IsNone then encoder <- Some(factory.Value.Invoke())
                configure now
                let codec = encoder.Value
                let bytes = codec.Capture()
                if bytes.Length > 0 then
                    let sync, unitBytes = headers.Prepare bytes
                    if unitBytes.Length > 524288 then invalidOp "Слишком большой кадр H.264"
                    let packet = Array.zeroCreate<byte> (5 + unitBytes.Length)
                    packet[0] <- 1uy
                    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1), uint16 codec.Width)
                    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(3), uint16 codec.Height)
                    unitBytes.CopyTo(packet,5)
                    if sync then key <- count
                    history[slot count] <- packet
                    count <- count + 1L
            with _ ->
                failed <- true
                close ()

    member _.Join(cursor: FrameCursor, now) =
        readers.Add(cursor) |> ignore
        cursor.LastPacket <- now
        // Never replay cached images from before this viewer joined.
        cursor.Sequence <- count
        cursor.SyncSince <- if video then ValueSome now else ValueNone

    member _.Leave(cursor) =
        readers.Remove(cursor) |> ignore
        if readers.Count = 0 then close ()
        readers.Count = 0

    member _.Read(cursor: FrameCursor, now: int64) =
        if video && count - cursor.Sequence > int64 history.Length && cursor.SyncSince.IsNone then
            cursor.SyncSince <- ValueSome now
        let recover () =
            if cursor.SyncSince.IsSome && key >= cursor.Sequence && count - key <= int64 history.Length then
                cursor.Sequence <- key
                cursor.SyncSince <- ValueNone
        recover ()
        // The fastest viewer may always win the capture slot. A different reader
        // waiting for an IDR must be able to request one between capture ticks.
        if not failed && count > 0L && cursor.SyncSince.IsSome && now >= nextSync then
            match encoder with
            | Some (:? IDesktopKeyFrames as codec) ->
                try codec.RequestKeyFrame() with _ -> ()
                nextSync <- now + Stopwatch.Frequency / 2L
            | _ -> ()
        if not failed && (cursor.SyncSince.IsSome || cursor.Sequence >= count) && now >= nextDue then
            nextDue <- if nextDue = 0L || now - nextDue > period then now + period else nextDue + period
            let previous = count
            capture now
            if count > previous then emptySince <- ValueNone
            elif emptySince.IsNone then emptySince <- ValueSome now
            elif now - emptySince.Value > Stopwatch.Frequency * 2L then failed <- true
            recover ()
        if failed then FrameRead.UseJpeg
        elif cursor.SyncSince |> ValueOption.exists (fun since -> now - since > 2L * Stopwatch.Frequency) then FrameRead.UseJpeg
        elif video && cursor.Feedback.IsSome && cursor.SyncSince.IsNone && cursor.Sequence >= count &&
             now - cursor.LastPacket >= Stopwatch.Frequency / 6L then
            cursor.LastPacket <- now
            FrameRead.Ready idle
        elif cursor.SyncSince.IsSome || cursor.Sequence >= count then
            FrameRead.Pending(TimeSpan.FromSeconds(float (max 1L (nextDue-now)) / float Stopwatch.Frequency))
        else
            if not video then cursor.Sequence <- count - 1L
            let packet = history[slot cursor.Sequence]
            cursor.LastPacket <- now
            cursor.Sequence <- cursor.Sequence + 1L
            FrameRead.Ready packet

/// All devices requesting the same codec and resolution share the same producer.
/// Network I/O and waits never hold the capture semaphore.
type internal DesktopStreams() =
    let groups = Dictionary<int,FrameGroup>()
    member _.Remove(cursor: FrameCursor) =
        if cursor.Group <> 0 then
            if groups[cursor.Group].Leave(cursor) then groups.Remove cursor.Group |> ignore
            cursor.Group <- 0

    member this.Read(cursor: FrameCursor, profile: byte, video, factory: Func<IDesktopEncoder> option, jpeg, now) =
        if cursor.FailedProfile <> profile then cursor.FailedProfile <- 0uy
        let encode = video && factory.IsSome && cursor.FailedProfile <> profile
        let index = if encode then int profile else -(int profile)
        if cursor.Group <> index then
            this.Remove cursor
            if not (groups.ContainsKey index) then
                groups.Add(index, FrameGroup(profile, (if encode then factory else None), jpeg))
            groups[index].Join(cursor, now)
            cursor.Group <- index
        match groups[index].Read(cursor,now) with
        | FrameRead.UseJpeg ->
            cursor.FailedProfile <- profile
            this.Read(cursor,profile,false,None,jpeg,now)
        | result -> result
