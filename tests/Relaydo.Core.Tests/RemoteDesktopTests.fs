module Relaydo.Core.Tests.RemoteDesktopTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

let private timeout = TimeSpan.FromSeconds 8.
let private grant (host: TestNode) (viewer: TestNode) =
    host.Node.SetPermissions(viewer.Id, Permission.defaults ||| Permission.RemoteView)

[<Theory>]
[<InlineData(false, false)>]
[<InlineData(true, false)>]
[<InlineData(false, true)>]
let ``screen requests require a grant and fresh consent, with loss fallback`` (viaRelay: bool, drop: bool) =
    task {
        use hostDir = new TestDirectory()
        use viewerDir = new TestDirectory()
        use relayDir = new TestDirectory()
        use host = new TestNode(hostDir.Path, "Host")
        use viewer = new TestNode(viewerDir.Path, "Viewer")
        use relay = new TestNode(relayDir.Path, "Relay")
        let sharing = RemoteDesktopService(host.Node)
        let viewing = RemoteDesktopService(viewer.Node)
        let invitation = TaskCompletionSource<ScreenShare>(TaskCreationOptions.RunContinuationsAsynchronously)
        let sample = Array.zeroCreate<byte> 98304
        Random(931).NextBytes sample
        let mutable captures = 0
        sharing.EnableSharing((fun request -> invitation.SetResult request), (fun () ->
            Interlocked.Increment(&captures) |> ignore
            sample))
        if drop then viewer.Node.RegisterChannel(Channels.Frames, fun _ _ -> ())
        do! host.StartAsync()
        do! viewer.StartAsync()
        if viaRelay then
            do! relay.StartAsync()
            let! _ = pairByCode relay host
            let! _ = pairByCode relay viewer
            relay.Node.SetPermissions(viewer.Id, Permission.defaults ||| Permission.Relay)
            grant host relay
            let link = (host.Node.OpenPairingOffer()).Link |> PairingLink.tryParse |> Result.defaultWith failwith
            let! _ = viewer.Node.PairWithLinkAsync(PairingLink.toUri { link with EndPoints = [relay.EndPoint] })
            Assert.True((viewer.Node.TryGetSession host.Id).Value.IsRelayed)
        else
            let! _ = pairByCode host viewer
            ()
        Assert.True(viewing.CanView host.Id)
        Assert.False(sharing.CanView viewer.Id)
        use cancel = new CancellationTokenSource(timeout)
        let mutable count = 0
        let mutable usedTcp = false
        let display (bytes: byte[]) tcp =
            Assert.True(bytes.AsSpan().SequenceEqual(sample))
            usedTcp <- tcp
            count <- count + 1
            if count = 3 then cancel.Cancel()
            Task.CompletedTask
        let watch () = viewing.WatchAsync(host.Id, display, cancel.Token)
        let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> watch () :> Task)
        Assert.False(invitation.Task.IsCompleted)
        grant host viewer
        let running = watch ()
        let! share = invitation.Task.WaitAsync(timeout)
        Assert.Equal(viewer.Id, share.DeviceId)
        Assert.Equal(viaRelay, share.Relayed)
        Assert.Equal(0, captures)
        Assert.True(share.Approve())
        do! running.WaitAsync(timeout)
        do! share.Ended.WaitAsync(timeout)
        Assert.Equal(3, count)
        if drop then Assert.True(usedTcp)
        Assert.Equal((if usedTcp then 4 else 3), captures)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () ->
            viewer.Node.CallAsync(host.Id, "desktop.v1.next", Array.append (share.Id.ToByteArray()) (Array.zeroCreate 17)) :> Task)
        do! sharing.StopAsync()
        do! viewing.StopAsync()
    }

