namespace Relaydo.Core

open System
open System.Buffers.Binary
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Net
open System.Net.NetworkInformation
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open NetSync
open NetSync.Discovery
open NetSync.Diagnostics
open NetSync.Peers
open NetSync.Relay
open NetSync.Pipeline.Reliability
open NetSync.Transports.Simulation
open Relaydo.Protocol

/// Tunables of a node. Defaults suit production; tests shorten the timings and use port 0.
[<Sealed; AllowNullLiteral>]
type NodeOptions() =
    /// TCP+UDP port of this device's server; 0 picks a free one. Falls back to a free port when taken.
    member val ListenPort = 47800 with get, set
    /// UDP port of LAN discovery datagrams.
    member val DiscoveryPort = LanServerBroadcaster.DefaultDiscoveryPort with get, set
    member val EnableDiscovery = true with get, set
    member val DiscoveryInterval = TimeSpan.FromSeconds 2.0 with get, set
    /// How often paired devices without a session are retried (first retry delay).
    member val ReconnectInterval = TimeSpan.FromSeconds 5.0 with get, set
    member val MaxReconnectDelay = TimeSpan.FromSeconds 60.0 with get, set
    /// One connect attempt to one endpoint, including the Relaydo handshake.
    member val ConnectTimeout = TimeSpan.FromSeconds 5.0 with get, set
    member val PairingOfferLifetime = TimeSpan.FromMinutes 3.0 with get, set
    member val RpcTimeout = TimeSpan.FromSeconds 15.0 with get, set
    member val AppVersion = "0.1.0" with get, set
    /// Test hook: simulated latency and loss on every link.
    member val Simulation: NetworkSimulation | null = null with get, set
    /// Test hook: addresses advertised to peers instead of the interface addresses.
    member val AdvertisedAddresses: IPAddress list option = None with get, set

/// A device heard on the LAN.
type DiscoveredDevice =
    { DeviceId: string
      PublicKey: byte[]
      Name: string
      Platform: string
      EndPoint: IPEndPoint
      PairingOpen: bool
      LastSeen: DateTimeOffset }

/// What this device shows while waiting to be paired.
type PairingOffer =
    { /// Six digits typed on the other device.
      Code: string
      /// relaydo://pair?… for the QR code.
      Link: string
      ExpiresAt: DateTimeOffset }

type PeerStatus =
    | Offline
    | Connecting
    | Online
    /// The device removed the pairing on its side.
    | Revoked

type RpcContext =
    { Session: Session
      Peer: PeerRecord
      CancellationToken: CancellationToken }

/// Handles one remote call: returns the response payload or throws (the caller gets RpcStatus.Failed).
type RpcHandler = RpcContext -> byte[] -> Task<byte[]>

/// Pairing did not complete; Message is meant for the user.
type PairingFailedException(message: string, inner: exn | null) =
    inherit Exception(message, inner)
    new(message) = PairingFailedException(message, null)

/// Reasons this node gives when refusing a connection (NetSync passes them to the client).
module RejectReasons =
    [<Literal>]
    let UnknownDevice = "relaydo:unknown-device"

    [<Literal>]
    let BadCode = "relaydo:bad-code"

    [<Literal>]
    let NoOffer = "relaydo:no-pairing-offer"

    [<Literal>]
    let Malformed = "relaydo:malformed-hello"

    [<Literal>]
    let Self = "relaydo:self"

// The direct peer that negotiated the room is known locally on both ends.
type private RelayRoute = { Room: RelayRoom; RelayId: string }

type RelayedDevice =
    { DeviceId: string
      PublicKey: byte[]
      Name: string
      Platform: string
      ViaDeviceId: string
      ViaName: string }

type RelayPairingRequest =
    { Id: Guid
      DeviceId: string
      DeviceName: string
      ViaName: string
      ExpiresAt: DateTimeOffset }

type internal RelayPurpose =
    | Reconnect
    | PairByLink
    | PairByRequest

type internal InboundTag = { Hello: ConnectHello; Pairing: bool }

type internal OfferState =
    { Code: string
      Secret: byte[]
      Link: string
      ExpiresAt: DateTimeOffset
      mutable FailedAttempts: int }

[<RequireQualifiedAccess>]
type private ActivityMode = Foreground | Standby | Connected

type internal Backoff = { NextAttempt: DateTimeOffset; Delay: TimeSpan }

