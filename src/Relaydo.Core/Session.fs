namespace Relaydo.Core

open System
open System.Collections.Concurrent
open System.Net
open System.Threading
open System.Threading.Tasks
open NetSync
open Relaydo.Protocol

type SessionDirection =
    /// The peer connected to this device's server.
    | Inbound
    /// This device connected to the peer's server.
    | Outbound

/// A remote call returned an error status.
type RpcException(status: RpcStatus, message: string) =
    inherit Exception(message)
    member _.Status = status

/// The session closed while a call was waiting, or there is no session with the device.
type PeerUnavailableException(message: string) =
    inherit Exception(message)

/// One NetSync connection, seen the same way from the server side (NetConnection) and the client side (NetClient).
type internal ILink =
    abstract Send: channel: byte * data: ReadOnlyMemory<byte> -> Task
    abstract Close: unit -> unit
    abstract RemoteEndPoint: IPEndPoint | null
    abstract PingMs: int
    abstract TcpPingMs: int
    abstract IsDegraded: bool

/// An application-level session with one device over one NetSync connection.
[<Sealed>]
type Session internal (id: int64, direction: SessionDirection, peerKey: byte[], link: ILink, relayDeviceId: string option) =
    let pending = ConcurrentDictionary<uint32, TaskCompletionSource<byte[]>>()
    let ended = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable nextCallId = 0
    let mutable closed = 0
    let mutable peerInfo: PeerInfo option = None

    let failPending () =
        for KeyValue(callId, tcs) in pending.ToArray() do
            if pending.TryRemove(callId) |> fst then
                tcs.TrySetException(PeerUnavailableException "Соединение с устройством закрыто") |> ignore

    member _.Id = id
    member _.Direction = direction
    member _.IsRelayed = relayDeviceId.IsSome
    member _.RelayDeviceId = relayDeviceId
    member _.PeerKey = peerKey
    member val PeerDeviceId = NetIdentity.GetFingerprint peerKey
    member _.PeerInfo = peerInfo
    member _.RemoteEndPoint = link.RemoteEndPoint
    member _.PingMs = link.PingMs
    /// Round trip on the RPC transport, in milliseconds. -1 until NetSync has a sample.
    member internal _.TcpPingMs = link.TcpPingMs
    member _.IsDegraded = link.IsDegraded
    member _.IsClosed = Volatile.Read(&closed) = 1
    member val OpenedAt = DateTimeOffset.Now

    /// Set when the node closed this session in favour of another one to the same device.
    member val internal Superseded = false with get, set

    /// Completes when the peer's Info has arrived.
    member internal _.Ready: Task = ready.Task
    member internal _.Ended: Task = ended.Task

    member internal _.SetPeerInfo(info: PeerInfo) =
        peerInfo <- Some info

    member internal _.MarkReady() =
        ready.TrySetResult() |> ignore

    member internal _.Send(message: Message) : Task =
        if Volatile.Read(&closed) = 1 then
            Task.FromException(PeerUnavailableException "Соединение с устройством закрыто")
        else
            link.Send(Channels.Control, Message.encodeMemory message)

    /// Sends a raw frame on another channel (bulk data). Waits while the channel's window is full.
    member internal _.SendOn(channel: byte, data: byte[]) : Task =
        if Volatile.Read(&closed) = 1 then
            Task.FromException(PeerUnavailableException "Соединение с устройством закрыто")
        else
            link.Send(channel, ReadOnlyMemory data)

    /// Calls a method registered on the peer. Throws RpcException on an error status,
    /// PeerUnavailableException when the session closes, TimeoutException on timeout.
    member this.CallAsync(methodName: string, payload: byte[], timeout: TimeSpan, ct: CancellationToken) : Task<byte[]> =
        task {
            let callId = uint32 (Interlocked.Increment(&nextCallId))
            let tcs = TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously)
            pending[callId] <- tcs
            try
                do! this.Send(Request { Id = callId; Method = methodName; Payload = payload })
                if this.IsClosed then failPending ()
                return! tcs.Task.WaitAsync(timeout, ct)
            finally
                pending.TryRemove(callId) |> ignore
        }

    member internal _.CompleteCall(response: RpcResponse) =
        match pending.TryRemove response.Id with
        | true, tcs ->
            if response.Status = RpcStatus.Ok then
                tcs.TrySetResult response.Payload |> ignore
            else
                let message =
                    if String.IsNullOrEmpty response.Error then string response.Status else response.Error
                tcs.TrySetException(RpcException(response.Status, message)) |> ignore
        | _ -> () // late answer after a timeout

    /// Closes the underlying connection (idempotent).
    member internal _.Close() =
        if Interlocked.Exchange(&closed, 1) = 0 then
            failPending ()
            ready.TrySetCanceled() |> ignore
            ended.TrySetResult() |> ignore
            link.Close()

    /// The connection closed from the other side or the network.
    member internal _.MarkClosed() =
        if Interlocked.Exchange(&closed, 1) = 0 then
            failPending ()
            ready.TrySetCanceled() |> ignore
            ended.TrySetResult() |> ignore

    override _.ToString() = $"{direction} session {id} with {NetIdentity.GetFingerprint peerKey}"
