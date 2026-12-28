namespace Relaydo.Core

open System
open System.Threading
open System.Threading.Tasks
open Relaydo.Protocol

/// A one-time invitation on the host. The UI keeps its indicator open until Ended.
[<Sealed>]
type ScreenShare internal (context: RpcContext, id: Guid) =
    let decision = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
    let ended = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable lastRequest = Environment.TickCount64
    member _.DeviceId = context.Peer.DeviceId
    member _.Name = context.Peer.Name
    member _.Relayed = context.Session.IsRelayed
    member _.Ended = ended.Task
    member _.Approve() =
        Volatile.Write(&lastRequest, Environment.TickCount64)
        decision.TrySetResult true
    member _.Stop() =
        ended.TrySetResult() |> ignore
        decision.TrySetResult false |> ignore
    member internal _.Session = context.Session
    member internal _.Pairing = context.Peer.PairedAt
    member internal _.Id = id
    member internal _.Decision = decision.Task
    member internal _.Touch() = Volatile.Write(&lastRequest, Environment.TickCount64)
    member internal _.IdleMs = Environment.TickCount64 - Volatile.Read(&lastRequest)

/// View only. One host invitation and one outstanding frame per viewer. A frame belongs
/// to an exact live session, invitation and random request, including after reconnects.
[<Sealed>]
type RemoteDesktopService(node: Node) =
    let startMethod = "desktop.v1.start"
    let nextMethod = "desktop.v1.next"
    let stopMethod = "desktop.v1.stop"
    let capability = "desktop-view/1"
    let maxFrame = 512 * 1024
    let gate = obj()
    let mutable current: ScreenShare option = None
    let mutable stopped = false
    let mutable hosting = false
    let mutable viewer: CancellationTokenSource option = None
    let mutable pending: (Session * Guid * TaskCompletionSource<byte[]>) option = None
    let captureSlot = new SemaphoreSlim(1, 1)
    let viewerSlot = new SemaphoreSlim(1, 1)
    let shutdown = new CancellationTokenSource()

    let allowed (share: ScreenShare) =
        match node.TryGetSession share.DeviceId, node.Peers.TryFind share.DeviceId with
        | Some session, Some peer ->
            obj.ReferenceEquals(session, share.Session) && not session.IsClosed &&
            not peer.RevokedByPeer && peer.PairedAt = share.Pairing &&
            Permission.has Permission.RemoteView peer.Permissions
        | _ -> false

    let check (share: ScreenShare) =
        if share.Ended.IsCompleted || not (allowed share) then
            share.Stop()
            invalidOp "Демонстрация завершена на ПК"

    let monitor (share: ScreenShare) =
        task {
            try
                while not share.Ended.IsCompleted do
                    let timeout = if share.Decision.IsCompleted then 8000L else 30000L
                    if share.IdleMs >= timeout || not (allowed share) then share.Stop()
                    else
                        let! _ = Task.WhenAny(share.Ended, share.Session.Ended, Task.Delay 250)
                        ()
            finally
                share.Stop()
                lock gate (fun () ->
                    if current |> Option.exists (fun s -> obj.ReferenceEquals(s, share)) then current <- None)
        }

    let start (prompt: ScreenShare -> unit) (ctx: RpcContext) (payload: byte[]) =
        task {
            if payload.Length <> 16 then invalidOp "Неверный запрос просмотра"
            let share = ScreenShare(ctx, Guid payload)
            check share
            lock gate (fun () ->
                if stopped || current |> Option.exists (fun old -> not old.Ended.IsCompleted) then
                    invalidOp "На ПК уже открыт сеанс просмотра"
                current <- Some share)
            try
                monitor share |> ignore
                prompt share
                let! approved = share.Decision
                if not approved then invalidOp "Просмотр не подтверждён на ПК"
                share.Touch()
                check share
                return Array.empty<byte>
            with ex ->
                share.Stop()
                return raise ex
        }

    let find (ctx: RpcContext) id =
        lock gate (fun () ->
            current |> Option.filter (fun share ->
                share.Id = id && obj.ReferenceEquals(share.Session, ctx.Session)))

    let stop (ctx: RpcContext) (payload: byte[]) =
        if payload.Length = 16 then find ctx (Guid payload) |> Option.iter _.Stop()
        Task.FromResult Array.empty<byte>

    let next (capture: unit -> byte[]) (ctx: RpcContext) (payload: byte[]) =
        task {
            if payload.Length <> 33 || payload[32] > 1uy then invalidOp "Неверный запрос кадра"
            let share =
                find ctx (Guid(payload.AsSpan(0, 16)))
                |> Option.filter (fun s -> s.Decision.IsCompletedSuccessfully && s.Decision.Result)
                |> Option.defaultWith (fun () -> invalidOp "Демонстрация завершена на ПК")
            check share
            if not (captureSlot.Wait 0) then invalidOp "Предыдущий кадр ещё не готов"
            try
                try
                    let wait = 125L - share.IdleMs
                    if wait > 0L then do! Task.Delay(int wait, ctx.CancellationToken)
                    check share
                    share.Touch()
                    let bytes = capture ()
                    if bytes.Length < 1 || bytes.Length > maxFrame then invalidOp "Недопустимый размер кадра"
                    check share
                    if payload[32] = 1uy then return bytes
                    else
                        // The UDP packet may arrive before the control reply or after a timeout.
                        let packet = Array.zeroCreate<byte> (16 + bytes.Length)
                        Array.Copy(payload, 16, packet, 0, 16)
                        Array.Copy(bytes, 0, packet, 16, bytes.Length)
                        do! share.Session.SendOn(Channels.Frames, packet)
                        return Array.empty<byte>
                with ex ->
                    share.Stop()
                    return raise ex
            finally
                captureSlot.Release() |> ignore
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
            match lock gate (fun () -> current) with
            | Some share when not (allowed share) -> share.Stop()
            | _ -> ())

    do node.RegisterChannel(Channels.Frames, onFrame)

    member _.CanShare = hosting
    member _.CanView(deviceId) =
        node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains capability info.Capabilities)

    /// Installed only by a platform head with a capture adapter and a visible consent UI.
    member _.EnableSharing(prompt, capture) =
        if hosting then invalidOp "Обработчик просмотра уже установлен"
        node.RegisterRpc(startMethod, Permission.RemoteView, start prompt)
        node.RegisterRpc(nextMethod, Permission.RemoteView, next capture)
        node.RegisterRpc(stopMethod, Permission.RemoteView, stop)
        node.AddCapability capability
        hosting <- true

    member _.EndSharing() = lock gate (fun () -> current |> Option.iter _.Stop())

    member _.EndViewing() =
        lock gate (fun () -> viewer |> Option.iter (fun c -> c.Cancel()))

    member this.WatchAsync(deviceId, display: byte[] -> bool -> Task, cancellation: CancellationToken) =
        task {
            use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token)
            let ct = linked.Token
            ct.ThrowIfCancellationRequested()
            let session =
                node.TryGetSession deviceId
                |> Option.defaultWith (fun () -> invalidOp "Устройство не в сети")
            if not (this.CanView deviceId) then invalidOp "На ПК недоступен Remote Desktop"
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
                    let! _ = session.CallAsync(startMethod, id.ToByteArray(), TimeSpan.FromSeconds 35., ct)
                    let mutable reliable = false
                    while not ct.IsCancellationRequested do
                        let! frame = readFrame session id reliable ct
                        match frame with
                        | None -> reliable <- true
                        | Some bytes ->
                            ct.ThrowIfCancellationRequested()
                            do! display bytes reliable
                with :? RpcException as ex when ex.Status = RpcStatus.Forbidden ->
                    invalidOp "На ПК откройте карточку этого устройства и разрешите запросы просмотра экрана."
            finally
                lock gate (fun () -> viewer <- None)
                if not session.IsClosed then close () |> ignore
                viewerSlot.Release() |> ignore
        }

    member this.StopAsync() =
        lock gate (fun () -> stopped <- true)
        this.EndSharing()
        shutdown.Cancel()
        revocations.Dispose()
        Task.CompletedTask
