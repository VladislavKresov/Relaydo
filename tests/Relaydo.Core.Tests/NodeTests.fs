module Relaydo.Core.Tests.NodeTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading.Tasks
open Microsoft.Extensions.Logging.Abstractions
open Xunit
open NetSync.Transports.Simulation
open Relaydo.Core
open Relaydo.Platform
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

[<Fact>]
let ``pairing by code stores both sides and opens a session`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let! record = pairByCode a b

        Assert.Equal(a.Id, record.DeviceId)
        Assert.Equal("A", record.Name)
        Assert.Contains(b.Id, a.Node.Peers.All |> List.map (fun p -> p.DeviceId))
        Assert.Equal(Permission.defaults, (a.Node.Peers.TryFind b.Id).Value.Permissions)
        Assert.True(a.Node.CurrentOffer.IsNone, "an offer is single-use")
        let! rtt = b.Node.PingAsync a.Id
        Assert.True(rtt < TimeSpan.FromSeconds 2.0)
    }

[<Fact>]
let ``rename refreshes a live pairing offer without changing its code or identity`` () =
    task {
        use dir = new TestDirectory()
        use! host = started (new TestNode(dir.Path,"SYS"))
        let previous = host.Node.OpenPairingOffer()
        host.Rename "Студия"
        let current = host.Node.CurrentOffer.Value
        let parse uri = PairingLink.tryParse uri |> Result.defaultWith failwith
        let after = parse current.Link
        Assert.Equal(previous.Code, current.Code)
        Assert.Equal("Студия",after.DeviceName)
        Assert.Equal<PairingLink>({ parse previous.Link with DeviceName = "Студия" }, after)
    }

[<Fact>]
let ``pairing by QR link pins the key`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let offer = a.Node.OpenPairingOffer()
        let! record = b.Node.PairWithLinkAsync offer.Link
        Assert.Equal(a.Id, record.DeviceId)
        do! waitUntil "A knows B" (TimeSpan.FromSeconds 5.0) (fun () -> (a.Node.Peers.TryFind b.Id).IsSome)
    }

[<Fact>]
let ``a link with another device's key is refused`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let offer = a.Node.OpenPairingOffer()
        let parsed =
            match PairingLink.tryParse offer.Link with
            | Ok l -> l
            | Error e -> failwith e
        let forged = PairingLink.toUri { parsed with PublicKey = NetSync.NetIdentity.Generate().PublicKey }
        let! ex = Assert.ThrowsAsync<PairingFailedException>(fun () -> b.Node.PairWithLinkAsync forged :> Task)
        Assert.Contains("Ключ", ex.Message)
        Assert.Empty(b.Node.Peers.All)
    }

[<Fact>]
let ``wrong codes are refused and the offer closes after five`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let offer = a.Node.OpenPairingOffer()
        let wrong = if offer.Code = "000000" then "111111" else "000000"
        let! ex = Assert.ThrowsAsync<PairingFailedException>(fun () -> b.Node.PairWithCodeAsync(a.EndPoint, wrong) :> Task)
        Assert.Equal("Неверный код", ex.Message)
        for _ in 2..5 do
            let! _ = Assert.ThrowsAsync<PairingFailedException>(fun () -> b.Node.PairWithCodeAsync(a.EndPoint, wrong) :> Task)
            ()
        Assert.True(a.Node.CurrentOffer.IsNone, "offer must close after 5 failures")
        // Even the right code no longer works.
        let! closed = Assert.ThrowsAsync<PairingFailedException>(fun () -> b.Node.PairWithCodeAsync(a.EndPoint, offer.Code) :> Task)
        Assert.Contains("не открыто", closed.Message)
        Assert.Empty(a.Node.Peers.All)
        Assert.Empty(b.Node.Peers.All)
    }

[<Fact>]
let ``unpaired devices cannot connect`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let! ex = Assert.ThrowsAsync<PairingFailedException>(fun () -> b.Node.PairWithCodeAsync(a.EndPoint, "123456") :> Task)
        Assert.Contains("не открыто", ex.Message)
    }

