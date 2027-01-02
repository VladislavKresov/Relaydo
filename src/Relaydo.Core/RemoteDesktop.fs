namespace Relaydo.Core

open System
open System.Threading
open System.Threading.Tasks
open Relaydo.Protocol
open System.Diagnostics
open System.Buffers.Binary

/// Packet kinds are deliberately limited to interactive desktop events.
type InputKind =
    | Reset = 0
    | Move = 1
    | Down = 2
    | Up = 3
    | Wheel = 4
    | KeyDown = 5
    | KeyUp = 6
    | Character = 7

[<Struct>]
type DesktopInput =
    { Kind: InputKind
      X: uint16
      Y: uint16
      Value: int }

type IDesktopInput =
    inherit IDisposable
    abstract Apply: DesktopInput -> unit

type IDesktopDecoder =
    inherit IDisposable
    /// A tightly packed BGRA frame, or empty while buffering.
    abstract Decode: byte[] -> byte[]

type DesktopFrame =
    { Bytes: byte[]
      Width: int
      Height: int
      Reliable: bool }
    member this.Video = this.Width > 0

module private InputWire =
    let methodName = "desktop.v2.input"
    let encode (id: Guid) (items: DesktopInput[]) =
        let data = Array.zeroCreate<byte> (16 + 7 * items.Length)
        id.TryWriteBytes(data.AsSpan()) |> ignore
        for i = 0 to items.Length - 1 do
            let offset = 16 + 7 * i
            let item = items[i]
            data[offset] <- byte item.Kind
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 1), item.X)
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 3), item.Y)
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 5), uint16 item.Value)
        data

    let decode (data: byte[]) =
        if data.Length < 23 || data.Length > 16 + 7 * 64 || (data.Length - 16) % 7 <> 0 then
            invalidOp "Неверный пакет ввода"
        Array.init ((data.Length - 16) / 7) (fun i ->
            let offset = 16 + i * 7
            let kind = enum<InputKind> (int data[offset])
            let value = int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(data, offset + 5, 2)))
            let valid =
                match kind with
                | InputKind.Reset | InputKind.Move -> value = 0
                | InputKind.Down | InputKind.Up -> value >= 1 && value <= 3
                | InputKind.Wheel -> abs (int (int16 value)) <= 1200
                | InputKind.KeyDown | InputKind.KeyUp -> value > 0 && value <= 254
                | InputKind.Character -> not (Char.IsControl(char value))
                | _ -> false
            if not valid then invalidOp "Недопустимый ввод"
            { Kind = kind; Value = value
              X = BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(data, offset + 1, 2))
              Y = BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(data, offset + 3, 2)) })

/// One outstanding RPC preserves event order, even though RPC handlers run concurrently.
type DesktopController internal (session: Session, id: Guid, lifetime: CancellationTokenSource) =
    let gate = obj()
    let queue = ResizeArray<DesktopInput>()
    let mutable sending = false
    let token = lifetime.Token

    let pump () =
        task {
            try
                let mutable more = true
                while more && not token.IsCancellationRequested do
                    let batch =
                        lock gate (fun () ->
                            let count = min 64 queue.Count
                            let items = queue.GetRange(0, count).ToArray()
                            queue.RemoveRange(0, count)
                            sending <- count > 0
                            items)
                    more <- batch.Length > 0
                    if more then
                        let! _ = session.CallAsync(InputWire.methodName, InputWire.encode id batch, TimeSpan.FromSeconds 3., token)
                        ()
            with _ ->
                if not token.IsCancellationRequested then lifetime.Cancel()
        }

    member _.Send(item: DesktopInput) =
        if not token.IsCancellationRequested then
            lock gate (fun () ->
                if item.Kind = InputKind.Reset then queue.Clear()
                if item.Kind = InputKind.Move && queue.Count > 0 && queue[queue.Count-1].Kind = InputKind.Move then
                    queue[queue.Count-1] <- item
                elif queue.Count >= 512 then lifetime.Cancel()
                else queue.Add item
                if not sending then
                    sending <- true
                    Task.Run(Func<Task>(fun () -> pump())) |> ignore)