[<Fact>]
let ``decline, pending cancellation, wrong peer, and revocation during capture never disclose pixels`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use host = new TestNode(dirA.Path, "Host")
        use viewer = new TestNode(dirB.Path, "Viewer")
        use other = new TestNode(dirC.Path, "Other")
        let sharing = RemoteDesktopService(host.Node)
        let viewing = RemoteDesktopService(viewer.Node)
        let requests = System.Threading.Channels.Channel.CreateUnbounded<ScreenShare>()
        let captureStarted = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        use release = new ManualResetEventSlim(false)
        sharing.EnableSharing((fun share -> requests.Writer.TryWrite share |> ignore), (fun () ->
            captureStarted.SetResult()
            if not (release.Wait(timeout)) then failwith "Timed out waiting for revocation"
            [| 1uy |]))
        do! host.StartAsync()
        do! viewer.StartAsync()
        do! other.StartAsync()
        let! _ = pairByCode host viewer
        let! _ = pairByCode host other
        grant host viewer
        grant host other
        let watch () = viewing.WatchAsync(host.Id, (fun _ _ -> failwith "Unexpected frame"), CancellationToken.None)
        let request () = requests.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        let refused = watch ()
        let! first = request ()
        first.Stop()
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> refused :> Task)
        Assert.False(captureStarted.Task.IsCompleted)

        let cancelled = watch ()
        let! second = request ()
        viewing.EndViewing()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> cancelled :> Task)
        do! second.Ended.WaitAsync(timeout)
        Assert.False(second.Approve())
        Assert.False(captureStarted.Task.IsCompleted)

        let active = watch ()
        let! third = request ()
        let payload = Array.append (third.Id.ToByteArray()) (Array.zeroCreate 17)
        payload[32] <- 1uy
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> viewer.Node.CallAsync(host.Id, "desktop.v1.next", payload) :> Task)
        Assert.False(captureStarted.Task.IsCompleted)
        Assert.True(third.Approve())
        do! captureStarted.Task.WaitAsync(timeout)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> other.Node.CallAsync(host.Id, "desktop.v1.next", payload) :> Task)
        let! _ = other.Node.CallAsync(host.Id, "desktop.v1.stop", third.Id.ToByteArray())
        Assert.False(third.Ended.IsCompleted)
        host.Node.SetPermissions(viewer.Id, Permission.defaults)
        do! third.Ended.WaitAsync(timeout)
        release.Set()
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> active.WaitAsync(timeout) :> Task)
        do! sharing.StopAsync()
        do! viewing.StopAsync()
    }

[<Fact>]
let ``connection loss terminates consent before another session can use it`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use host = new TestNode(dirA.Path, "Host")
        use viewer = new TestNode(dirB.Path, "Viewer")
        let sharing = RemoteDesktopService(host.Node)
        let approval = TaskCompletionSource<ScreenShare>(TaskCreationOptions.RunContinuationsAsynchronously)
        sharing.EnableSharing((fun share -> approval.SetResult share), fun () -> failwith "unexpected capture")
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        grant host viewer
        let call = viewer.Node.CallAsync(host.Id, "desktop.v1.start", Guid.NewGuid().ToByteArray(), timeout = timeout)
        let! share = approval.Task.WaitAsync(timeout)
        Assert.True(share.Approve())
        let! _ = call
        share.Session.Close()
        do! share.Ended.WaitAsync(timeout)
        do! sharing.StopAsync()
    }

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``control needs both grants and local consent, stops and releases on revocation`` (viaRelay: bool) =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use host = new TestNode(dirA.Path, "Host")
        use viewer = new TestNode(dirB.Path, "Viewer")
        use relay = new TestNode(dirC.Path, "Relay")
        let sharing = RemoteDesktopService(host.Node)
        let viewing = RemoteDesktopService(viewer.Node)
        let invites = System.Threading.Channels.Channel.CreateUnbounded<ScreenShare>()
        let mutable captures = 0
        sharing.EnableControl((fun share -> invites.Writer.TryWrite share |> ignore),
            (fun () -> [|byte (Interlocked.Increment(&captures))|]))
        do! host.StartAsync()
        do! viewer.StartAsync()
        if viaRelay then
            do! relay.StartAsync()
            let! _ = pairByCode relay host
            let! _ = pairByCode relay viewer
            relay.Node.SetPermissions(viewer.Id, Permission.defaults ||| Permission.Relay)
            let link = (host.Node.OpenPairingOffer()).Link |> PairingLink.tryParse |> Result.defaultWith failwith
            let! _ = viewer.Node.PairWithLinkAsync(PairingLink.toUri { link with EndPoints = [relay.EndPoint] })
            ()
        else
            let! _ = pairByCode host viewer
            ()
        let original = (host.Node.TryGetSession viewer.Id).Value
        viewer.Rename "Игровой ПК"
        do! waitUntil "name" timeout (fun () -> (host.Node.Peers.TryFind viewer.Id).Value.Name = "Игровой ПК")
        Assert.Same(original, (host.Node.TryGetSession viewer.Id).Value)
        Assert.Equal("Viewer", (host.Node.Peers.TryFind viewer.Id).Value.TechnicalName)
        let frames = ResizeArray<byte>()
        let events = Collections.Concurrent.ConcurrentQueue<DesktopInput>()
        let released = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let adapter =
            { new IDesktopInput with
                member _.Apply e = events.Enqueue e
                member _.Dispose() = released.TrySetResult() |> ignore }
        use cancel = new CancellationTokenSource(timeout)
        let item kind value = { Kind = kind; X = 100us; Y = 200us; Value = value }
        let ready (controller: DesktopController) =
            controller.Send(item InputKind.Down 1)
            controller.Send(item InputKind.Up 1)
            controller.Send(item InputKind.KeyDown 65)
        let watch () =
            viewing.ConnectAsync(host.Id,true,ready,(fun f ->
                lock frames (fun () -> frames.Add(f.Bytes[0]))
                Task.CompletedTask),cancel.Token)
        grant host viewer
        let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> watch () :> Task)
        Assert.Equal(0, captures)
        host.Node.SetPermissions(viewer.Id, Permission.RemoteView ||| Permission.RemoteControl)
        let running = watch ()
        let! request = invites.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        Assert.True(request.Control)
        Assert.False(request.Approve())
        let raw = Array.append (request.Id.ToByteArray()) [|2uy;0uy;0uy;0uy;0uy;1uy;0uy|]
        let forged () = viewer.Node.CallAsync(host.Id, "desktop.v2.input", raw) :> Task
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> forged ())
        Assert.Empty events
        Assert.True(request.ApproveControl(adapter))
        do! waitUntil "frames and inputs" timeout (fun () -> events.Count = 3 && lock frames (fun () -> frames.Count >= 5))
        Assert.Equal<InputKind list>([InputKind.Down;InputKind.Up;InputKind.KeyDown], events |> Seq.map _.Kind |> Seq.toList)
        grant host viewer
        do! released.Task.WaitAsync(timeout)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> running.WaitAsync(timeout) :> Task)
        Assert.True(request.Ended.IsCompleted)
        Assert.Equal<byte list>([1uy..5uy], frames |> Seq.take 5 |> Seq.toList)
        host.Node.SetPermissions(viewer.Id, Permission.RemoteView ||| Permission.RemoteControl)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> forged ())
        Assert.Equal(3,events.Count)
        do! sharing.StopAsync()
        do! viewing.StopAsync()
    }