[<Fact>]
let ``RPC respects permissions`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let! _ = pairByCode a b
        a.Node.RegisterRpc("test.echo", Permission.None, fun _ payload -> Task.FromResult(Array.rev payload))
        a.Node.RegisterRpc("test.command", Permission.Commands, fun ctx _ -> Task.FromResult(Text.Encoding.UTF8.GetBytes ctx.Peer.Name))
        a.Node.RegisterRpc("test.fail", Permission.None, fun _ _ -> Task.FromException<byte[]>(InvalidOperationException "boom"))

        let! echoed = b.Node.CallAsync(a.Id, "test.echo", [| 1uy; 2uy; 3uy |])
        Assert.Equal<byte[]>([| 3uy; 2uy; 1uy |], echoed)

        let! forbidden = Assert.ThrowsAsync<RpcException>(fun () -> b.Node.CallAsync(a.Id, "test.command", [||]) :> Task)
        Assert.Equal(RpcStatus.Forbidden, forbidden.Status)

        a.Node.SetPermissions(b.Id, Permission.defaults ||| Permission.Commands)
        let! allowed = b.Node.CallAsync(a.Id, "test.command", [||])
        Assert.Equal("B", Text.Encoding.UTF8.GetString allowed)

        let! unknown = Assert.ThrowsAsync<RpcException>(fun () -> b.Node.CallAsync(a.Id, "nope", [||]) :> Task)
        Assert.Equal(RpcStatus.UnknownMethod, unknown.Status)

        let! failed = Assert.ThrowsAsync<RpcException>(fun () -> b.Node.CallAsync(a.Id, "test.fail", [||]) :> Task)
        Assert.Equal(RpcStatus.Failed, failed.Status)
        Assert.Equal("boom", failed.Message)
    }

[<Fact>]
let ``a restarted device reconnects by itself`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! b = started (new TestNode(dirB.Path, "B"))
        let a1 = new TestNode(dirA.Path, "A")
        do! a1.StartAsync()
        let! _ = pairByCode a1 b
        do! (a1 :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "B sees A offline" (TimeSpan.FromSeconds 10.0) (fun () -> b.Node.Status a1.Id <> Online)

        // Same device, new process, new port: A knows B's address and dials it.
        use! a2 = started (new TestNode(dirA.Path, "A"))
        Assert.Equal(a1.Id, a2.Id)
        do! waitUntil "reconnected" (TimeSpan.FromSeconds 10.0) (fun () ->
            a2.Node.Status b.Id = Online && b.Node.Status a2.Id = Online)
        let! _ = a2.Node.PingAsync b.Id
        ()
    }

[<Fact>]
let ``simultaneous dials end with one shared session`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let a1 = new TestNode(dirA.Path, "A")
        let b1 = new TestNode(dirB.Path, "B")
        do! a1.StartAsync()
        do! b1.StartAsync()
        let! _ = pairByCode a1 b1
        do! (a1 :> IAsyncDisposable).DisposeAsync()
        do! (b1 :> IAsyncDisposable).DisposeAsync()

        // Use the listeners' actual ports and release both scheduled dials together.
        use a = new TestNode(dirA.Path, "A")
        use b = new TestNode(dirB.Path, "B")
        let clearAddresses (node: TestNode) peer =
            node.Node.Peers.Update(peer, fun p -> { p with EndPoints = [] }) |> ignore
        clearAddresses a b.Id
        clearAddresses b a.Id
        do! a.StartAsync()
        do! b.StartAsync()
        let dialA = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let dialB = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let holdDial (node: TestNode) peer (scheduled: TaskCompletionSource) =
            node.Node.StateChanged.Subscribe(fun () ->
                if node.Node.Status peer = Connecting && scheduled.TrySetResult() then
                    release.Task.Wait(TimeSpan.FromSeconds 5.0) |> ignore)
        use _holdA = holdDial a b.Id dialA
        use _holdB = holdDial b a.Id dialB
        let addA = Task.Run(fun () -> a.Node.AddEndPoint(b.Id, b.EndPoint))
        let addB = Task.Run(fun () -> b.Node.AddEndPoint(a.Id, a.EndPoint))
        try
            do! Task.WhenAll(dialA.Task, dialB.Task).WaitAsync(TimeSpan.FromSeconds 5.0)
        finally
            release.TrySetResult() |> ignore
        do! Task.WhenAll(addA, addB)

        let directionA, directionB = if String.CompareOrdinal(a.Id, b.Id) < 0 then Outbound, Inbound else Inbound, Outbound
        do! waitUntil "both nodes kept the preferred connection" (TimeSpan.FromSeconds 10.0) (fun () ->
            match a.Node.TryGetSession b.Id, b.Node.TryGetSession a.Id with
            | Some sa, Some sb -> sa.Direction = directionA && sb.Direction = directionB
            | _ -> false)
        Assert.Single(a.Node.Sessions) |> ignore
        Assert.Single(b.Node.Sessions) |> ignore
        let! _ = a.Node.PingAsync b.Id
        let! _ = b.Node.PingAsync a.Id
        ()
    }

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``unpairing removes the device on both sides`` (removeFromDialer: bool) =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let sim () = NetworkSimulation(LatencyMs = 30)
        use! a = started (new TestNode(dirA.Path, "A", simulation = sim ()))
        use! b = started (new TestNode(dirB.Path, "B", simulation = sim ()))
        let! _ = if removeFromDialer then pairByCode b a else pairByCode a b
        do! a.Node.UnpairAsync b.Id
        Assert.True((a.Node.Peers.TryFind b.Id).IsNone)
        do! waitUntil "B forgot A" (TimeSpan.FromSeconds 5.0) (fun () -> (b.Node.Peers.TryFind a.Id).IsNone)
        do! waitUntil "both sides closed the session" (TimeSpan.FromSeconds 5.0) (fun () ->
            a.Node.Sessions.IsEmpty && b.Node.Sessions.IsEmpty)
    }

[<Fact>]
let ``a device that forgot us is marked revoked`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! b = started (new TestNode(dirB.Path, "B"))
        let a1 = new TestNode(dirA.Path, "A")
        do! a1.StartAsync()
        let! _ = pairByCode a1 b
        do! (a1 :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "B sees A offline" (TimeSpan.FromSeconds 10.0) (fun () -> b.Node.Status a1.Id <> Online)
        // B drops A without telling it (e.g. reinstalled, or removed while A was away).
        b.Node.Peers.Remove a1.Id

        use! a2 = started (new TestNode(dirA.Path, "A"))
        do! waitUntil "A sees the revocation" (TimeSpan.FromSeconds 10.0) (fun () -> a2.Node.Status b.Id = Revoked)
    }