/// A bounded window of requests may be in flight. Process them in sequence so that
/// dependent H.264 frames reach the decoder in the same order as they were captured.
type internal FrameWindow() =
    let mutable sequence = 0
    let mutable turn = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable busy = false
    let waiting = Collections.Generic.HashSet<int>()
    member val Cursor = FrameCursor()

    member this.Enter(index, ended: Task, limit: int) =
        task {
            lock this (fun () ->
                if ended.IsCompleted || index < sequence || index >= sequence + limit || not (waiting.Add index) then
                    invalidOp "Неверный номер кадра")
            let mutable acquired = false
            while not acquired do
                let ready =
                    lock this (fun () ->
                        if ended.IsCompleted || index < sequence || index >= sequence + limit || (index = sequence && busy) then
                            invalidOp "Неверный номер кадра"
                        if index = sequence then
                            acquired <- true
                            busy <- true
                        turn.Task)
                if not acquired then
                    let! _ = Task.WhenAny(ready, ended)
                    ()
        }

    member this.Advance() =
        lock this (fun () ->
            busy <- false
            waiting.Remove sequence |> ignore
            sequence <- sequence + 1
            turn.TrySetResult() |> ignore
            turn <- TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))


/// A portal grants a specific display to one viewer. Neither the JPEG producer nor
/// its most recent frame may be reused across two independently approved sessions.
type internal PrivateCapture =
    { Frames: DesktopStreams
      Capture: Func<byte,byte[]>
      Encoder: (byte -> IDesktopEncoder) option
      Check: Action }

/// A one-time invitation on the host. The UI keeps its indicator open until Ended.
[<Sealed>]
type ScreenShare internal (context: RpcContext, id: Guid, control: bool, fullHD: bool, audio: bool, autoApproved: bool, required: Permission, authorize: bool -> bool) =
    let decision = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
    let ended = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable lastRequest = Environment.TickCount64
    let inputLock = obj()
    let mutable input: IDesktopInput option = None
    let mutable sound: DesktopAudio option = None
    let mutable reading = 0
    let mutable remember = false
    let mutable source: PrivateCapture option = None
    member internal _.Source = source
    member _.SetPrivateCapture(capture: Func<byte,byte[]>, guard: Action, ?encoder: Func<byte,IDesktopEncoder>) =
        lock inputLock (fun () ->
            if decision.Task.IsCompleted || ended.Task.IsCompleted || source.IsSome then
                invalidOp "Сеанс уже завершён или подтверждён"
            source <- Some { Frames = DesktopStreams(); Capture = capture; Encoder = encoder |> Option.map (fun create -> create.Invoke); Check = guard })
    member _.Audio = audio
    member _.AutoApproved = autoApproved
    member _.NeedsPermission = not (Permission.has required context.Peer.Permissions)
    member internal _.Required = required
    member internal _.Initial = required &&& context.Peer.Permissions
    member _.Remember() =
        remember <- true
        not ended.Task.IsCompleted
    member internal _.ReadAudio(factory, token) =
        task {
            if Interlocked.CompareExchange(&reading,1,0) <> 0 then invalidOp "Запрос звука уже выполняется"
            try
                let source =
                    lock inputLock (fun () ->
                        if ended.Task.IsCompleted || not audio then invalidOp "Звук не разрешён"
                        if sound.IsNone then sound <- Some(new DesktopAudio(factory, true))
                        sound.Value)
                return! source.Next(token)
            finally Volatile.Write(&reading,0)
        }
    member val internal Window = FrameWindow()
    member _.Control = control
    member _.FullHD = fullHD
    member _.DeviceId = context.Peer.DeviceId
    member _.Name = context.Peer.Name
    member _.Relayed = context.Session.IsRelayed
    member _.Ended = ended.Task
    member _.Approve() =
        lock inputLock (fun () ->
            if control || ended.Task.IsCompleted || decision.Task.IsCompleted || not (authorize remember) then false
            else
                Volatile.Write(&lastRequest, Environment.TickCount64)
                decision.TrySetResult true)
    member _.ApproveControl(adapter: IDesktopInput) =
        lock inputLock (fun () ->
            if not control || ended.Task.IsCompleted || decision.Task.IsCompleted || not (authorize remember) then
                adapter.Dispose()
                false
            else
                input <- Some adapter
                Volatile.Write(&lastRequest, Environment.TickCount64)
                decision.TrySetResult true)
    member internal _.Apply(items, canApply: unit -> bool) =
        lock inputLock (fun () ->
            if canApply () then
                match input with
                | Some adapter when not ended.Task.IsCompleted ->
                    for item in items do adapter.Apply item
                | _ -> invalidOp "Управление не подтверждено")
    member internal this.ResetInput() =
        lock inputLock (fun () ->
            match input with
            | Some adapter ->
                try adapter.Apply { Kind = InputKind.Reset; X = 0us; Y = 0us; Value = 0 }
                with _ -> this.Stop()
            | None -> ())
    member _.Stop() =
        ended.TrySetResult() |> ignore
        decision.TrySetResult false |> ignore
        lock inputLock (fun () ->
            sound |> Option.iter (fun device -> (device :> IDisposable).Dispose())
            sound <- None
            input |> Option.iter _.Dispose()
            input <- None)
    member internal _.Session = context.Session
    member internal _.Pairing = context.Peer.PairedAt
    member internal _.Id = id
    member _.Decided = decision.Task :> Task
    member internal _.Decision = decision.Task
    member internal _.Touch() = Volatile.Write(&lastRequest, Environment.TickCount64)
    member internal _.IdleMs = Environment.TickCount64 - Volatile.Read(&lastRequest)