/// A Relaydo device on the network: its server, its outgoing connections, discovery, pairing and RPC.
/// Thread-safe. Events are raised on background threads.
[<Sealed>]
type Node
    (
        identity: DeviceIdentity,
        deviceName: unit -> string,
        platform: string,
        peers: PeerStore,
        loggerFactory: ILoggerFactory,
        options: NodeOptions
    ) =
    static let maxPairingAttempts = 5

    let log = loggerFactory.CreateLogger "Relaydo.Node"
    let netLog = NetSyncLogger(loggerFactory.CreateLogger "NetSync")
    let gate = obj ()
    let cts = new CancellationTokenSource()
    let wake = new SemaphoreSlim(0)

    let stateChanged = Event<unit>()
    let peerConnected = Event<Session>()
    let peerDisconnected = Event<string>()
    let pairingCompleted = Event<PeerRecord>()
    let pairingRequested = Event<RelayPairingRequest * Task>()

    let mutable server: NetServer | null = null
    let mutable listenPort = 0
    let mutable broadcaster: LanServerBroadcaster | null = null
    let mutable listener: LanServerListener | null = null
    let mutable offer: OfferState option = None
    let mutable technicalName = deviceName ()
    let mutable nextSessionId = 0L
    let mutable started = false
    let mutable activity = ActivityMode.Foreground
    let mutable disposed = 0

    /// Ready sessions, one per device.
    let sessions = Dictionary<string, Session>()
    /// Every inbound session by NetConnection.Id, ready or not.
    let inbound = Dictionary<NetConnection, Session>()
    let relaySlots = new SemaphoreSlim(16)
    let hostSlots = new SemaphoreSlim(16)
    let relayCapability = "relay/1"
    let relayPairingCapability = "relay-pairing/1"
    let relayDirectoryCapability = "relay-directory/1"
    let consentTimeout = TimeSpan.FromSeconds 60.0
    let pairingRequests = Dictionary<Guid, Session * RelayPairingRequest * TaskCompletionSource<bool>>()
    let activeRelayPairings = HashSet<struct (string * string)>()
    let mutable relayEnabled = false
    let relayTimeout = options.ConnectTimeout + options.ConnectTimeout
    let relayPortSize = 2
    let relaySecretSize = 32
    /// Inbound sessions that came in with a valid pairing code/secret and wait for the client's Info.
    let pendingPairing = HashSet<int64>()
    /// Outgoing pairing attempts waiting for PairingAccepted, by session id.
    let pairingWaiters = ConcurrentDictionary<int64, TaskCompletionSource<byte[]>>()
    let registering = Dictionary<string, int>()
    let clients = ConcurrentDictionary<int64, NetClient>()
    let connecting = HashSet<string>()
    let backoff = Dictionary<string, Backoff>()
    let discovered = Dictionary<string, DiscoveredDevice>()
    let handlers = ConcurrentDictionary<string, struct (Permission * RpcHandler)>()
    let channelHandlers = ConcurrentDictionary<byte, Session -> ReadOnlyMemory<byte> -> unit>()
    let capabilities = ConcurrentDictionary<string, unit>()

    let fire (e: Event<'T>) (value: 'T) =
        try e.Trigger value
        with ex -> log.LogError(ex, "Event handler failed")

    let changed () = fire stateChanged ()

    /// Remembering peer addresses can make the peer eligible for reconnect before registration finishes.
    let registerPeer (session: Session) (update: unit -> unit) =
        let peerId = session.PeerDeviceId
        lock gate (fun () ->
            let count = match registering.TryGetValue peerId with | true, count -> count | _ -> 0
            registering[peerId] <- count + 1)
        try update ()
        finally
            lock gate (fun () ->
                if registering[peerId] = 1 then registering.Remove peerId |> ignore
                else registering[peerId] <- registering[peerId] - 1)

    let normalize (ep: IPEndPoint) =
        if ep.Address.IsIPv4MappedToIPv6 then IPEndPoint(ep.Address.MapToIPv4(), ep.Port) else ep

    let sameKey (a: byte[]) (b: byte[]) = a.AsSpan().SequenceEqual(ReadOnlySpan b)

    let observe (t: Task) (what: string) =
        t.ContinueWith(
            (fun (t: Task) -> log.LogDebug(t.Exception, "{What} failed", what)),
            TaskContinuationOptions.OnlyOnFaulted
        )
        |> ignore

    // ---------------------------------------------------------------- configuration

    let baseConfig () =
        let c =
            NetConfig(
                EventDelivery = EventDelivery.Immediate,
                AppId = Wire.AppId,
                AppProtocolVersion = Wire.ProtocolVersion,
                Logger = netLog,
                ConnectTimeoutMs = int options.ConnectTimeout.TotalMilliseconds
            )
        c.Channels[Channels.Control] <- ChannelConfig(TransportType.Tcp, encryption = true, priority = ChannelPriority.High)
        c.Channels[Channels.Bulk] <-
            ChannelConfig(TransportType.Udp, ReliabilityMode.ReliableOrdered, encryption = true, priority = ChannelPriority.Low)
        c.Channels[Channels.Frames] <- ChannelConfig(TransportType.Udp, ReliabilityMode.UnreliableFragmented, encryption = true)
        c.Channels[Channels.Input] <-
            ChannelConfig(TransportType.Udp, ReliabilityMode.ReliableOrdered, encryption = true, priority = ChannelPriority.High)
        c.Channels[Channels.Pointer] <-
            ChannelConfig(TransportType.Udp, ReliabilityMode.UnreliableSequenced, encryption = true, priority = ChannelPriority.High)
        match options.Simulation with
        | null -> ()
        | sim -> c.Simulation <- sim
        c

    let ownAddresses () =
        match options.AdvertisedAddresses with
        | Some addresses -> addresses
        | None -> NetworkAddresses.local ()

    let ownInfo () : PeerInfo =
        { PublicKey = identity.PublicKey
          DeviceName = deviceName ()
          TechnicalName = technicalName
          Platform = platform
          AppVersion = options.AppVersion
          ListenPort = listenPort
          Addresses = ownAddresses () |> List.map string
          Capabilities = [ "rpc/1"; "pairing/1" ] @ (capabilities.Keys |> Seq.sort |> List.ofSeq) }

    let hello auth : ConnectHello =
        { PublicKey = identity.PublicKey
          DeviceName = deviceName ()
          Platform = platform
          Auth = auth }

    let offerIsOpen () =
        match offer with
        | Some o -> o.ExpiresAt > DateTimeOffset.Now
        | None -> false

    let announcement () =
        DiscoveryAnnouncement.encode
            { PublicKey = identity.PublicKey
              DeviceName = deviceName ()
              Platform = platform
              PairingOpen = lock gate offerIsOpen }

    let updateAnnouncement () =
        match broadcaster with
        | null -> ()
        | b -> b.Payload <- announcement ()

    // ---------------------------------------------------------------- sessions

    let preferredInitiator (peerId: string) =
        if String.CompareOrdinal(identity.DeviceId, peerId) < 0 then identity.DeviceId else peerId

    let initiatorOf (s: Session) =
        match s.Direction with
        | Outbound -> identity.DeviceId
        | Inbound -> s.PeerDeviceId

    /// Makes a ready session the device's current one. When two connections to one device exist
    /// (both sides dialled at once), both nodes keep the one dialled by the device with the smaller id.
    let register (s: Session) =
        let kept, loser =
            lock gate (fun () ->
                match sessions.TryGetValue s.PeerDeviceId with
                | true, existing when not (obj.ReferenceEquals(existing, s)) && not existing.IsClosed ->
                    let preferred = preferredInitiator s.PeerDeviceId
                    if (existing.IsRelayed && not s.IsRelayed)
                       || (existing.IsRelayed = s.IsRelayed && (initiatorOf s = preferred || initiatorOf existing <> preferred)) then
                        sessions[s.PeerDeviceId] <- s
                        true, Some existing
                    else
                        false, Some s
                | true, existing when obj.ReferenceEquals(existing, s) -> false, None // already registered
                | _ ->
                    sessions[s.PeerDeviceId] <- s
                    true, None)
        match loser with
        | Some l ->
            log.LogDebug("Duplicate connection to {Peer}: closing {Session}", s.PeerDeviceId, l)
            l.Superseded <- true
            l.Close()
        | None -> ()
        if kept then
            log.LogInformation("Connected to {Peer} ({Direction}, {EndPoint})", s.PeerDeviceId, s.Direction, s.RemoteEndPoint)
            fire peerConnected s
        changed ()

    let onSessionClosed (s: Session) =
        s.MarkClosed()
        pairingWaiters.TryRemove s.Id |> ignore
        let wasCurrent =
            lock gate (fun () ->
                pendingPairing.Remove s.Id |> ignore
                match sessions.TryGetValue s.PeerDeviceId with
                | true, current when obj.ReferenceEquals(current, s) -> sessions.Remove s.PeerDeviceId
                | _ -> false)
        match clients.TryRemove s.Id with
        | true, client -> Task.Run(fun () -> client.Dispose()) |> ignore
        | _ -> ()
        if wasCurrent then
            log.LogInformation("Disconnected from {Peer}", s.PeerDeviceId)
            fire peerDisconnected s.PeerDeviceId
            wake.Release() |> ignore
        changed ()

    /// Updates the stored record with what the peer told about itself and where it was reached.
    let rememberPeer (s: Session) (info: PeerInfo) =
        let observed =
            match s.RemoteEndPoint with
            | null -> []
            | ep ->
                let ep = normalize ep
                match s.Direction with
                | Outbound -> [ ep ]
                | Inbound when info.ListenPort > 0 -> [ IPEndPoint(ep.Address, info.ListenPort) ]
                | Inbound -> []
        let advertised =
            if info.ListenPort > 0 then
                info.Addresses
                |> List.choose (fun a ->
                    match IPAddress.TryParse a with
                    | true, NonNull address -> Some(IPEndPoint(address, info.ListenPort))
                    | _ -> None)
            else
                []
        peers.Update(
            s.PeerDeviceId,
            fun r ->
                { PeerRecord.rememberEndPoints (if s.IsRelayed then [] else observed @ advertised) r with
                    Name = info.DeviceName
                    TechnicalName = info.TechnicalName
                    Platform = info.Platform
                    LastSeen = Some DateTimeOffset.Now
                    RevokedByPeer = false }
        )
        |> ignore

    let handleRequest (s: Session) (req: RpcRequest) =
        let work () : Task =
            task {
                let mutable status = RpcStatus.Ok
                let mutable payload: byte[] = [||]
                let mutable error = ""
                match peers.TryFind s.PeerDeviceId, handlers.TryGetValue req.Method with
                | None, _ ->
                    status <- RpcStatus.Forbidden
                    error <- "Устройство не спарено"
                | Some _, (false, _) ->
                    status <- RpcStatus.UnknownMethod
                    error <- $"Неизвестный метод {req.Method}"
                | Some peer, (true, struct (permission, handler)) when not (Permission.has permission peer.Permissions) ->
                    status <- RpcStatus.Forbidden
                    error <- "Нет разрешения на это действие"
                | Some peer, (true, struct (_, handler)) ->
                    try
                        let! result =
                            handler
                                { Session = s
                                  Peer = peer
                                  CancellationToken = cts.Token }
                                req.Payload
                        payload <- result
                    with
                    | :? RpcException as rpc when rpc.Status = RpcStatus.Forbidden ->
                        status <- RpcStatus.Forbidden
                        error <- "Нет разрешения на это действие"
                    | ex ->
                        log.LogWarning(ex, "RPC {Method} from {Peer} failed", req.Method, s.PeerDeviceId)
                        status <- RpcStatus.Failed
                        error <- ex.Message
                if not s.IsClosed then
                    do!
                        s.Send(
                            Response
                                { Id = req.Id
                                  Status = status
                                  Payload = payload
                                  Error = error }
                        )
            }
        observe (Task.Run(Func<Task>(work))) $"RPC {req.Method}"

    let applyInfo (s: Session) (info: PeerInfo) =
        if not (sameKey info.PublicKey s.PeerKey) then
            log.LogWarning("{Session}: Info carries another key; closing", s)
            s.Close()
        else
            let refresh = s.PeerInfo.IsSome
            s.SetPeerInfo info
            match s.Direction with
            | _ when refresh ->
                // Refresh the existing session without re-registering or echoing Info.
                if lock gate (fun () -> match sessions.TryGetValue s.PeerDeviceId with
                                        | true, active -> obj.ReferenceEquals(active, s)
                                        | _ -> false) then
                    rememberPeer s info
                    changed ()
            | Outbound ->
                // The server answered our Info. Pairing sessions register once PairingAccepted is stored.
                if not (pairingWaiters.ContainsKey s.Id) && (peers.TryFind s.PeerDeviceId).IsSome then
                    rememberPeer s info
                    register s
                else
                    changed ()
            | Inbound ->
                let pairing = lock gate (fun () -> pendingPairing.Remove s.Id)
                let token =
                    if pairing then
                        let token = RandomNumberGenerator.GetBytes Wire.SecretSize
                        let previous = peers.TryFind s.PeerDeviceId
                        let record =
                            { DeviceId = s.PeerDeviceId
                              PublicKey = s.PeerKey
                              Name = info.DeviceName
                              TechnicalName = info.TechnicalName
                              Platform = info.Platform
                              ExtensionGrants = Set.empty
                              PairedAt = DateTimeOffset.Now
                              LastSeen = Some DateTimeOffset.Now
                              EndPoints = previous |> Option.map (fun p -> p.EndPoints) |> Option.defaultValue []
                              Permissions = previous |> Option.map (fun p -> p.Permissions &&& ~~~(Permission.desktop ||| Permission.always)) |> Option.defaultValue Permission.defaults
                              RevokedByPeer = false }
                        peers.Save(record, token)
                        log.LogInformation("Paired with {Peer} ({Name})", s.PeerDeviceId, info.DeviceName)
                        Some token
                    else
                        None
                match peers.TryFind s.PeerDeviceId with
                | Some record ->
                    rememberPeer s info
                    // Info first, then the token: same ordered channel.
                    observe (s.Send(Info(ownInfo ()))) "Info"
                    token |> Option.iter (fun t -> observe (s.Send(PairingAccepted t)) "PairingAccepted")
                    register s
                    if pairing then fire pairingCompleted record
                | None ->
                    // Unpaired while the connection was opening.
                    s.Close()

    let handleInfo (s: Session) (info: PeerInfo) =
        registerPeer s (fun () -> applyInfo s info)
        // The dial is still in progress until the session has been registered.
        s.MarkReady()

    let isCurrent (s: Session) =
        lock gate (fun () ->
            match sessions.TryGetValue s.PeerDeviceId with
            | true, current -> obj.ReferenceEquals(current, s)
            | _ -> false)

    // NetSync lends this buffer until MessageReceived returns. Decode synchronously.
    let handleData (s: Session) (channel: byte) (data: ReadOnlyMemory<byte>) =
        if channel = Channels.Control then
            match Message.decode data with
            | Malformed reason ->
                log.LogWarning("{Session}: malformed message ({Reason}); closing", s, reason)
                s.Close()
            | UnknownMessage id -> log.LogDebug("{Session}: skipping unknown message {Id}", s, id)
            | Decoded message ->
                match message with
                | Info info -> handleInfo s info
                | PairingAccepted token ->
                    match pairingWaiters.TryRemove s.Id with
                    | true, waiter -> waiter.TrySetResult token |> ignore
                    | _ -> log.LogDebug("{Session}: unexpected PairingAccepted", s)
                | Unpaired reason ->
                    log.LogInformation("{Peer} removed the pairing ({Reason})", s.PeerDeviceId, reason)
                    peers.Remove s.PeerDeviceId
                    s.Close()
                    changed ()
                | Request req ->
                    if s.PeerInfo.IsSome then handleRequest s req
                | Response resp -> s.CompleteCall resp
        else
            // Other channels carry feature data (files and screen frames); only ready, registered sessions.
            match channelHandlers.TryGetValue channel with
            | true, handler when s.PeerInfo.IsSome && not s.IsClosed && isCurrent s ->
                try handler s data
                with ex ->
                    log.LogWarning(ex, "{Session}: channel {Channel} handler failed", s, channel)
            | _ -> ()

    // ---------------------------------------------------------------- server side

    let serverLink (conn: NetConnection) =
        { new ILink with
            member _.Send(channel, data) = conn.SendAsync(channel, data).AsTask()
            member _.Close() = observe (conn.DisconnectAsync()) "Disconnect"
            member _.RemoteEndPoint = conn.GetEndPoint TransportType.Tcp
            member _.PingMs = conn.PingMs
            member _.TcpPingMs = conn.GetPing TransportType.Tcp
            member _.IsDegraded = conn.IsDegraded }

    let tryConsumeOffer (matches: OfferState -> bool) =
        let result, offerChanged =
            lock gate (fun () ->
                match offer with
                | None -> Error RejectReasons.NoOffer, false
                | Some o when o.ExpiresAt <= DateTimeOffset.Now ->
                    offer <- None
                    Error RejectReasons.NoOffer, true
                | Some o when matches o ->
                    offer <- None // one pairing per offer
                    Ok(), true
                | Some o ->
                    o.FailedAttempts <- o.FailedAttempts + 1
                    if o.FailedAttempts >= maxPairingAttempts then
                        offer <- None
                        Error RejectReasons.BadCode, true
                    else
                        Error RejectReasons.BadCode, false)
        if offerChanged then
            updateAnnouncement ()
            changed ()
        result

    let acceptConnection (request: ConnectionRequest) (hello: ConnectHello) pairing =
        request.Connection.Tag <- box { Hello = hello; Pairing = pairing }
        ConnectionDecision.Accept()

    let approve (request: ConnectionRequest) : ValueTask<ConnectionDecision> =
        let accept = acceptConnection request
        let decision =
            match ConnectHello.decode request.ConnectData with
            | Error reason ->
                log.LogDebug("Refused {EndPoint}: malformed hello ({Reason})", request.RemoteEndPoint, reason)
                ConnectionDecision.Reject RejectReasons.Malformed
            | Ok hello when sameKey hello.PublicKey identity.PublicKey -> ConnectionDecision.Reject RejectReasons.Self
            | Ok hello ->
                match hello.Auth with
                | Token token ->
                    let valid =
                        match peers.TryFindByKey hello.PublicKey with
                        | Some peer ->
                            match peers.TryGetToken peer with
                            | Some expected -> CryptographicOperations.FixedTimeEquals(ReadOnlySpan expected, ReadOnlySpan token)
                            | None -> false
                        | None -> false
                    if valid then
                        accept hello false
                    else
                        log.LogInformation("Refused {Device} from {EndPoint}: not paired", NetIdentity.GetFingerprint hello.PublicKey, request.RemoteEndPoint)
                        ConnectionDecision.Reject RejectReasons.UnknownDevice
                | PairingCode code ->
                    let typed = Encoding.ASCII.GetBytes(code.Replace(" ", "").Replace("-", ""))
                    match tryConsumeOffer (fun o -> CryptographicOperations.FixedTimeEquals(ReadOnlySpan(Encoding.ASCII.GetBytes o.Code), ReadOnlySpan typed)) with
                    | Ok() -> accept hello true
                    | Error reason -> ConnectionDecision.Reject reason
                | PairingSecret secret ->
                    match tryConsumeOffer (fun o -> CryptographicOperations.FixedTimeEquals(ReadOnlySpan o.Secret, ReadOnlySpan secret)) with
                    | Ok() -> accept hello true
                    | Error reason -> ConnectionDecision.Reject reason
        ValueTask<ConnectionDecision>(decision)

    let onConnectionOpened relayId (conn: NetConnection) =
        match conn.Tag with
        | :? InboundTag as tag ->
            let s = Session(Interlocked.Increment(&nextSessionId), Inbound, tag.Hello.PublicKey, serverLink conn, relayId)
            lock gate (fun () ->
                inbound[conn] <- s
                if tag.Pairing then pendingPairing.Add s.Id |> ignore)
            // Nothing is sent yet: NetSync sends JoinAccept after this event, and the client opens with its Info.
            changed ()
        | _ -> observe (conn.DisconnectAsync()) "Disconnect"

    let onServerData (conn: NetConnection) (channel: byte) (data: ReadOnlyMemory<byte>) =
        match lock gate (fun () -> match inbound.TryGetValue conn with | true, s -> Some s | _ -> None) with
        | Some s -> handleData s channel data
        | None -> ()

    let onConnectionClosed (conn: NetConnection) (reason: NetSync.Transports.DisconnectReason) =
        let s =
            lock gate (fun () ->
                match inbound.TryGetValue conn with
                | true, s ->
                    inbound.Remove conn |> ignore
                    Some s
                | _ -> None)
        s |> Option.iter (fun session ->
            log.LogDebug("{Session} closed by the transport: {Reason}", session, reason)
            onSessionClosed session)

    let configureRoom (config: NetConfig) (route: RelayRoute) =
        let room = route.Room
        config.Logger <- NullNetLogger.Instance
        config.TransportFactories[TransportType.Tcp] <- room.Tcp
        config.TransportFactories[TransportType.Udp] <- room.Udp

    let createServer (relayedRoom: RelayRoute option) (approver: ConnectionRequest -> ValueTask<ConnectionDecision>) =
        let config = baseConfig ()
        config.Encryption <- EncryptionConfig(Mode = KeyExchangeMode.Ecdh, ServerIdentity = identity.NetIdentity)
        relayedRoom |> Option.iter (configureRoom config)
        let server = new NetServer(config)
        server.ConnectionApprover <- ConnectionApprover approver
        server.add_ConnectionOpened (onConnectionOpened (relayedRoom |> Option.map _.RelayId))
        server.add_ConnectionClosed (fun conn reason -> onConnectionClosed conn reason)
        server.add_MessageReceived (fun conn channel data -> onServerData conn channel data)
        server

    let directEndPoint (s: Session) =
        match s.RemoteEndPoint with
        | NonNull ep when not s.IsRelayed && not s.IsClosed && isCurrent s -> normalize ep
        | _ -> raise (PeerUnavailableException "Для ретрансляции нужно прямое подключение")

    let supportsDirectCapability capability (s: Session) =
        not s.IsRelayed && not s.IsClosed
        && (s.PeerInfo |> Option.exists (fun info -> List.contains capability info.Capabilities))

    let supportsRelay = supportsDirectCapability relayCapability

    let relayCandidates capability =
        lock gate (fun () -> sessions.Values |> Seq.filter (supportsDirectCapability capability) |> List.ofSeq)

    let getSession deviceId =
        lock gate (fun () ->
            match sessions.TryGetValue deviceId with
            | true, s when not s.IsClosed -> Some s
            | _ -> None)

    let canShare deviceId =
        peers.TryFind deviceId
        |> Option.exists (fun peer -> not peer.RevokedByPeer && Permission.has Permission.ShareViaRelay peer.Permissions)

    let describe (s: Session) : RelayDevice =
        let info = s.PeerInfo.Value
        { PublicKey = s.PeerKey
          Name = info.DeviceName
          Platform = info.Platform }

    let listRelayDevices (context: RpcContext) (payload: byte[]) =
        if payload.Length <> 0 then invalidArg "payload" "Неизвестный запрос списка устройств"
        directEndPoint context.Session |> ignore
        relayCandidates relayDirectoryCapability
        |> List.filter (fun s -> s.PeerDeviceId <> context.Peer.DeviceId && canShare s.PeerDeviceId)
        |> List.map describe
        |> List.sortBy (fun device -> device.Name)
        |> RelayDevices.encode
        |> Task.FromResult

    let confirmRelayPairing (parent: Session) (requester: RelayDevice) (ct: CancellationToken) : Task =
        task {
            let deviceId = NetIdentity.GetFingerprint requester.PublicKey
            let request =
                { Id = Guid.NewGuid()
                  DeviceId = deviceId
                  DeviceName = requester.Name
                  ViaName = parent.PeerInfo.Value.DeviceName
                  ExpiresAt = DateTimeOffset.UtcNow + consentTimeout }
            let decision = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            lock gate (fun () ->
                if pairingRequests.Count >= 16 then invalidOp "Слишком много запросов на спаривание"
                if pairingRequests.Values |> Seq.exists (fun (_, r, _) -> r.DeviceId = deviceId) then
                    invalidOp "Запрос от этого устройства уже ожидает подтверждения"
                pairingRequests.Add(request.Id, (parent, request, decision)))
            fire pairingRequested (request, decision.Task :> Task)
            changed ()
            try
                try
                    let! completed = Task.WhenAny(decision.Task :> Task, parent.Ended).WaitAsync(consentTimeout, ct)
                    if not (obj.ReferenceEquals(completed, decision.Task)) || not (isCurrent parent) || parent.IsClosed then
                        raise (PeerUnavailableException "Связь с промежуточным устройством потеряна")
                    if not decision.Task.Result then invalidOp "Устройство отклонило запрос на спаривание"
                with :? TimeoutException ->
                    invalidOp "Устройство не ответило на запрос за 60 секунд"
            finally
                decision.TrySetResult(false) |> ignore
                lock gate (fun () -> pairingRequests.Remove request.Id |> ignore)
                changed ()
        }

    let encodePort port =
        let bytes = Array.zeroCreate<byte> relayPortSize
        BinaryPrimitives.WriteUInt16BigEndian(Span bytes, uint16 port)
        bytes

    let readRelayEndpoint (address: IPAddress) (payload: byte[]) =
        let port = int (BinaryPrimitives.ReadUInt16BigEndian(ReadOnlySpan(payload, 0, relayPortSize)))
        if port = 0 then invalidArg "payload" "Некорректный порт ретрансляции"
        IPEndPoint(address, port)

    // The room at C accepts one successful join from the expected, proven client identity.
    let hostRelay purpose (context: RpcContext) (payload: byte[]) : Task<byte[]> =
        task {
            let headerSize = relayPortSize + 2 * relaySecretSize
            if payload.Length < headerSize + Wire.PublicKeySize || payload.Length > 1024 then
                invalidArg "payload" "Некорректный запрос ретрансляции"
            let parent = context.Session
            let endpoint = readRelayEndpoint (directEndPoint parent).Address payload
            let roomSecret = payload[relayPortSize .. relayPortSize + relaySecretSize - 1]
            let secret = Convert.ToHexString roomSecret
            let accessKey = Convert.ToHexString(payload, relayPortSize + relaySecretSize, relaySecretSize)
            let keyData = payload[headerSize..]
            let! key =
                task {
                    match purpose with
                    | PairByRequest ->
                        match RelayDevices.decode (ReadOnlyMemory keyData) with
                        | Ok [ requester ] when not (sameKey requester.PublicKey identity.PublicKey)
                                                && not (sameKey requester.PublicKey parent.PeerKey) ->
                            do! confirmRelayPairing parent requester context.CancellationToken
                            return requester.PublicKey
                        | _ -> return invalidArg "payload" "Некорректное устройство в запросе"
                    | _ ->
                        if keyData.Length <> Wire.PublicKeySize then invalidArg "payload" "Некорректный ключ устройства"
                        match purpose, peers.TryFindByKey keyData with
                        | PairByLink, _ when not (lock gate offerIsOpen) ->
                            invalidOp "На устройстве назначения не открыто спаривание или ссылка устарела"
                        | Reconnect, Some peer when not peer.RevokedByPeer -> ()
                        | Reconnect, _ -> invalidOp "Устройство не спарено"
                        | _ -> ()
                        return keyData
                }
            if not (hostSlots.Wait 0) then invalidOp "Достигнут лимит ретрансляций"
            let accepted = TaskCompletionSource<NetConnection>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable claimed = 0
            let expectedAuth = function
                | Token _ -> purpose = Reconnect
                | PairingSecret _ -> purpose <> Reconnect
                | PairingCode _ -> false
            let approveRelay (request: ConnectionRequest) =
                match ConnectHello.decode request.ConnectData with
                | Ok hello
                    when expectedAuth hello.Auth && sameKey hello.PublicKey key
                         && request.ClientIdentityKey.Span.SequenceEqual(ReadOnlySpan key)
                         && not parent.IsClosed && isCurrent parent ->
                    if Interlocked.CompareExchange(&claimed, 1, 0) = 0 then
                        let decision =
                            match purpose, hello.Auth with
                            | PairByRequest, PairingSecret token when sameKey token roomSecret ->
                                ValueTask<ConnectionDecision>(acceptConnection request hello true)
                            | PairByRequest, _ ->
                                ValueTask<ConnectionDecision>(ConnectionDecision.Reject RejectReasons.BadCode)
                            | _ -> approve request
                        if not decision.Result.IsAccepted then Volatile.Write(&claimed, 0)
                        decision
                    else
                        ValueTask<ConnectionDecision>(ConnectionDecision.Reject "relaydo:room-in-use")
                | _ -> ValueTask<ConnectionDecision>(ConnectionDecision.Reject "relaydo:relay-identity")
            let room = RelayRoom(secret, RelayEndPoint = endpoint, AccessKey = accessKey, AllowDirect = false)
            let host = createServer (Some { Room = room; RelayId = parent.PeerDeviceId }) approveRelay
            // Handshake acceptance and opening are separate; start the idle timer from room creation.
            host.add_ConnectionOpened (fun conn -> accepted.TrySetResult conn |> ignore)
            try
                use timeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken)
                timeout.CancelAfter options.ConnectTimeout
                let! _ = host.StartAsync(0, timeout.Token)
                let keepOpen () : Task =
                    task {
                        use ownedHost = host
                        try
                            let! conn = accepted.Task.WaitAsync(relayTimeout, context.CancellationToken)
                            let active () =
                                lock gate (fun () -> inbound.ContainsKey conn)
                                && not parent.IsClosed && isCurrent parent
                            while active () do
                                do! Task.Delay(250, context.CancellationToken)
                        with
                        | :? TimeoutException
                        | :? OperationCanceledException -> ()
                        do! ownedHost.StopAsync()
                    }
                observe (task {
                    try do! keepOpen ()
                    finally hostSlots.Release() |> ignore
                }) "Relay room host"
                return [||]
            with ex ->
                host.Dispose()
                hostSlots.Release() |> ignore
                return raise ex
        }

    // B owns a bounded, single-room relay. Its key is scoped to this one route.
    let openRelay purpose (context: RpcContext) (key: byte[]) : Task<byte[]> =
        task {
            if key.Length <> Wire.PublicKeySize then invalidArg "key" "Некорректный ключ устройства"
            let source = context.Session
            directEndPoint source |> ignore
            let targetId = NetIdentity.GetFingerprint key
            let capability, hostMethod =
                match purpose with
                | Reconnect -> relayCapability, "relay.host"
                | PairByLink -> relayPairingCapability, "relay.host-pairing"
                | PairByRequest -> relayDirectoryCapability, "relay.host-request"
            let target =
                match getSession targetId with
                | Some s when s.Id <> source.Id && supportsDirectCapability capability s -> s
                | _ -> raise (PeerUnavailableException "Нет прямого подключения к устройству")
            if purpose = PairByRequest && not (canShare targetId) then
                invalidOp "Это устройство больше не опубликовано через промежуточный компьютер"
            if not (relaySlots.Wait 0) then invalidOp "Достигнут лимит ретрансляций"
            let pair =
                if String.CompareOrdinal(source.PeerDeviceId, targetId) < 0 then struct (source.PeerDeviceId, targetId)
                else struct (targetId, source.PeerDeviceId)
            if purpose = PairByRequest && not (lock gate (fun () -> activeRelayPairings.Add pair)) then
                relaySlots.Release() |> ignore
                invalidOp "Между этими устройствами уже идёт спаривание"
            let release () =
                if purpose = PairByRequest then
                    lock gate (fun () -> activeRelayPairings.Remove pair |> ignore)
                relaySlots.Release() |> ignore
            let secret = RandomNumberGenerator.GetBytes relaySecretSize
            let accessKey = RandomNumberGenerator.GetBytes relaySecretSize
            let relay = new NetRelayServer(MaxRooms = 1, MaxClientsPerRoom = 1, AccessKey = Convert.ToHexString accessKey, AllowDirect = false)
            try
                let! port = relay.StartAsync(0, context.CancellationToken)
                let portBytes = encodePort port
                let allowed () =
                    not source.IsClosed && isCurrent source && not target.IsClosed && isCurrent target
                    && (peers.TryFind source.PeerDeviceId
                        |> Option.exists (fun peer -> not peer.RevokedByPeer && Permission.has Permission.Relay peer.Permissions))
                let sourceData, timeout =
                    if purpose = PairByRequest then RelayDevices.encode [ describe source ], relayTimeout + consentTimeout
                    else source.PeerKey, relayTimeout
                let! _ = target.CallAsync(hostMethod, Array.concat [ portBytes; secret; accessKey; sourceData ], timeout, context.CancellationToken)
                if not (allowed ()) || (purpose = PairByRequest && not (canShare targetId)) then
                    invalidOp "Разрешение на подключение изменилось"
                observe (task {
                    use ownedRelay = relay
                    try
                        try
                            while allowed () && ownedRelay.RoomCount > 0 do
                                do! Task.Delay(250, context.CancellationToken)
                        with :? OperationCanceledException -> ()
                    finally
                        release ()
                }) "Relay room forwarder"
                return Array.append portBytes secret
            with ex ->
                relay.Dispose()
                release ()
                return raise ex
        }

    let requestRelay (relay: Session) methodName (key: byte[]) extraTimeout =
        task {
            let address = (directEndPoint relay).Address
            let! payload = relay.CallAsync(methodName, key, relayTimeout + options.ConnectTimeout + extraTimeout, cts.Token)
            if payload.Length <> relayPortSize + relaySecretSize then
                invalidOp "Некорректный ответ ретранслятора"
            let endpoint = readRelayEndpoint address payload
            let secret = payload[relayPortSize..]
            let room = RelayRoom(Convert.ToHexString secret, AllowDirect = false)
            return endpoint, { Room = room; RelayId = relay.PeerDeviceId }, secret
        }

    // ---------------------------------------------------------------- client side

    let clientLink (client: NetClient) (endpoint: IPEndPoint) =
        { new ILink with
            member _.Send(channel, data) = client.SendAsync(channel, data).AsTask()
            member _.Close() = Task.Run(fun () -> client.Disconnect()) |> ignore
            member _.RemoteEndPoint = endpoint
            member _.PingMs = client.PingMs
            member _.TcpPingMs = client.GetPing TransportType.Tcp
            member _.IsDegraded = client.IsDegraded }

    /// Opens a NetSync connection and sends our Info. The session becomes ready when the server's Info arrives.
    let connectOutgoing
        (endpoint: IPEndPoint)
        (auth: PeerAuth)
        (pinned: byte[] option)
        (pairingWaiter: TaskCompletionSource<byte[]> option)
        (room: RelayRoute option)
        : Task<Session> =
        task {
            let config = baseConfig ()
            config.Encryption <- EncryptionConfig(Mode = KeyExchangeMode.Ecdh, ClientIdentity = identity.NetIdentity)
            room |> Option.iter (configureRoom config)
            pinned |> Option.iter config.Encryption.TrustedServerKeys.Add
            let client = new NetClient(config)
            let mutable session: Session option = None
            client.add_MessageReceived (fun channel data ->
                match session with
                | Some s -> handleData s channel data
                | None -> ())
            client.add_Disconnected (fun reason ->
                match session with
                | Some s ->
                    log.LogDebug("{Session} closed by the transport: {Reason}", s, reason)
                    onSessionClosed s
                | None -> ())
            try
                do! client.ConnectAsync(endpoint, ReadOnlyMemory(ConnectHello.encode (hello auth)), cts.Token)
            with ex ->
                client.Dispose()
                Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
            let peerKey =
                match pinned, client.ServerIdentityKey with
                | Some key, _ -> key
                | None, NonNull key -> key
                | _ ->
                    client.Dispose()
                    raise (PairingFailedException "Устройство не предъявило ключ")
            let s = Session(Interlocked.Increment(&nextSessionId), Outbound, peerKey, clientLink client endpoint, room |> Option.map _.RelayId)
            clients[s.Id] <- client
            pairingWaiter |> Option.iter (fun w -> pairingWaiters[s.Id] <- w)
            session <- Some s
            if not client.IsConnected then
                onSessionClosed s
                raise (PeerUnavailableException "Соединение закрылось сразу после открытия")
            do! s.Send(Info(ownInfo ()))
            return s
        }

    let awaitReady (s: Session) =
        task {
            try
                do! s.Ready.WaitAsync(options.ConnectTimeout, cts.Token)
            with _ ->
                s.Close()
                raise (PeerUnavailableException "Устройство не ответило")
        }

    let candidateEndPoints (peer: PeerRecord) =
        let fromDiscovery =
            lock gate (fun () ->
                match discovered.TryGetValue peer.DeviceId with
                | true, d -> [ d.EndPoint ]
                | _ -> [])
        fromDiscovery @ peer.EndPoints |> List.distinctBy string

    let markRevoked (deviceId: string) =
        peers.Update(deviceId, fun r -> { r with RevokedByPeer = true }) |> ignore

    /// Tries every known endpoint of a paired device until one connects.
    let tryConnectPeer (peer: PeerRecord) : Task<bool> =
        task {
            match peers.TryGetToken peer with
            | None ->
                log.LogWarning("No pairing token for {Peer}; it has to be paired again", peer.DeviceId)
                markRevoked peer.DeviceId
                return false
            | Some token ->
                let mutable remaining = candidateEndPoints peer
                let mutable connected = false
                let mutable stop = false
                while not connected && not stop && not remaining.IsEmpty do
                    let endpoint = remaining.Head
                    remaining <- remaining.Tail
                    try
                        let! s = connectOutgoing endpoint (Token token) (Some peer.PublicKey) None None
                        do! awaitReady s
                        connected <- true
                    with
                    | :? ConnectionRejectedException as ex when ex.Reason = RejectReasons.UnknownDevice ->
                        log.LogInformation("{Peer} no longer knows this device", peer.DeviceId)
                        markRevoked peer.DeviceId
                        stop <- true
                    | :? ConnectionRejectedException as ex when ex.Rejection = ConnectionRejection.ServerIdentity ->
                        log.LogWarning("{EndPoint} answered with another identity than {Peer}", endpoint, peer.DeviceId)
                    | ex -> log.LogDebug("Connect to {Peer} at {EndPoint} failed: {Error}", peer.DeviceId, endpoint, ex.Message)
                if relayEnabled && not connected && not stop && not cts.IsCancellationRequested then
                    let mutable relays = relayCandidates relayCapability
                    while not connected && not stop && not relays.IsEmpty && not cts.IsCancellationRequested do
                        let relay = relays.Head
                        relays <- relays.Tail
                        try
                            let! endpoint, room, _ = requestRelay relay "relay.open" peer.PublicKey TimeSpan.Zero
                            let! session = connectOutgoing endpoint (Token token) (Some peer.PublicKey) None (Some room)
                            do! awaitReady session
                            connected <- true
                        with
                        | :? ConnectionRejectedException as ex when ex.Reason = RejectReasons.UnknownDevice ->
                            markRevoked peer.DeviceId
                            stop <- true
                        | ex ->
                            log.LogDebug("Relay to {Peer} via {Relay} failed: {ErrorType}", peer.DeviceId, relay.PeerDeviceId, ex.GetType().Name)
                return connected
        }

    // ---------------------------------------------------------------- background work

    let startDueConnects () =
        let now = DateTimeOffset.Now
        let due =
            lock gate (fun () ->
                (if activity = ActivityMode.Standby then [] else peers.All)
                |> List.filter (fun p ->
                    not p.RevokedByPeer
                    && not (sessions.ContainsKey p.DeviceId)
                    && not (connecting.Contains p.DeviceId)
                    && not (registering.ContainsKey p.DeviceId)
                    && match backoff.TryGetValue p.DeviceId with
                       | true, b -> b.NextAttempt <= now
                       | _ -> true)
                |> List.filter (fun p ->
                    not p.EndPoints.IsEmpty || discovered.ContainsKey p.DeviceId
                    || (relayEnabled && (sessions.Values |> Seq.exists supportsRelay)))
                |> List.map (fun p ->
                    connecting.Add p.DeviceId |> ignore
                    p))
        if not due.IsEmpty then changed ()
        for peer in due do
            let attempt () : Task =
                task {
                    let! ok =
                        task {
                            try return! tryConnectPeer peer
                            with ex ->
                                log.LogDebug(ex, "Connect attempt to {Peer} failed", peer.DeviceId)
                                return false
                        }
                    lock gate (fun () ->
                        connecting.Remove peer.DeviceId |> ignore
                        if ok then
                            backoff.Remove peer.DeviceId |> ignore
                        else
                            let delay =
                                match backoff.TryGetValue peer.DeviceId with
                                | true, b -> TimeSpan.FromTicks(min (b.Delay.Ticks * 2L) options.MaxReconnectDelay.Ticks)
                                | _ -> options.ReconnectInterval
                            backoff[peer.DeviceId] <- { NextAttempt = DateTimeOffset.Now + delay; Delay = delay })
                    changed ()
                }
            observe (Task.Run(Func<Task>(attempt))) "Reconnect"

    let expireStale () =
        let now = DateTimeOffset.Now
        let ttl = TimeSpan.FromTicks(max (options.DiscoveryInterval.Ticks * 4L) (TimeSpan.FromSeconds 8.0).Ticks)
        let removedAny, offerExpired =
            lock gate (fun () ->
                let stale =
                    discovered.Values |> Seq.filter (fun d -> now - d.LastSeen > ttl) |> Seq.map (fun d -> d.DeviceId) |> List.ofSeq
                for id in stale do
                    discovered.Remove id |> ignore
                let expired =
                    match offer with
                    | Some o when o.ExpiresAt <= now ->
                        offer <- None
                        true
                    | _ -> false
                not stale.IsEmpty, expired)
        if offerExpired then updateAnnouncement ()
        if removedAny || offerExpired then changed ()

    let maintenanceLoop () : Task =
        task {
            while not cts.IsCancellationRequested do
                try
                    let interval =
                        lock gate (fun () ->
                            match activity with
                            | ActivityMode.Foreground -> options.ReconnectInterval
                            | ActivityMode.Connected -> max options.ReconnectInterval (TimeSpan.FromSeconds 30.)
                            | ActivityMode.Standby -> Timeout.InfiniteTimeSpan)
                    let! _ = wake.WaitAsync(interval, cts.Token)
                    expireStale ()
                    startDueConnects ()
                with
                | :? OperationCanceledException -> ()
                | ex -> log.LogError(ex, "Node maintenance failed")
        }

    let onDiscovered (found: DiscoveredServer) =
        match DiscoveryAnnouncement.decode (ReadOnlyMemory found.Payload) with
        | Ok a when not (sameKey a.PublicKey identity.PublicKey) ->
            let device =
                { DeviceId = NetIdentity.GetFingerprint a.PublicKey
                  PublicKey = a.PublicKey
                  Name = a.DeviceName
                  Platform = a.Platform
                  EndPoint = normalize found.EndPoint
                  PairingOpen = a.PairingOpen
                  LastSeen = DateTimeOffset.Now }
            let isChanged =
                lock gate (fun () ->
                    if activity <> ActivityMode.Foreground || disposed <> 0 then false
                    else
                        let isChanged =
                            match discovered.TryGetValue device.DeviceId with
                            | true, old ->
                                not (old.EndPoint.Equals device.EndPoint)
                                || old.Name <> device.Name
                                || old.PairingOpen <> device.PairingOpen
                            | _ -> true
                        discovered[device.DeviceId] <- device
                        // News about a paired device: retry it now instead of waiting out the backoff.
                        if isChanged then backoff.Remove device.DeviceId |> ignore
                        isChanged)
            if isChanged then
                changed ()
                wake.Release() |> ignore
        | Ok _ -> () // our own announcement
        | Error reason -> log.LogDebug("Ignoring discovery datagram from {EndPoint}: {Reason}", found.EndPoint, reason)

    let onNetworkChanged _ =
        log.LogInformation("Network addresses changed; retrying paired devices")
        lock gate (fun () -> backoff.Clear())
        updateAnnouncement ()
        wake.Release() |> ignore

    let networkChangedHandler = NetworkAddressChangedEventHandler(fun _ e -> onNetworkChanged e)

    let startDiscovery () =
        try
            let b =
                new LanServerBroadcaster(
                    Wire.AppId,
                    listenPort,
                    options.DiscoveryPort,
                    int options.DiscoveryInterval.TotalMilliseconds,
                    netLog
                )
            b.Payload <- announcement ()
            b.Start()
            broadcaster <- b
        with ex -> log.LogWarning(ex, "LAN announcements are unavailable")
        try
            let l = new LanServerListener(Wire.AppId, options.DiscoveryPort, netLog)
            l.add_ServerDiscovered (fun found -> onDiscovered found)
            l.Start()
            listener <- l
        with ex -> log.LogWarning(ex, "LAN discovery is unavailable (port {Port})", options.DiscoveryPort)

    // Only the foreground advertises and scans. Recreate both sockets on resume,
    // including after a Wi-Fi change. Neither operation touches established sessions.
    let stopDiscovery () =
        match broadcaster with
        | null -> ()
        | b -> broadcaster <- null; b.Dispose()
        match listener with
        | null -> ()
        | l -> listener <- null; l.Dispose()
        discovered.Clear()

    let ensureStarted () =
        if not started then invalidOp "The node is not started"

    // ---------------------------------------------------------------- public API

    do
        handlers["sys.ping"] <- struct (Permission.None, (fun _ payload -> Task.FromResult payload))
        peers.Changed.Add(fun () -> changed ())

    member internal _.EnableRelay() =
        if started then invalidOp "Enable relay before starting the node"
        handlers["relay.open"] <- struct (Permission.Relay, openRelay Reconnect)
        handlers["relay.host"] <- struct (Permission.None, hostRelay Reconnect)
        handlers["relay.pair"] <- struct (Permission.Relay, openRelay PairByLink)
        handlers["relay.host-pairing"] <- struct (Permission.None, hostRelay PairByLink)
        capabilities[relayCapability] <- ()
        capabilities[relayPairingCapability] <- ()
        handlers["relay.devices"] <- struct (Permission.Relay, listRelayDevices)
        handlers["relay.request-pairing"] <- struct (Permission.Relay, openRelay PairByRequest)
        handlers["relay.host-request"] <- struct (Permission.None, hostRelay PairByRequest)
        capabilities[relayDirectoryCapability] <- ()
        relayEnabled <- true

    member _.Identity = identity
    member _.DeviceId = identity.DeviceId
    member _.DeviceName = deviceName ()
    member internal _.TechnicalName with set value = technicalName <- value
    member _.Platform = platform
    member _.Peers = peers
    /// Port the server listens on (after StartAsync).
    member _.ListenPort = listenPort

    /// Raised after any change of peers, sessions, discovered devices or the pairing offer.
    [<CLIEvent>]
    member _.StateChanged = stateChanged.Publish

    /// A paired device became reachable (one event per device, even if both sides dialled).
    [<CLIEvent>]
    member _.PeerConnected = peerConnected.Publish

    /// The current session with a device closed; the argument is the DeviceId.
    [<CLIEvent>]
    member _.PeerDisconnected = peerDisconnected.Publish

    /// A pairing finished on either side.
    [<CLIEvent>]
    member _.PairingCompleted = pairingCompleted.Publish

    /// Starts the server, discovery and the reconnect loop.
    member _.StartAsync() : Task =
        task {
            if started then invalidOp "Already started"
            let tryStart (s: NetServer) (port: int) =
                task {
                    try
                        let! p = s.StartAsync(port, cts.Token)
                        return Some p
                    with ex ->
                        log.LogWarning("Port {Port} is unavailable: {Error}", port, ex.Message)
                        return None
                }
            let first = createServer None approve
            let! port = tryStart first options.ListenPort
            match port with
            | Some p ->
                server <- first
                listenPort <- p
            | None when options.ListenPort <> 0 ->
                first.Dispose()
                let second = createServer None approve
                let! p = second.StartAsync(0, cts.Token)
                server <- second
                listenPort <- p
            | None -> failwith "Could not start the Relaydo server"
            log.LogInformation("Listening on port {Port}", listenPort)

            NetworkChange.add_NetworkAddressChanged networkChangedHandler
            lock gate (fun () ->
                started <- true
                if options.EnableDiscovery && activity = ActivityMode.Foreground && disposed = 0 then startDiscovery ())
            observe (Task.Run(Func<Task>(maintenanceLoop))) "Node maintenance"
            wake.Release() |> ignore
        }

    member _.Status(deviceId: string) : PeerStatus =
        match peers.TryFind deviceId with
        | Some p when p.RevokedByPeer -> Revoked
        | _ ->
            lock gate (fun () ->
                if sessions.ContainsKey deviceId then Online
                elif connecting.Contains deviceId then Connecting
                else Offline)

    member _.TryGetSession(deviceId: string) : Session option =
        lock gate (fun () ->
            match sessions.TryGetValue deviceId with
            | true, s when not s.IsClosed -> Some s
            | _ -> None)

    member _.Sessions: Session list = lock gate (fun () -> sessions.Values |> List.ofSeq)

    member this.RefreshDeviceName() =
        lock gate (fun () ->
            offer <- offer |> Option.map (fun old ->
                match PairingLink.tryParse old.Link with
                | Ok link -> { old with Link = PairingLink.toUri { link with DeviceName = deviceName () } }
                | Error _ -> old))
        updateAnnouncement ()
        let info = Info(ownInfo ())
        for session in this.Sessions do observe (session.Send info) "Refresh Info"
        changed ()

    member _.Discovered: DiscoveredDevice list =
        lock gate (fun () -> discovered.Values |> Seq.sortBy (fun d -> d.Name) |> List.ofSeq)

    member _.CurrentOffer: PairingOffer option =
        lock gate (fun () ->
            match offer with
            | Some o when o.ExpiresAt > DateTimeOffset.Now ->
                Some
                    { Code = o.Code
                      Link = o.Link
                      ExpiresAt = o.ExpiresAt }
            | _ -> None)

    /// Shows a new pairing code (replacing any previous one) valid for PairingOfferLifetime.
    member _.OpenPairingOffer() : PairingOffer =
        ensureStarted ()
        let code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6")
        let secret = RandomNumberGenerator.GetBytes Wire.SecretSize
        let endpoints =
            match ownAddresses () with
            | [] -> [ IPEndPoint(IPAddress.Loopback, listenPort) ]
            | addresses -> addresses |> List.map (fun a -> IPEndPoint(a, listenPort))
        let link =
            PairingLink.toUri
                { PublicKey = identity.PublicKey
                  Secret = secret
                  DeviceName = deviceName ()
                  EndPoints = endpoints }
        let state =
            { Code = code
              Secret = secret
              Link = link
              ExpiresAt = DateTimeOffset.Now + options.PairingOfferLifetime
              FailedAttempts = 0 }
        lock gate (fun () -> offer <- Some state)
        updateAnnouncement ()
        changed ()
        { Code = code
          Link = link
          ExpiresAt = state.ExpiresAt }

    member _.ClosePairingOffer() =
        let wasOpen = lock gate (fun () -> offer.IsSome)
        lock gate (fun () -> offer <- None)
        if wasOpen then
            updateAnnouncement ()
            changed ()

    member internal _.PairingRequested = pairingRequested.Publish
    member _.RelayPairingRequests =
        lock gate (fun () -> pairingRequests.Values |> Seq.map (fun (_, request, _) -> request) |> List.ofSeq)

    member _.ReplyToRelayPairing(id: Guid, accept: bool) =
        lock gate (fun () ->
            match pairingRequests.TryGetValue id with
            | true, (parent, request, decision)
                when request.ExpiresAt > DateTimeOffset.UtcNow && not parent.IsClosed && isCurrent parent ->
                decision.TrySetResult accept
            | _ -> false)

    member _.ListRelayedDevicesAsync() : Task<RelayedDevice list> =
        task {
            let! lists =
                if not relayEnabled then Task.FromResult [||]
                else
                    relayCandidates relayDirectoryCapability
                    |> List.map (fun relay ->
                        task {
                            try
                                let! bytes = relay.CallAsync("relay.devices", [||], options.ConnectTimeout, cts.Token)
                                match RelayDevices.decode (ReadOnlyMemory bytes) with
                                | Ok devices ->
                                    return
                                        devices |> List.choose (fun device ->
                                            let id = NetIdentity.GetFingerprint device.PublicKey
                                            if id = identity.DeviceId
                                               || (peers.TryFind id |> Option.exists (fun peer -> not peer.RevokedByPeer)) then None
                                            else
                                                Some { DeviceId = id; PublicKey = device.PublicKey; Name = device.Name; Platform = device.Platform
                                                       ViaDeviceId = relay.PeerDeviceId; ViaName = relay.PeerInfo.Value.DeviceName })
                                | Error _ -> return []
                            with
                            | :? RpcException as error when error.Status = RpcStatus.Forbidden -> return []
                            | ex ->
                                log.LogDebug("Relay directory via {Relay} failed: {ErrorType}", relay.PeerDeviceId, ex.GetType().Name)
                                return []
                        })
                    |> Task.WhenAll
            return
                lists |> Array.toList |> List.concat
                |> List.distinctBy (fun device -> device.ViaDeviceId, device.DeviceId)
                |> List.sortBy (fun device -> device.Name, device.ViaName)
        }

    member this.RequestRelayPairingAsync(device: RelayedDevice) : Task<PeerRecord> =
        task {
            ensureStarted ()
            let relay =
                match getSession device.ViaDeviceId with
                | Some s when relayEnabled && supportsDirectCapability relayDirectoryCapability s -> s
                | _ -> raise (PeerUnavailableException "Промежуточное устройство недоступно")
            let key = device.PublicKey
            if key.Length <> Wire.PublicKeySize || NetIdentity.GetFingerprint key <> device.DeviceId then
                invalidArg "device" "Некорректный ключ устройства"
            let! endpoint, room, secret = requestRelay relay "relay.request-pairing" key consentTimeout
            try
                return! this.PairAsync(endpoint, PairingSecret secret, Some key, Some room)
            with :? PairingFailedException as ex when ex.InnerException <> null ->
                return raise (PairingFailedException($"Не удалось открыть сеанс через «{device.ViaName}». Проверьте доступ к временному порту TCP/UDP на промежуточном компьютере", ex))
        }

    /// Pairs with a device that shows a code. The device's key is taken from the handshake
    /// (compare fingerprints on both screens to rule out a man in the middle).
    member this.PairWithCodeAsync(endpoint: IPEndPoint, code: string) : Task<PeerRecord> =
        this.PairAsync(endpoint, PairingCode(code.Replace(" ", "").Replace("-", "")), None, None)

    /// Pairs from a relaydo://pair link (QR code). The device's key is pinned from the link.
    member this.PairWithLinkAsync(link: string) : Task<PeerRecord> =
        task {
            match PairingLink.tryParse link with
            | Error message -> return raise (PairingFailedException message)
            | Ok parsed ->
                ensureStarted ()
                let auth = PairingSecret parsed.Secret
                let pinned = Some parsed.PublicKey
                let mutable result = None
                let mutable lastError: exn | null = null
                let mutable definitive = false
                let mutable remaining = parsed.EndPoints
                while result.IsNone && not definitive && not remaining.IsEmpty do
                    let endpoint = remaining.Head
                    remaining <- remaining.Tail
                    try
                        let! record = this.PairAsync(endpoint, auth, pinned, None)
                        result <- Some record
                    with
                    | :? PairingFailedException as ex when ex.InnerException = null ->
                        lastError <- ex
                        definitive <- true
                    | ex -> lastError <- ex

                if relayEnabled && result.IsNone && not definitive then
                    let mutable relays = relayCandidates relayPairingCapability
                    while result.IsNone && not definitive && not relays.IsEmpty && not cts.IsCancellationRequested do
                        let relay = relays.Head
                        relays <- relays.Tail
                        let name = relay.PeerInfo |> Option.map (fun info -> info.DeviceName) |> Option.defaultValue relay.PeerDeviceId
                        try
                            let! endpoint, room, _ = requestRelay relay "relay.pair" parsed.PublicKey TimeSpan.Zero
                            let! record = this.PairAsync(endpoint, auth, pinned, Some room)
                            result <- Some record
                        with
                        | :? PairingFailedException as ex when ex.InnerException = null ->
                            lastError <- ex
                            definitive <- true
                        | :? RpcException as ex when ex.Status = RpcStatus.Forbidden ->
                            lastError <- PairingFailedException($"На «{name}» нет разрешения на подключение через это устройство", ex)
                        | :? RpcException as ex ->
                            lastError <- PairingFailedException($"«{name}»: {ex.Message}", ex)
                        | ex ->
                            lastError <- PairingFailedException($"Не удалось спариться через «{name}». Проверьте доступ к TCP и UDP на промежуточном устройстве", ex)

                match result, lastError with
                | Some record, _ -> return record
                | None, (:? PairingFailedException as ex) -> return raise ex
                | None, ex -> return raise (PairingFailedException("Не удалось подключиться к устройству", ex))
        }

    member private _.PairAsync(endpoint: IPEndPoint, auth: PeerAuth, pinned: byte[] option, room: RelayRoute option) : Task<PeerRecord> =
        task {
            ensureStarted ()
            let waiter = TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously)
            let! s =
                task {
                    try
                        return! connectOutgoing endpoint auth pinned (Some waiter) room
                    with
                    | :? ConnectionRejectedException as ex ->
                        let message =
                            match ex.Reason with
                            | RejectReasons.BadCode -> "Неверный код"
                            | RejectReasons.NoOffer -> "На устройстве не открыто спаривание или код устарел"
                            | RejectReasons.Self -> "Это то же самое устройство"
                            | _ when ex.Rejection = ConnectionRejection.ServerIdentity -> "Ключ устройства не совпадает с QR-кодом"
                            | _ when ex.Rejection = ConnectionRejection.ApplicationMismatch -> "Другая версия протокола Relaydo"
                            | _ -> ex.Message
                        if ex.Rejection = ConnectionRejection.ServerIdentity && pinned.IsSome then
                            return raise (PairingFailedException(message, ex))
                        else
                            return raise (PairingFailedException message)
                    | :? PairingFailedException as ex -> return raise ex
                    | ex -> return raise (PairingFailedException("Не удалось подключиться к устройству", ex))
                }
            let! token =
                task {
                    try
                        return! waiter.Task.WaitAsync(options.ConnectTimeout + options.ConnectTimeout, cts.Token)
                    with ex ->
                        s.Close()
                        return raise (PairingFailedException("Устройство не подтвердило спаривание", ex))
                }
            do! awaitReady s
            let info = s.PeerInfo |> Option.get
            let previous = peers.TryFind s.PeerDeviceId
            let record =
                { DeviceId = s.PeerDeviceId
                  PublicKey = s.PeerKey
                  Name = info.DeviceName
                  TechnicalName = info.TechnicalName
                  Platform = info.Platform
                  ExtensionGrants = Set.empty
                  PairedAt = DateTimeOffset.Now
                  LastSeen = Some DateTimeOffset.Now
                  EndPoints = previous |> Option.map (fun p -> p.EndPoints) |> Option.defaultValue []
                  Permissions = previous |> Option.map (fun p -> p.Permissions &&& ~~~(Permission.desktop ||| Permission.always)) |> Option.defaultValue Permission.defaults
                  RevokedByPeer = false }
            registerPeer s (fun () ->
                peers.Save(record, token)
                rememberPeer s info
                lock gate (fun () -> backoff.Remove record.DeviceId |> ignore)
                log.LogInformation("Paired with {Peer} ({Name})", record.DeviceId, record.Name)
                register s)
            let stored = peers.TryFind record.DeviceId |> Option.defaultValue record
            fire pairingCompleted stored
            return stored
        }

    /// Forgets a paired device here and asks it to forget this device too.
    member _.UnpairAsync(deviceId: string) : Task =
        task {
            let session = lock gate (fun () -> match sessions.TryGetValue deviceId with | true, s -> Some s | _ -> None)
            peers.Remove deviceId
            lock gate (fun () -> backoff.Remove deviceId |> ignore)
            match session with
            | Some s ->
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 2.0)
                try
                    do! s.Send(Unpaired "removed").WaitAsync(deadline.Token)
                    // Send completes when queued. The peer closes the session after applying Unpaired.
                    do! s.Ended.WaitAsync(deadline.Token)
                with ex -> log.LogDebug(ex, "Unpair notice to {Peer} did not finish", deviceId)
                s.Close()
            | None -> ()
            changed ()
        }

    member _.SetPermissions(deviceId: string, permissions: Permission) =
        peers.Update(deviceId, fun r -> { r with Permissions = Permission.normalize permissions }) |> ignore

    /// Remembers an address for a paired device (typed by the user) and retries it now.
    member _.AddEndPoint(deviceId: string, endpoint: IPEndPoint) =
        peers.Update(deviceId, fun r -> PeerRecord.rememberEndPoints [ endpoint ] { r with RevokedByPeer = false }) |> ignore
        lock gate (fun () -> backoff.Remove deviceId |> ignore)
        wake.Release() |> ignore

    /// Pauses LAN discovery on mobile. Without a user-requested background session
    /// the node also stops scheduling outgoing retries. Active streams and transfers
    /// remain connected until their owners close them or the OS suspends networking.
    member _.SetBackgroundMode(background: bool, keepConnected: bool) =
        let next =
            if not background then ActivityMode.Foreground
            elif keepConnected then ActivityMode.Connected
            else ActivityMode.Standby
        let changedMode =
            lock gate (fun () ->
                if disposed <> 0 || activity = next then false
                else
                    let wasVisible = activity = ActivityMode.Foreground
                    activity <- next
                    if wasVisible then stopDiscovery ()
                    if next = ActivityMode.Foreground then
                        backoff.Clear()
                        if started && options.EnableDiscovery then startDiscovery ()
                    true)
        if changedMode then
            wake.Release() |> ignore
            changed ()

    /// Retries every offline paired device now.
    member _.ReconnectNow() =
        lock gate (fun () -> backoff.Clear())
        wake.Release() |> ignore

    /// Registers a method peers can call. <paramref name="permission"/> is checked against the caller's record
    /// (Permission.None: any paired device).
    member _.RegisterRpc(methodName: string, permission: Permission, handler: RpcHandler) =
        handlers[methodName] <- struct (permission, handler)

    /// Runs on the network thread for ready, paired sessions. The buffer belongs to
    /// NetSync. Copy any bytes needed after the synchronous callback returns.
    member internal _.RegisterMemoryChannel(channel: byte, handler: Session -> ReadOnlyMemory<byte> -> unit) =
        if channel = Channels.Control then invalidArg (nameof channel) "The control channel belongs to the node"
        channelHandlers[channel] <- handler

    /// As above, but with an owned array that can outlive the network callback.
    member internal this.RegisterChannel(channel: byte, handler: Session -> byte[] -> unit) =
        this.RegisterMemoryChannel(channel, fun session data -> handler session (data.ToArray()))

    /// Adds a feature flag to the Info this device sends ("chat/1", "files/1").
    member _.AddCapability(capability: string) = capabilities[capability] <- ()

    member _.Options = options

    member this.CallAsync(deviceId: string, methodName: string, payload: byte[], ?timeout: TimeSpan) : Task<byte[]> =
        match this.TryGetSession deviceId with
        | Some s -> s.CallAsync(methodName, payload, defaultArg timeout options.RpcTimeout, cts.Token)
        | None -> Task.FromException<byte[]>(PeerUnavailableException "Устройство не в сети")

    /// Application-level round trip over the control channel.
    member this.PingAsync(deviceId: string) : Task<TimeSpan> =
        task {
            let sw = Stopwatch.StartNew()
            let! _ = this.CallAsync(deviceId, "sys.ping", BitConverter.GetBytes(sw.ElapsedTicks))
            return sw.Elapsed
        }

    member _.DisposeAsync() : ValueTask =
        ValueTask(
            task {
                if Interlocked.Exchange(&disposed, 1) = 0 then
                    NetworkChange.remove_NetworkAddressChanged networkChangedHandler
                    cts.Cancel()
                    lock gate stopDiscovery
                    let all = lock gate (fun () -> List.ofSeq inbound.Values @ List.ofSeq sessions.Values)
                    for s in all do
                        s.Close()
                    for KeyValue(_, client) in clients.ToArray() do
                        client.Dispose()
                    clients.Clear()
                    match server with
                    | null -> ()
                    | s ->
                        do! s.StopAsync()
                        s.Dispose()
                    cts.Dispose()
            }
        )

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()