[<Fact>]
let ``reconnect does not start while pairing is saving the peer`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let saving = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let reconnected = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        use _watch = b.Node.StateChanged.Subscribe(fun () ->
            if b.Node.Status a.Id = Connecting then reconnected.TrySetResult() |> ignore)
        use _pause = b.Node.Peers.Changed.Subscribe(fun () ->
            match b.Node.Peers.TryFind a.Id with
            | Some peer when not peer.EndPoints.IsEmpty && saving.TrySetResult() ->
                b.Node.ReconnectNow()
                release.Task.Wait(TimeSpan.FromSeconds 5.0) |> ignore
            | _ -> ())
        let pairing = pairByCode a b
        let! attempted =
            task {
                try
                    do! saving.Task.WaitAsync(TimeSpan.FromSeconds 5.0)
                    let! result = Task.WhenAny(reconnected.Task, Task.Delay 750)
                    return obj.ReferenceEquals(result, reconnected.Task)
                finally
                    release.TrySetResult() |> ignore
            }
        let! _ = pairing
        Assert.False(attempted, "the maintenance loop started a second connection during pairing")
        let! _ = b.Node.PingAsync a.Id
        ()
    }

[<Fact>]
let ``pairing and RPC work over a lossy, slow network`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let sim () = NetworkSimulation(LatencyMs = 40, JitterMs = 10, LossRate = 0.05, Seed = 7)
        use! a = started (new TestNode(dirA.Path, "A", simulation = sim ()))
        use! b = started (new TestNode(dirB.Path, "B", simulation = sim ()))
        let! _ = pairByCode a b
        for i in 1..20 do
            let! r = b.Node.CallAsync(a.Id, "sys.ping", [| byte i |])
            Assert.Equal<byte[]>([| byte i |], r)
    }