/// One controller and independent viewers. Each frame and input batch belongs
/// to an exact live session, invitation and random request, including after reconnects.
[<Sealed>]
type RemoteDesktopService(node: Node) =
    let startMethod = "desktop.v1.start"
    let nextMethod = "desktop.v1.next"
    let stopMethod = "desktop.v1.stop"
    let capability = "desktop-view/1"
    let streamMethod = "desktop.v2.frame"
    let controlMethod = "desktop.v2.control"
    let mutable controls = false
    let mutable encoder: Func<IDesktopEncoder> option = None
    let mutable high: (Func<IDesktopEncoder> option * Func<byte[]>) option = None
    let mutable decoder: Func<int,int,IDesktopDecoder> option = None
    let maxFrame = 512 * 1024
    let gate = obj()
    let shares = ResizeArray<ScreenShare>()
    let audioMethod = "desktop.v3.audio"
    let mutable record: Func<IDesktopAudio> option = None
    let mutable play: Func<IDesktopAudio> option = None
    let mutable economy: (Func<IDesktopEncoder> option * Func<byte[]>) option = None
    let pauseGate = obj()
    let mutable paused = 0
    let subscribers () = lock gate (fun () -> shares.ToArray())
    let mutable stopped = false
    let mutable hosting = false
    let mutable viewer: CancellationTokenSource option = None
    let mutable pending: (Session * Guid * TaskCompletionSource<byte[]>) option = None
    let streams = DesktopStreams()
    let requested = Event<ScreenShare>()
    let mutable portal = false
    let mutable systemPicker = false
    let sourceFor (share: ScreenShare) =
        match share.Source with
        | None when portal -> invalidOp "Экран не выбран"
        | capture -> capture
    let mutable validateCapture = Action(ignore)
    let captureSlot = new SemaphoreSlim(1, 1)
    let viewerSlot = new SemaphoreSlim(1, 1)
    let shutdown = new CancellationTokenSource()

    let allowed (share: ScreenShare) =
        match node.TryGetSession share.DeviceId, node.Peers.TryFind share.DeviceId with
        | Some session, Some peer ->
            obj.ReferenceEquals(session, share.Session) && not session.IsClosed &&
            not peer.RevokedByPeer && peer.PairedAt = share.Pairing &&
            Permission.has (if share.Decision.IsCompleted then share.Required else share.Initial) peer.Permissions &&
            (not share.AutoApproved || Permission.has (Permission.remember share.Required) peer.Permissions)
        | _ -> false

    let check (share: ScreenShare) =
        if share.Ended.IsCompleted || not (allowed share) then
            share.Stop()
            invalidOp "Демонстрация завершена на устройстве"

    let monitor (share: ScreenShare) =
        task {
            try
                while not share.Ended.IsCompleted do
                    let timeout = if share.Decision.IsCompleted then 8000L elif systemPicker then 90000L else 30000L
                    if share.IdleMs >= timeout || not (allowed share) then share.Stop()
                    else
                        let! _ = Task.WhenAny(share.Ended, share.Session.Ended, Task.Delay 250)
                        ()
            finally
                share.Stop()
                task {
                    do! captureSlot.WaitAsync()
                    try
                        let frames = share.Source |> Option.map _.Frames |> Option.defaultValue streams
                        frames.Remove share.Window.Cursor
                    finally captureSlot.Release() |> ignore
                } |> ignore
                lock gate (fun () -> shares.Remove share |> ignore)
        }

    let start contextual control (prompt: ScreenShare -> unit) (ctx: RpcContext) (payload: byte[]) =
        task {
            // Legacy viewers always send just a GUID and must never receive larger frames.
            let flags = if payload.Length = 17 then payload[16] else 0uy
            let fullHD = flags &&& 1uy <> 0uy
            let audio = flags &&& 2uy <> 0uy
            if (payload.Length <> 16 && (payload.Length <> 17 || flags < 1uy || flags > 3uy)) ||
               (fullHD && high.IsNone && not portal) || (audio && record.IsNone) then invalidOp "Неверный запрос просмотра"
            let required =
                Permission.RemoteView |||
                (if control then Permission.RemoteControl else Permission.None) |||
                (if audio then Permission.RemoteAudio else Permission.None)
            let trust = Permission.remember required
            let missing = not (Permission.has required ctx.Peer.Permissions)
            if missing && not contextual then invalidOp "Нет разрешения на запрошенные функции"
            let auto = not missing && Permission.has trust ctx.Peer.Permissions
            let authorize always =
                if not missing && not always then true
                else
                    try
                        match node.TryGetSession ctx.Peer.DeviceId with
                        | Some session when obj.ReferenceEquals(session,ctx.Session) && not session.IsClosed ->
                            node.Peers.Update(ctx.Peer.DeviceId, fun peer ->
                                if peer.PairedAt <> ctx.Peer.PairedAt || peer.RevokedByPeer ||
                                   not (Permission.has (required &&& ctx.Peer.Permissions) peer.Permissions) then
                                    invalidOp "Доступ изменился"
                                let additional = if always then required ||| trust else required
                                { peer with Permissions = peer.Permissions ||| additional }) |> Option.isSome
                        | _ -> false
                    with _ -> false
            let share = ScreenShare(ctx, Guid(payload.AsSpan(0,16)), control, fullHD, audio, auto, required, authorize)
            check share
            lock gate (fun () ->
                let live = shares |> Seq.filter (fun s -> not s.Ended.IsCompleted) |> Seq.toArray
                if stopped || live.Length >= 8 || live |> Array.exists (fun s -> s.DeviceId = share.DeviceId) then
                    invalidOp "Достигнут лимит сеансов или устройство уже подключено"
                if control && live |> Array.exists _.Control then invalidOp "Другой пользователь уже управляет устройством"
                shares.Add share)
            try
                monitor share |> ignore
                requested.Trigger share
                prompt share
                let! approved = share.Decision
                if not approved then invalidOp "Просмотр не подтверждён на устройстве"
                share.Touch()
                check share
                return Array.empty<byte>
            with ex ->
                share.Stop()
                return raise ex
        }

    let find (ctx: RpcContext) id =
        lock gate (fun () ->
            shares |> Seq.tryFind (fun share ->
                share.Id = id && obj.ReferenceEquals(share.Session, ctx.Session)))

    let stop (ctx: RpcContext) (payload: byte[]) =
        if payload.Length = 16 then find ctx (Guid payload) |> Option.iter _.Stop()
        Task.FromResult Array.empty<byte>

    let active (ctx: RpcContext) (payload: byte[]) =
        let share =
            find ctx (Guid(payload.AsSpan(0, 16)))
            |> Option.filter (fun s -> s.Decision.IsCompletedSuccessfully && s.Decision.Result)
            |> Option.defaultWith (fun () -> invalidOp "Сеанс не подтверждён")
        check share
        share

    let input ctx payload =
        let events = InputWire.decode payload
        let share = active ctx payload
        if not share.Control then invalidOp "Сеанс только для просмотра"
        try
            share.Apply(events, fun () ->
                check share
                Volatile.Read(&paused) = 0)
            Task.FromResult Array.empty<byte>
        with ex ->
            share.Stop()
            raise ex

    let audioStream factory (ctx: RpcContext) (payload: byte[]) =
        task {
            if payload.Length <> 16 then invalidOp "Неверный запрос звука"
            let share = active ctx payload
            let! bytes = share.ReadAudio(factory,ctx.CancellationToken)
            check share
            return bytes
        }

    let stream capture ctx (payload: byte[]) =
        task {
            let enhanced = payload.Length = 23
            if payload.Length < 21 || payload.Length > 23 || payload[20] > 1uy || (enhanced && payload[22] > 3uy) then
                invalidOp "Неверный запрос кадра"
            let share = active ctx payload
            let profile = if payload.Length >= 22 then payload[21] elif share.FullHD then 1uy else 2uy
            if profile < 1uy || profile > 3uy || (profile = 1uy && not share.FullHD) then invalidOp "Недоступное качество"
            let window = share.Window
            let index = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(payload, 16, 4))
            do! window.Enter(index, share.Ended, if enhanced then 8 else 3)
            try
                try
                    let frames, factory, jpeg, guard =
                        match sourceFor share with
                        | Some source ->
                            let factory = source.Encoder |> Option.map (fun create -> Func<IDesktopEncoder>(fun () -> create profile))
                            source.Frames, factory, (fun () -> source.Capture.Invoke profile), source.Check
                        | None ->
                            match (if profile = 1uy then high elif profile = 3uy then economy else None) with
                            | Some (f, snapshot) -> streams, f, snapshot.Invoke, validateCapture
                            | _ -> streams, encoder, capture, validateCapture
                    let mutable packet = None
                    while packet.IsNone do
                        do! captureSlot.WaitAsync(ctx.CancellationToken)
                        let started = Stopwatch.GetTimestamp()
                        let result =
                            try
                                check share
                                window.Cursor.Feedback <- if enhanced then ValueSome payload[22] else ValueNone
                                let frame = frames.Read(window.Cursor,profile,payload[20] = 1uy,factory,jpeg,started)
                                match frame with
                                | FrameRead.Ready _ ->
                                    guard.Invoke()
                                    check share
                                    share.Touch()
                                | _ -> ()
                                frame
                            finally captureSlot.Release() |> ignore
                        match result with
                        | FrameRead.Ready data -> packet <- Some data
                        | FrameRead.Pending delay ->
                            let remaining = delay - Stopwatch.GetElapsedTime(started)
                            let! _ = Task.WhenAny(share.Ended,Task.Delay(max (TimeSpan.FromMilliseconds 1.) remaining,ctx.CancellationToken))
                            ()
                        | FrameRead.UseJpeg -> invalidOp "Нет источника изображения"
                    return packet.Value
                with ex ->
                    share.Stop()
                    return raise ex
            finally
                window.Advance()
        }

    let next (capture: unit -> byte[]) (ctx: RpcContext) (payload: byte[]) =
        task {
            if payload.Length <> 33 || payload[32] > 1uy then invalidOp "Неверный запрос кадра"
            let share =
                find ctx (Guid(payload.AsSpan(0, 16)))
                |> Option.filter (fun s -> s.Decision.IsCompletedSuccessfully && s.Decision.Result)
                |> Option.defaultWith (fun () -> invalidOp "Демонстрация завершена на устройстве")
            check share
            let wait = 125L - share.IdleMs
            if wait > 0L then do! Task.Delay(int wait, ctx.CancellationToken)
            try
                do! captureSlot.WaitAsync(ctx.CancellationToken)
                let bytes =
                    try
                        check share
                        share.Touch()
                        let frame =
                            match sourceFor share with
                            | Some source ->
                                source.Check.Invoke()
                                source.Capture.Invoke 2uy
                            | None ->
                                validateCapture.Invoke()
                                capture ()
                        if frame.Length < 1 || frame.Length > maxFrame then invalidOp "Недопустимый размер кадра"
                        check share
                        frame
                    finally captureSlot.Release() |> ignore
                if payload[32] = 1uy then return bytes
                else
                    let packet = Array.zeroCreate<byte> (16 + bytes.Length)
                    Array.Copy(payload, 16, packet, 0, 16)
                    Array.Copy(bytes, 0, packet, 16, bytes.Length)
                    do! share.Session.SendOn(Channels.Frames, packet)
                    return Array.empty<byte>
            with ex ->
                share.Stop()
                return raise ex
        }

    let onFrame (session: Session) (packet: byte[]) =
        if packet.Length > 16 && packet.Length <= maxFrame + 16 then
            match lock gate (fun () -> pending) with
            | Some(expected, id, result) when obj.ReferenceEquals(session, expected) &&
                                               Guid(packet.AsSpan(0, 16)) = id && not result.Task.IsCompleted ->
                result.TrySetResult(packet[16..]) |> ignore
            | _ -> ()

    let readFrame (session: Session) (id: Guid) reliable (ct: CancellationToken) =
        task {
            let frame = Guid.NewGuid()
            let request = Array.zeroCreate<byte> 33
            id.TryWriteBytes(request.AsSpan(0, 16)) |> ignore
            frame.TryWriteBytes(request.AsSpan(16, 16)) |> ignore
            let result = TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously)
            if reliable then request[32] <- 1uy
            else lock gate (fun () -> pending <- Some(session, frame, result))
            try
                let! reply = session.CallAsync(nextMethod, request, TimeSpan.FromSeconds 6., ct)
                if reliable then
                    if reply.Length = 0 || reply.Length > maxFrame then invalidOp "Повреждённый кадр"
                    return Some reply
                else
                    try
                        let! bytes = result.Task.WaitAsync(TimeSpan.FromMilliseconds 400., ct)
                        return Some bytes
                    with :? TimeoutException -> return None
            finally
                lock gate (fun () -> pending <- None)
        }

    let revocations =
        node.Peers.Changed.Subscribe(fun () ->
            for share in subscribers() do
                if not (allowed share) then share.Stop())

    let listen (session: Session) (id: Guid) (options: DesktopOptions) (ct: CancellationToken) =
        task {
            try
                use speaker = new DesktopAudio(play.Value, false)
                while not ct.IsCancellationRequested do
                    let! bytes = session.CallAsync(audioMethod, id.ToByteArray(), TimeSpan.FromSeconds 5., ct)
                    if not options.Muted && not ct.IsCancellationRequested then speaker.Play bytes
            with _ -> if not ct.IsCancellationRequested then options.FailAudio()
        }

    do node.RegisterChannel(Channels.Frames, onFrame)

    member internal _.Requested = requested.Publish
    member _.UnderControl =
        subscribers() |> Array.exists (fun s -> s.Control && not s.Ended.IsCompleted && s.Decision.IsCompletedSuccessfully && s.Decision.Result)
    member _.PauseInput() =
        // No prompt may open until the previous batch has finished and all held
        // inputs are released. Concurrent prompts must wait for the same reset.
        lock pauseGate (fun () ->
            if Interlocked.Increment(&paused) = 1 then
                try
                    for share in subscribers() do
                        if share.Control then share.ResetInput()
                with _ ->
                    Interlocked.Decrement(&paused) |> ignore
                    reraise())
        let mutable disposed = 0
        { new IDisposable with
            member _.Dispose() =
                if Interlocked.Exchange(&disposed, 1) = 0 then Interlocked.Decrement(&paused) |> ignore }

    member _.SetAudioPlayer(factory) = play <- Some factory
    member _.SetAudioCapture(factory) =
        record <- Some factory
        node.RegisterRpc(audioMethod, Permission.RemoteView ||| Permission.RemoteAudio, audioStream factory)
        node.AddCapability "desktop-audio/1"
    member _.CanHostAudio = record.IsSome
    member _.CanListen(deviceId) =
        play.IsSome && (node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains "desktop-audio/1" info.Capabilities))
    member _.SetEconomy(factory, jpeg) =
        economy <- Some(Some factory, jpeg)
        node.AddCapability "desktop-adaptive/1"
    member _.Adaptive(deviceId) =
        node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains "desktop-adaptive/1" info.Capabilities)

    member _.CanShare = hosting
    member _.CanHostControl = controls
    member _.CanControl(deviceId) =
        node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains "desktop-control/2" info.Capabilities)
    member _.SetDecoder(factory: Func<int,int,IDesktopDecoder>) = decoder <- Some factory
    member _.SetCaptureGuard(guard: Action) = validateCapture <- guard
    member _.SetEncoder(factory: Func<IDesktopEncoder>) = encoder <- Some factory
    member _.SetFullHD(factory: Func<IDesktopEncoder>, jpeg: Func<byte[]>) =
        high <- Some(Some factory, jpeg)
        node.AddCapability "desktop-fhd/1"
    /// JPEG-only Linux hosts advertise resolution choices without claiming an AVC encoder.
    member _.SetJpegProfiles(full: Func<byte[]>, small: Func<byte[]>) =
        high <- Some(None, full)
        economy <- Some(None, small)
        node.AddCapability "desktop-fhd/1"
        node.AddCapability "desktop-adaptive/1"

    /// System consent and screen selection can take longer than the in-app prompt.
    member _.UseSystemPicker() =
        systemPicker <- true
        node.AddCapability "desktop-portal/1"

    member this.RequirePrivateCapture() =
        portal <- true
        this.UseSystemPicker()
        node.AddCapability "desktop-fhd/1"
        node.AddCapability "desktop-adaptive/1"

    member _.CanFullHD(deviceId) =
        node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains "desktop-fhd/1" info.Capabilities)

    // Platform hooks are present only when the corresponding UI is available.
    member val OpenControlSettings: Action | null = null with get,set
    member val CaptureShortcuts: Func<nativeint, Action<int,bool>, IDisposable> | null = null with get,set
    member _.CanView(deviceId) =
        node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains capability info.Capabilities)

    /// Installed only by a platform head with a capture adapter and a visible consent UI.
    member _.EnableSharing(prompt, capture) =
        if hosting then invalidOp "Обработчик просмотра уже установлен"
        node.RegisterRpc(startMethod, Permission.RemoteView, start false false prompt)
        node.RegisterRpc(streamMethod, Permission.RemoteView, stream capture)
        node.AddCapability "desktop-stream/2"
        node.AddCapability "desktop-flow/1"
        node.RegisterRpc(nextMethod, Permission.RemoteView, next capture)
        // A requester may cancel its own pending invitation before the first grant.
        node.RegisterRpc(stopMethod, Permission.None, stop)
        node.AddCapability capability
        hosting <- true

    member this.EnableControl(prompt, capture) =
        this.EnableSharing(prompt, capture)
        let required = Permission.RemoteControl ||| Permission.RemoteView
        node.RegisterRpc(controlMethod, required, start false true prompt)
        node.RegisterRpc(InputWire.methodName, required, input)
        node.AddCapability "desktop-control/2"
        controls <- true

    /// Only interactive platform heads may accept requests for missing permissions.
    /// No stream or input is authorized until the local owner approves this exact scope.
    member _.EnableInvitations(prompt) =
        if not hosting then invalidOp "Сначала настройте показ экрана"
        node.RegisterRpc("desktop.v3.view", Permission.None, start true false prompt)
        if controls then node.RegisterRpc("desktop.v3.control", Permission.None, start true true prompt)
        node.AddCapability "desktop-request/1"

    member _.EndSharing() = for share in subscribers() do share.Stop()

    member _.EndViewing() =
        lock gate (fun () -> viewer |> Option.iter (fun c -> c.Cancel()))

    member private this.Watch(deviceId, modern, options: DesktopOptions, control, ready: DesktopController -> unit, display: DesktopFrame -> Task, cancellation: CancellationToken) =
        task {
            use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)
            let ct = linked.Token
            ct.ThrowIfCancellationRequested()
            let session =
                node.TryGetSession deviceId
                |> Option.defaultWith (fun () -> invalidOp "Устройство не в сети")
            if not (this.CanView deviceId) then invalidOp "На ПК недоступен Remote Desktop"
            if control && not (this.CanControl deviceId) then invalidOp "Доступен только просмотр"
            if not (viewerSlot.Wait 0) then invalidOp "Просмотр уже открыт"
            lock gate (fun () -> viewer <- Some linked)
            let id = Guid.NewGuid()
            let close () =
                task {
                    try
                        let! _ = session.CallAsync(stopMethod, id.ToByteArray(), TimeSpan.FromSeconds 2., CancellationToken.None)
                        ()
                    with _ -> ()
                }
            try
                try
                    let contextual = modern && session.PeerInfo |> Option.exists (fun info -> List.contains "desktop-request/1" info.Capabilities)
                    let methodName =
                        if contextual then (if control then "desktop.v3.control" else "desktop.v3.view")
                        elif control then controlMethod else startMethod
                    let adaptive = modern && this.Adaptive deviceId
                    let large = modern && (adaptive || options.Quality = DesktopQuality.FullHD || options.Quality = DesktopQuality.Auto) && this.CanFullHD deviceId
                    if options.Audio && not (this.CanListen deviceId) then invalidOp "Звук недоступен"
                    let flags = (if large then 1uy else 0uy) ||| (if options.Audio then 2uy else 0uy)
                    let invitation = if flags > 0uy then Array.append (id.ToByteArray()) [|flags|] else id.ToByteArray()
                    let systemPrompt = session.PeerInfo |> Option.exists (fun info -> List.contains "desktop-portal/1" info.Capabilities)
                    let! _ = session.CallAsync(methodName, invitation, TimeSpan.FromSeconds(if systemPrompt then 95. else 35.), ct)
                    if options.Audio then listen session id options ct |> ignore
                    if control then ready (DesktopController(session, id, linked))
                    let streaming =
                        modern && (session.PeerInfo |> Option.exists (fun info -> List.contains "desktop-stream/2" info.Capabilities))
                    if streaming then
                        let policy = QualityPolicy()
                        let flow = session.PeerInfo |> Option.exists (fun info -> List.contains "desktop-flow/1" info.Capabilities)
                        let delivery = DeliveryPolicy()
                        let elapsed = Stopwatch.StartNew()
                        let mutable codec: IDesktopDecoder option = None
                        let mutable video = decoder.IsSome
                        let mutable dims = 0,0
                        let mutable index = 0
                        let mutable empty = 0
                        let requests = Collections.Generic.Queue<Task<byte[]>>()
                        let request () =
                            let data = Array.zeroCreate<byte> (if flow then 23 elif adaptive then 22 else 21)
                            if adaptive then data[21] <- max (if large then 1uy else 2uy) (policy.Select options.Quality)
                            elif flow then data[21] <- if large then 1uy else 2uy
                            if flow then data[22] <- delivery.Reduction
                            id.TryWriteBytes(data.AsSpan()) |> ignore
                            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), index)
                            if video then data[20] <- 1uy
                            index <- index + 1
                            requests.Enqueue(session.CallAsync(streamMethod, data, TimeSpan.FromSeconds 6., ct))
                        let refill () =
                            let target =
                                if flow && video then
                                    let ping = session.TcpPingMs
                                    let size = delivery.Window ping
                                    delivery.Observe(elapsed.ElapsedMilliseconds,ping)
                                    size
                                else 3
                            while requests.Count < target do request ()
                        try
                            refill ()
                            while not ct.IsCancellationRequested do
                                let! packet = requests.Dequeue()
                                ct.ThrowIfCancellationRequested()
                                if packet.Length < 2 || packet.Length > maxFrame + 5 then invalidOp "Повреждённый кадр"
                                match packet[0] with
                                | 2uy when flow && packet.Length = 2 && packet[1] = 0uy ->
                                    policy.Idle(elapsed.ElapsedMilliseconds)
                                    refill ()
                                | 0uy ->
                                    video <- false
                                    policy.Sample(elapsed.ElapsedMilliseconds,true)
                                    refill ()
                                    do! display { Bytes = packet[1..]; Width = 0; Height = 0; Reliable = true }
                                | 1uy when packet.Length >= 5 ->
                                    // Keep the link busy during decode and UI presentation.
                                    refill ()
                                    if video then
                                        let width = int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(packet, 1, 2)))
                                        let height = int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(packet, 3, 2)))
                                        let side, area = if large then 1920,1920*1080 else 1280,1280*800
                                        if width < 16 || height < 16 || width > side || height > side ||
                                           width*height > area || width%2 <> 0 || height%2 <> 0 then
                                            invalidOp "Недопустимый размер видео"
                                        let! pixels = Task.Run(fun () ->
                                            try
                                                if adaptive && dims <> (width,height) then
                                                    codec |> Option.iter _.Dispose()
                                                    codec <- None
                                                if codec.IsNone then
                                                    codec <- Some(decoder.Value.Invoke(width,height))
                                                    dims <- width,height
                                                if dims <> (width,height) then invalidOp "Смена размера"
                                                if packet.Length = 5 then [||] else codec.Value.Decode packet[5..]
                                            with _ ->
                                                video <- false
                                                [||])
                                        if pixels.Length = width*height*4 then
                                            policy.Sample(elapsed.ElapsedMilliseconds,false)
                                            empty <- 0
                                            do! display { Bytes = pixels; Width = width; Height = height; Reliable = true }
                                        else
                                            empty <- empty + 1
                                            if empty > 15 then video <- false
                                | _ -> invalidOp "Неизвестный видеокодек"
                        finally
                            codec |> Option.iter _.Dispose()
                            for call in requests do
                                call.ContinueWith((fun (t: Task<byte[]>) -> t.Exception |> ignore), TaskContinuationOptions.OnlyOnFaulted) |> ignore
                    let mutable reliable = false
                    while not streaming && not ct.IsCancellationRequested do
                        let! frame = readFrame session id reliable ct
                        match frame with
                        | None -> reliable <- true
                        | Some bytes ->
                            ct.ThrowIfCancellationRequested()
                            do! display { Bytes = bytes; Width = 0; Height = 0; Reliable = reliable }
                with :? RpcException as ex when ex.Status = RpcStatus.Forbidden ->
                    let rights = (if control then "просмотр и управление" else "просмотр") + (if options.Audio then " и системный звук" else "")
                    invalidOp $"Нужно разрешение на {rights}. Выдайте право в карточке устройства на хосте."
            finally
                linked.Cancel()
                lock gate (fun () -> viewer <- None)
                if not session.IsClosed then close () |> ignore
                viewerSlot.Release() |> ignore
        }

    member this.WatchAsync(deviceId, display: byte[] -> bool -> Task, cancellation) =
        this.Watch(deviceId, false, DesktopOptions(DesktopQuality.HD,false), false, ignore, (fun f -> display f.Bytes f.Reliable), cancellation)

    member this.ConnectAsync(deviceId, control, ready, display, cancellation) =
        this.Watch(deviceId, true, DesktopOptions(DesktopQuality.Auto,false), control, ready, display, cancellation)

    member this.ConnectAsync(deviceId, control, fullHD: bool, ready, display, cancellation) =
        this.Watch(deviceId, true, DesktopOptions((if fullHD then DesktopQuality.FullHD else DesktopQuality.HD),false), control, ready, display, cancellation)

    member this.ConnectAsync(deviceId, control, options: DesktopOptions, ready, display, cancellation) =
        this.Watch(deviceId, true, options, control, ready, display, cancellation)

    member this.StopAsync() =
        lock gate (fun () -> stopped <- true)
        this.EndSharing()
        shutdown.Cancel()
        revocations.Dispose()
        Task.CompletedTask