[<Fact>]
let ``decoder rejection falls back to JPEG without renewing consent`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use host = new TestNode(dirA.Path,"Host")
        use viewer = new TestNode(dirB.Path,"Viewer")
        let sharing, viewing = RemoteDesktopService(host.Node), RemoteDesktopService(viewer.Node)
        let mutable attempts = 0
        let mutable approvals = 0
        let closed = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        sharing.SetEncoder(fun () ->
            { new IDesktopEncoder with
                member _.Width = 640
                member _.Height = 480
                member _.Capture() = [|1uy|]
                member _.Dispose() = closed.TrySetResult() |> ignore })
        viewing.SetDecoder(fun _ _ ->
            attempts <- attempts + 1
            invalidOp "unsupported")
        sharing.EnableSharing((fun s -> approvals <- approvals+1; s.Approve() |> ignore), fun () -> [|99uy|])
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        grant host viewer
        use cancel = new CancellationTokenSource(timeout)
        let display (f: DesktopFrame) =
            Assert.False(f.Video)
            Assert.Equal(99uy,f.Bytes[0])
            cancel.Cancel()
            Task.CompletedTask
        do! viewing.ConnectAsync(host.Id,false,(fun _ -> failwith "control"),display,cancel.Token)
        do! closed.Task.WaitAsync(timeout)
        Assert.Equal(1,attempts)
        Assert.Equal(1,approvals)
        do! sharing.StopAsync()
        do! viewing.StopAsync()
    }

[<Fact>]
let ``view only approval cannot become control despite both permissions`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use host = new TestNode(dirA.Path,"Host")
        use viewer = new TestNode(dirB.Path,"Viewer")
        let sharing = RemoteDesktopService(host.Node)
        sharing.EnableControl((fun s -> Assert.False(s.Control); s.Approve() |> ignore), fun () -> [|1uy|])
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        host.Node.SetPermissions(viewer.Id, Permission.RemoteView ||| Permission.RemoteControl)
        let id = Guid.NewGuid().ToByteArray()
        let! _ = viewer.Node.CallAsync(host.Id, "desktop.v1.start", id)
        let call payload = viewer.Node.CallAsync(host.Id,"desktop.v2.input",Array.append id payload) :> Task
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> call [|2uy;0uy;0uy;0uy;0uy;1uy;0uy|])
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> call [|255uy|])
        let! _ = viewer.Node.CallAsync(host.Id, "desktop.v1.stop",id)
        do! sharing.StopAsync()
    }