[<Fact>]
let ``peer endpoints are remembered for later`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let! _ = pairByCode a b
        let bOnA = (a.Node.Peers.TryFind b.Id).Value
        Assert.Contains(b.EndPoint, bOnA.EndPoints)
        let aOnB = (b.Node.Peers.TryFind a.Id).Value
        Assert.Contains(a.EndPoint, aOnB.EndPoints)
        Assert.True(aOnB.LastSeen.IsSome)
    }

/// Real UDP broadcast on this machine's interfaces. Opt-in (RELAYDO_TEST_LAN=1): CI runners and
/// machines without a LAN interface may not deliver broadcasts.
[<Fact>]
let ``devices find each other by LAN broadcast and reconnect from it`` () =
    task {
        if Environment.GetEnvironmentVariable "RELAYDO_TEST_LAN" = "1" then
            use dirA = new TestDirectory()
            use dirB = new TestDirectory()
            let discoveryPort = freePort ()
            let make dir name =
                let store = FileKeyStore(Path.Combine(dir, "keys"))
                let identity = DeviceIdentity.LoadOrCreate store
                let peers = PeerStore(Path.Combine(dir, "peers.json"), store)
                let options =
                    NodeOptions(
                        ListenPort = 0,
                        DiscoveryPort = discoveryPort,
                        DiscoveryInterval = TimeSpan.FromMilliseconds 300.0,
                        ReconnectInterval = TimeSpan.FromMilliseconds 200.0,
                        ConnectTimeout = TimeSpan.FromSeconds 3.0
                    )
                new Node(identity, (fun () -> name), "Test", peers, NullLoggerFactory.Instance, options)
            use a = make dirA.Path "LAN-A"
            use b = make dirB.Path "LAN-B"
            do! a.StartAsync()
            do! b.StartAsync()
            do! waitUntil "B hears A" (TimeSpan.FromSeconds 10.0) (fun () -> b.Discovered |> List.exists (fun d -> d.DeviceId = a.DeviceId))
            let offer = a.OpenPairingOffer()
            do! waitUntil "B sees A's open offer" (TimeSpan.FromSeconds 5.0) (fun () ->
                b.Discovered |> List.exists (fun d -> d.DeviceId = a.DeviceId && d.PairingOpen))
            let found = b.Discovered |> List.find (fun d -> d.DeviceId = a.DeviceId)
            let! _ = b.PairWithCodeAsync(found.EndPoint, offer.Code)
            do! waitUntil "online" (TimeSpan.FromSeconds 5.0) (fun () -> a.Status b.DeviceId = Online)
            // Forget all stored endpoints on both sides: only discovery can bring them back.
            a.Peers.Update(b.DeviceId, fun r -> { r with EndPoints = [] }) |> ignore
            b.Peers.Update(a.DeviceId, fun r -> { r with EndPoints = [] }) |> ignore
            let s = (b.TryGetSession a.DeviceId).Value
            s.Close()
            do! waitUntil "reconnected via discovery" (TimeSpan.FromSeconds 10.0) (fun () ->
                a.Status b.DeviceId = Online && b.Status a.DeviceId = Online)
    }

[<Fact>]
let ``paired devices use an authorized single relay when there is no direct endpoint`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        use! c = started (new TestNode(dirC.Path, "C"))
        let! _ = pairByCode b a
        let! _ = pairByCode b c
        let token = System.Security.Cryptography.RandomNumberGenerator.GetBytes Wire.SecretSize
        let savePeer (local: TestNode) (remote: TestNode) =
            local.Node.Peers.Save(
                { DeviceId = remote.Id
                  PublicKey = remote.Node.Identity.PublicKey
                  Name = remote.Id
                  Platform = "Test"
                  ExtensionGrants = Set.empty
                  PairedAt = DateTimeOffset.UtcNow
                  TechnicalName = "Test"
                  LastSeen = None
                  EndPoints = []
                  Permissions = Permission.defaults
                  RevokedByPeer = false }, token)
        savePeer a c
        savePeer c a
        let relaySession = (a.Node.TryGetSession b.Id).Value
        let! denied =
            Assert.ThrowsAsync<RpcException>(fun () ->
                relaySession.CallAsync("relay.open", c.Node.Identity.PublicKey, TimeSpan.FromSeconds 3., Threading.CancellationToken.None)
                :> Task)
        Assert.Equal(RpcStatus.Forbidden, denied.Status)

        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.Relay)
        a.Node.ReconnectNow()
        do! waitUntil "relayed session" (TimeSpan.FromSeconds 15.) (fun () ->
            a.Node.TryGetSession c.Id |> Option.exists (fun session -> session.IsRelayed && not session.IsClosed))
        let payload = [| 1uy; 2uy; 3uy |]
        let! reply = a.Node.CallAsync(c.Id, "sys.ping", payload)
        Assert.Equal<byte>(payload, reply)
        let! reverseReply = c.Node.CallAsync(a.Id, "sys.ping", payload)
        Assert.Equal<byte>(payload, reverseReply)
        let bulkReceived = TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously)
        c.Node.RegisterChannel(Channels.Bulk, fun session data ->
            if session.PeerDeviceId = a.Id then bulkReceived.TrySetResult data |> ignore)
        let bulk = Array.init 32768 (fun i -> byte (i % 251))
        do! (a.Node.TryGetSession c.Id).Value.SendOn(Channels.Bulk, bulk)
        let! received = bulkReceived.Task.WaitAsync(TimeSpan.FromSeconds 5.)
        Assert.Equal<byte>(bulk, received)
        Assert.Empty((a.Node.Peers.TryFind c.Id).Value.EndPoints)

        b.Node.SetPermissions(a.Id, Permission.defaults)
        do! waitUntil "tunnel closes when permission is revoked" (TimeSpan.FromSeconds 10.) (fun () ->
            a.Node.TryGetSession(c.Id).IsNone && c.Node.TryGetSession(a.Id).IsNone)
        Assert.Equal(Online, a.Node.Status b.Id)
        Assert.Equal(Online, c.Node.Status b.Id)
    }

