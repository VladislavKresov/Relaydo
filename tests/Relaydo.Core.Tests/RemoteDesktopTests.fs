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