[<Fact>]
let ``unpaired devices pair by link through a permitted relay`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        use! c = started (new TestNode(dirC.Path, "C"))
        let! _ = pairByCode b a
        let! _ = pairByCode b c

        // B answers at the only address in the link. A must reject its key and use a relay.
        let makeLink (offer: PairingOffer) =
            let link =
                match PairingLink.tryParse offer.Link with
                | Ok link -> link
                | Error error -> failwith error
            { link with EndPoints = [ b.EndPoint ] }

        let first = makeLink (c.Node.OpenPairingOffer())
        let pair link = a.Node.PairWithLinkAsync(PairingLink.toUri link)
        let! denied = Assert.ThrowsAsync<PairingFailedException>(fun () -> pair first :> Task)
        Assert.Contains("нет разрешения", denied.Message)
        Assert.True(c.Node.CurrentOffer.IsSome)
        Assert.True(a.Node.Peers.TryFind(c.Id).IsNone)
        Assert.True(c.Node.Peers.TryFind(a.Id).IsNone)

        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.Relay)
        c.Node.ClosePairingOffer()
        let! expired = Assert.ThrowsAsync<PairingFailedException>(fun () -> pair first :> Task)
        Assert.Contains("не открыто спаривание", expired.Message)

        let valid = makeLink (c.Node.OpenPairingOffer())
        let wrongSecret = Array.copy valid.Secret
        wrongSecret[0] <- wrongSecret[0] ^^^ 1uy
        let! wrong = Assert.ThrowsAsync<PairingFailedException>(fun () -> pair { valid with Secret = wrongSecret } :> Task)
        Assert.Contains("Неверный код", wrong.Message)
        Assert.True(c.Node.CurrentOffer.IsSome)
        Assert.True(c.Node.Peers.TryFind(a.Id).IsNone)

        let! peer = pair valid
        Assert.Equal(c.Id, peer.DeviceId)
        Assert.True(c.Node.Peers.TryFind(a.Id).IsSome)
        Assert.True((a.Node.TryGetSession c.Id).Value.IsRelayed)
        Assert.True((c.Node.TryGetSession a.Id).Value.IsRelayed)
        Assert.Equal<string option>(Some b.Id, (a.Node.TryGetSession c.Id).Value.RelayDeviceId)
        Assert.Equal<string option>(Some b.Id, (c.Node.TryGetSession a.Id).Value.RelayDeviceId)
        Assert.True((a.Node.TryGetSession b.Id).Value.RelayDeviceId.IsNone)
        Assert.True(c.Node.CurrentOffer.IsNone)
        let payload = [| 10uy; 20uy |]
        let! response = a.Node.CallAsync(c.Id, "sys.ping", payload)
        Assert.Equal<byte>(payload, response)
    }

[<Fact>]
let ``shared devices require publication and pair in either direction with explicit consent`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        use! c = started (new TestNode(dirC.Path, "C"))
        let! _ = pairByCode b a
        let! _ = pairByCode b c

        b.Node.SetPermissions(c.Id, Permission.defaults ||| Permission.ShareViaRelay ||| Permission.Relay)
        let! withoutPermission = a.Node.ListRelayedDevicesAsync()
        Assert.Empty withoutPermission
        let! withoutSharing = c.Node.ListRelayedDevicesAsync()
        Assert.Empty withoutSharing

        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.ShareViaRelay ||| Permission.Relay)
        let! availableToA = a.Node.ListRelayedDevicesAsync()
        let! availableToC = c.Node.ListRelayedDevicesAsync()
        let targetA = Assert.Single availableToA
        let targetC = Assert.Single availableToC
        Assert.Equal(c.Id, targetA.DeviceId)
        Assert.Equal(a.Id, targetC.DeviceId)
        Assert.Equal(b.Id, targetA.ViaDeviceId)
        Assert.Equal(b.Id, targetC.ViaDeviceId)

        b.Node.SetPermissions(c.Id, Permission.defaults ||| Permission.Relay)
        let! unpublished = Assert.ThrowsAsync<RpcException>(fun () -> a.Node.RequestRelayPairingAsync targetA :> Task)
        Assert.Contains("больше не опубликовано", unpublished.Message)
        Assert.Empty c.Node.RelayPairingRequests
        b.Node.SetPermissions(c.Id, Permission.defaults ||| Permission.ShareViaRelay ||| Permission.Relay)

        let declined = a.Node.RequestRelayPairingAsync targetA
        do! waitUntil "request on C" (TimeSpan.FromSeconds 5.) (fun () -> not c.Node.RelayPairingRequests.IsEmpty)
        let requestOnC = Assert.Single c.Node.RelayPairingRequests
        Assert.Equal(a.Id, requestOnC.DeviceId)
        let! simultaneous = Assert.ThrowsAsync<RpcException>(fun () -> c.Node.RequestRelayPairingAsync targetC :> Task)
        Assert.Contains("уже идёт спаривание", simultaneous.Message)
        Assert.Empty a.Node.RelayPairingRequests
        Assert.True(c.Node.ReplyToRelayPairing(requestOnC.Id, false))
        let! error = Assert.ThrowsAsync<RpcException>(fun () -> declined :> Task)
        Assert.Contains("отклонило запрос", error.Message)
        Assert.True(a.Node.Peers.TryFind(c.Id).IsNone)
        Assert.True(c.Node.Peers.TryFind(a.Id).IsNone)

        let accepted = c.Node.RequestRelayPairingAsync targetC
        do! waitUntil "request on A" (TimeSpan.FromSeconds 5.) (fun () -> not a.Node.RelayPairingRequests.IsEmpty)
        let requestOnA = Assert.Single a.Node.RelayPairingRequests
        Assert.Equal(c.Id, requestOnA.DeviceId)
        Assert.True(a.Node.ReplyToRelayPairing(requestOnA.Id, true))
        let! paired = accepted
        Assert.Equal(a.Id, paired.DeviceId)
        Assert.True(a.Node.Peers.TryFind(c.Id).IsSome)
        Assert.True((a.Node.TryGetSession c.Id).Value.IsRelayed)
        Assert.True((c.Node.TryGetSession a.Id).Value.IsRelayed)
        Assert.Equal<string option>(Some b.Id, (a.Node.TryGetSession c.Id).Value.RelayDeviceId)
        Assert.Equal<string option>(Some b.Id, (c.Node.TryGetSession a.Id).Value.RelayDeviceId)
        Assert.True((a.Node.TryGetSession b.Id).Value.RelayDeviceId.IsNone)
        Assert.Empty a.Node.RelayPairingRequests
        let! afterPairing = c.Node.ListRelayedDevicesAsync()
        Assert.Empty afterPairing
        let! reply = a.Node.CallAsync(c.Id, "sys.ping", [| 7uy |])
        Assert.Equal<byte>([| 7uy |], reply)
    }

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``mobile standby keeps sessions but waits to retry until enabled or visible`` (resume: bool) =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = started (new TestNode(dirA.Path, "A"))
        use! b = started (new TestNode(dirB.Path, "B"))
        let! _ = pairByCode a b
        let port = a.Node.ListenPort
        b.Node.SetBackgroundMode(true, false)
        b.Node.SetBackgroundMode(true, false)
        let! _ = b.Node.PingAsync a.Id
        do! (a :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "disconnected" (TimeSpan.FromSeconds 5.) (fun () -> b.Node.TryGetSession(a.Id).IsNone)
        // Neither endpoint may initiate a new connection during standby, even
        // when the application is recreated or a network-change event wakes it.
        use! again = Task.FromResult(new TestNode(dirA.Path, "A", port = port))
        again.Node.SetBackgroundMode(true, false)
        do! again.StartAsync()
        b.Node.ReconnectNow()
        do! Task.Delay 700
        Assert.True(b.Node.TryGetSession(a.Id).IsNone)
        b.Node.SetBackgroundMode(not resume, not resume)
        do! waitUntil "resumed" (TimeSpan.FromSeconds 5.) (fun () -> b.Node.Status a.Id = Online)
        let! _ = b.Node.PingAsync a.Id
        return ()
    }
