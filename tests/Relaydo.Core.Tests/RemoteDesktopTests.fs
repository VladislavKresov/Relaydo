module Relaydo.Core.Tests.RemoteDesktopTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

let private idr n = [|0uy;0uy;0uy;1uy;103uy;8uy;0uy;0uy;1uy;104uy;9uy;0uy;0uy;1uy;101uy;n|]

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
let ``input pause waits for active input, releases held keys and ignores input until the last resume`` () =
    task {
        use hostDir = new TestDirectory()
        use viewerDir = new TestDirectory()
        use host = new TestNode(hostDir.Path, "Host")
        use viewer = new TestNode(viewerDir.Path, "Viewer")
        let sharing = RemoteDesktopService(host.Node)
        let events = Collections.Concurrent.ConcurrentQueue<InputKind>()
        let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        use finishKey = new ManualResetEventSlim()
        let input =
            { new IDesktopInput with
                member _.Apply e =
                    events.Enqueue e.Kind
                    if e.Kind = InputKind.KeyDown then
                        entered.TrySetResult() |> ignore
                        if not (finishKey.Wait timeout) then failwith "Timed out waiting to finish key down"
                member _.Dispose() = () }
        sharing.EnableControl((fun invite -> Assert.True(invite.ApproveControl input)), fun () -> [|1uy|])
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        host.Node.SetPermissions(viewer.Id, Permission.RemoteView ||| Permission.RemoteControl)
        let id = Guid.NewGuid().ToByteArray()
        let! _ = viewer.Node.CallAsync(host.Id, "desktop.v2.control", id)
        let send (kind: InputKind) value =
            let payload = Array.append id [|byte kind; 0uy; 0uy; 0uy; 0uy; value; 0uy|]
            viewer.Node.CallAsync(host.Id, "desktop.v2.input", payload) :> Task

        do! send InputKind.Down 1uy
        let key = send InputKind.KeyDown 65uy
        do! entered.Task.WaitAsync(timeout)
        let pausing = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let pause = Task.Run(fun () -> pausing.SetResult(); sharing.PauseInput())
        try
            do! pausing.Task.WaitAsync(timeout)
            let! _ = Task.WhenAny(pause :> Task, Task.Delay 100)
            Assert.False(pause.IsCompleted, "PauseInput returned during an active Apply")
        finally finishKey.Set()
        do! key
        use! first = pause.WaitAsync(timeout)
        let reset = [InputKind.Down; InputKind.KeyDown; InputKind.Reset]
        Assert.Equal<InputKind list>(reset, List.ofSeq events)

        use second = sharing.PauseInput()
        do! send InputKind.KeyUp 65uy
        do! send InputKind.Up 1uy
        do! send InputKind.Down 2uy
        first.Dispose()
        first.Dispose()
        do! send InputKind.KeyDown 66uy
        Assert.Equal<InputKind list>(reset, List.ofSeq events)
        second.Dispose()
        do! send InputKind.Move 0uy
        Assert.Equal<InputKind list>(reset @ [InputKind.Move], List.ofSeq events)
        do! sharing.StopAsync()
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
                member _.Capture() = idr 1uy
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

[<Fact>]
let ``zoom follows its anchor, clamps pan and maps into remote pixels without letterboxing`` () =
    let view = DesktopViewport()
    view.Resize(360.,640.,1920.,1080.)
    Assert.False(view.Contains(100.,50.))
    Assert.Equal((32768us,32768us),view.Map(180.,320.))
    let point = view.Map(120.,310.)
    view.Transform(4.,120.,310.,120.,310.)
    Assert.Equal(point,view.Map(120.,310.))
    view.Transform(1.,120.,310.,155.,340.)
    Assert.Equal(point,view.Map(155.,340.))
    view.Transform(1.,0.,0.,-5000.,-5000.)
    Assert.Equal((65535us,65535us),view.Map(360.,640.))
    view.SetZoom(1.)
    Assert.Equal(360.,view.Width,5)
    Assert.Equal((32768us,32768us),view.Map(180.,320.))
    view.Resize(1000.,600.,1080.,1920.)
    Assert.False(view.Contains(10.,200.))
    view.ActualSize()
    Assert.Equal(1080.,view.Width,5)
    Assert.Equal(1920.,view.Height,5)
    Assert.Equal((32768us,32768us),view.Map(500.,300.))

[<Theory>]
[<InlineData(true,true)>]
[<InlineData(true,false)>]
[<InlineData(false,true)>]
let ``only negotiated viewers receive full HD and older hosts keep their capture size`` (capable:bool, prefer:bool) =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use host = new TestNode(dirA.Path,"Host")
        use viewer = new TestNode(dirB.Path,"Viewer")
        let sharing,viewing = RemoteDesktopService(host.Node),RemoteDesktopService(viewer.Node)
        let large = capable && prefer
        let mutable consent = false
        let mutable disposed = false
        if capable then
            sharing.SetFullHD((fun () ->
                { new IDesktopEncoder with
                    member _.Width = 1920
                    member _.Height = 1080
                    member _.Capture() = idr 42uy
                    member _.Dispose() = disposed <- true }), (fun () -> failwith "expected hardware"))
        viewing.SetDecoder(fun w h ->
            { new IDesktopDecoder with
                member _.Decode bytes = Array.create (w*h*4) (Array.last bytes)
                member _.Dispose() = () })
        sharing.EnableSharing((fun s -> consent <- s.FullHD; s.Approve() |> ignore),fun () -> [|7uy|])
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        grant host viewer
        Assert.Equal(capable,viewing.CanFullHD host.Id)
        use cancel = new CancellationTokenSource(timeout)
        let mutable shown = false
        let display (f:DesktopFrame) =
            Assert.Equal(large,f.Video)
            Assert.Equal((if large then 42uy else 7uy),f.Bytes[0])
            if large then Assert.Equal((1920,1080),(f.Width,f.Height))
            shown <- true
            cancel.Cancel()
            Task.CompletedTask
        do! viewing.ConnectAsync(host.Id,false,prefer,ignore,display,cancel.Token)
        Assert.True(shown)
        Assert.Equal(large,consent)
        if large then do! waitUntil "encoder disposed" timeout (fun () -> disposed)
        do! sharing.StopAsync()
        do! viewing.StopAsync()
    }

[<Fact>]
let ``desktop preferences depend on the exact grants and quality changes use hysteresis`` () =
    let all = Permission.desktop ||| Permission.always
    Assert.Equal(Permission.None, Permission.normalize (all &&& ~~~Permission.RemoteView))
    Assert.Equal(Permission.desktop, Permission.normalize (all &&& ~~~Permission.AlwaysView))
    Assert.False(Permission.has Permission.AlwaysAudio (Permission.normalize (all &&& ~~~Permission.RemoteAudio)))
    Assert.False(Permission.has Permission.AlwaysControl (Permission.normalize (all &&& ~~~Permission.RemoteControl)))
    let policy = QualityPolicy()
    let auto () = policy.Select DesktopQuality.Auto
    policy.Sample(1500L,false)
    Assert.Equal(1uy,auto())
    policy.Sample(3000L,false)
    Assert.Equal(2uy,auto())
    Assert.Equal(3uy,policy.Select DesktopQuality.Economy)
    Assert.Equal(1uy,policy.Select DesktopQuality.FullHD)
    for i in 1..300 do policy.Sample(3000L+int64 i*20L,false)
    Assert.Equal(1uy,auto())

[<Fact>]
let ``permission requests are restricted to missing local rights and exact plugin revisions`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use host = new TestNode(dirA.Path,"Host")
        use viewer = new TestNode(dirB.Path,"Viewer")
        let sharing = RemoteDesktopService(host.Node)
        sharing.EnableControl(ignore,fun () -> [|1uy|])
        let action = { Id = "demo"; Title = "Demo"; Revision = "v4"; Example = ""; Mode = "call"; Choices = ""; Ui = ""; Shared = false }
        let service = AccessRequests(host.Node, ((<>) "clipboard"),[action],Some sharing)
        let alerts = AppNotifications(host.Node, service, None, Some sharing)
        let notices = ResizeArray<AppNotification>()
        alerts.Received.Add notices.Add
        let client = AccessRequests(viewer.Node, (fun _ -> false),[],None)
        let prompts = System.Threading.Channels.Channel.CreateUnbounded<AccessInvitation>()
        service.Enable(fun r -> prompts.Writer.TryWrite r |> ignore)
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        let peer () = (host.Node.Peers.TryFind viewer.Id).Value
        let! choices = client.ListAsync host.Id
        Assert.Equal<Set<string>>(set ["action:demo@v4";"view";"control";"browse";"write";"relay";"visible"], choices |> List.map _.Key |> Set.ofList)
        for key in ["audio";"clipboard";"action:demo@v3";"AlwaysControl";"history:demo@v4";"messages"] do
            let! _ = Assert.ThrowsAsync<RpcException>(fun () -> client.RequestAsync(host.Id,key) :> Task)
            ()
        let request key = client.RequestAsync(host.Id,key)
        let next () = prompts.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        let first = request "view"
        let! allow = next ()
        Assert.True(allow.Desktop)
        let notice = Assert.Single notices
        Assert.Equal(NotificationKind.Access,notice.Kind)
        Assert.Same(allow.Ended,notice.Ended)
        alerts.Open(notice.Kind,notice.DeviceId)
        Assert.False(allow.Ended.IsCompleted)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> request "relay" :> Task)
        allow.Approve(true)
        let! ok = first
        Assert.True(ok)
        Assert.Equal(Permission.defaults ||| Permission.RemoteView ||| Permission.AlwaysView,(peer()).Permissions)
        let plugin = request "action:demo@v4"
        let! launch = next ()
        Assert.False(launch.Desktop)
        launch.Approve(true)
        let! accepted = plugin
        Assert.True(accepted)
        Assert.Equal<Set<string>>(set [action.Key],(peer()).ExtensionGrants)
        let ask = request "control"
        let! reject = next ()
        reject.Reject()
        let! denied = ask
        Assert.False(denied)
        Assert.False(Permission.has Permission.RemoteControl (peer()).Permissions)
        do! sharing.StopAsync()
    }

[<Fact>]
let ``viewers have independent frame windows audio consent and revocation alongside one controller`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use host = new TestNode(dirA.Path,"Host")
        use viewer = new TestNode(dirB.Path,"Viewer")
        use other = new TestNode(dirC.Path,"Other")
        let sharing = RemoteDesktopService(host.Node)
        let requests = System.Threading.Channels.Channel.CreateUnbounded<ScreenShare>()
        let next () = requests.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        let mutable disposed = false
        sharing.SetAudioCapture(fun () ->
            { new IDesktopAudio with
                member _.Read() = [|43uy;0uy|]
                member _.Write _ = failwith "No playback on host"
                member _.Dispose() = disposed <- true })
        sharing.SetFullHD((fun () -> failwith "JPEG only"), fun () -> [|108uy|])
        sharing.SetEconomy((fun () -> failwith "JPEG only"), fun () -> [|48uy|])
        sharing.EnableControl((fun share -> requests.Writer.TryWrite share |> ignore), fun () -> [|72uy|])
        do! host.StartAsync()
        do! viewer.StartAsync()
        do! other.StartAsync()
        let! _ = pairByCode host viewer
        let! _ = pairByCode host other
        grant host viewer
        host.Node.SetPermissions(other.Id,Permission.desktop ||| Permission.AlwaysView)
        let call (client: TestNode) name bytes = client.Node.CallAsync(host.Id,name,bytes)
        let first,second = Guid.NewGuid().ToByteArray(),Guid.NewGuid().ToByteArray()
        let view () = call viewer "desktop.v1.start" (Array.append first [|3uy|])
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> view () :> Task)
        host.Node.SetPermissions(viewer.Id,Permission.desktop)
        let watching = view ()
        let! v = next ()
        Assert.False(v.AutoApproved)
        Assert.True(v.Audio)
        Assert.True(v.Remember())
        Assert.True(v.Approve())
        let! _ = watching
        let controlling = call other "desktop.v2.control" second
        let! c = next ()
        Assert.False(c.AutoApproved)
        Assert.False(c.Audio)
        Assert.True(c.ApproveControl({ new IDesktopInput with
                                           member _.Apply _ = ()
                                           member _.Dispose() = () }))
        let! _ = controlling
        let audio client id = call client "desktop.v3.audio" id
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> audio other second :> Task)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> audio other first :> Task)
        let! pcm = audio viewer first
        Assert.Equal(43uy, pcm[0])
        let frame client id n quality = call client "desktop.v2.frame" (Array.append id [|n;0uy;0uy;0uy;0uy;quality|])
        let! a = frame viewer first 0uy 1uy
        let! b = frame other second 0uy 2uy
        let! small = frame viewer first 1uy 3uy
        Assert.Equal((108uy,72uy,48uy),(a[1],b[1],small[1]))
        let! _ = call viewer "desktop.v1.stop" first
        do! v.Ended.WaitAsync(timeout)
        do! waitUntil "capture disposed" timeout (fun () -> disposed)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> call viewer "desktop.v2.control" first :> Task)
        let again = view ()
        let! remembered = next ()
        Assert.True(remembered.AutoApproved)
        Assert.True(remembered.Approve())
        let! _ = again
        host.Node.SetPermissions(viewer.Id,Permission.desktop ||| Permission.AlwaysView)
        do! remembered.Ended.WaitAsync(timeout)
        Assert.False(c.Ended.IsCompleted)
        let! stillLive = frame other second 1uy 2uy
        Assert.Equal(72uy,stillLive[1])
        do! sharing.StopAsync()
        do! c.Ended.WaitAsync(timeout)
    }

[<Fact>]
let ``explicit actions request only their scope and continue immediately on approval`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use host = new TestNode(dirA.Path,"Host")
        use viewer = new TestNode(dirB.Path,"Client")
        let sharing = RemoteDesktopService(host.Node)
        let viewing = RemoteDesktopService(viewer.Node)
        let screens = System.Threading.Channels.Channel.CreateUnbounded<ScreenShare>()
        let ask share = screens.Writer.TryWrite share |> ignore
        sharing.EnableControl(ask, fun () -> [|42uy|])
        sharing.EnableInvitations ask
        let hostRights = AccessRequests(host.Node,(fun _ -> true),[],Some sharing)
        let rights = AccessRequests(viewer.Node,(fun _ -> true),[],None)
        let invitations = System.Threading.Channels.Channel.CreateUnbounded<AccessInvitation>()
        hostRights.Enable(fun r -> invitations.Writer.TryWrite r |> ignore)
        do! host.StartAsync()
        do! viewer.StartAsync()
        let! _ = pairByCode host viewer
        let flags () = (host.Node.Peers.TryFind viewer.Id).Value.Permissions
        do! rights.EnsureAsync(host.Id,"messages")
        Assert.False(invitations.Reader.TryPeek() |> fst)
        let access = rights.EnsureAsync(host.Id,"clipboard")
        let! first = invitations.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        Assert.False(first.Desktop)
        Assert.Equal(Permission.defaults,flags())
        first.Approve(false)
        do! access
        do! rights.EnsureAsync(host.Id,"clipboard")
        Assert.False(invitations.Reader.TryPeek() |> fst)
        let expected = Permission.defaults ||| Permission.ReadClipboard
        Assert.Equal(expected,flags())
        use abort = new CancellationTokenSource(timeout)
        let cancelled = viewing.ConnectAsync(host.Id,false,ignore,(fun _ -> failwith "No grant"),abort.Token)
        let! pending = screens.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        abort.Cancel()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> cancelled :> Task)
        do! pending.Ended.WaitAsync(timeout)
        Assert.False(pending.Approve())
        Assert.Equal(expected,flags())
        use ct = new CancellationTokenSource(timeout)
        let show (frame: DesktopFrame) =
            Assert.Equal(42uy,frame.Bytes[0])
            ct.Cancel()
            Task.CompletedTask
        let watch = viewing.ConnectAsync(host.Id,false,ignore,show,ct.Token)
        let! screen = screens.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        Assert.True(screen.NeedsPermission)
        Assert.False(screen.AutoApproved)
        Assert.Equal(expected,flags())
        Assert.True(screen.Remember())
        Assert.True(screen.Approve())
        do! watch
        do! screen.Ended.WaitAsync(timeout)
        let granted = expected ||| Permission.RemoteView ||| Permission.AlwaysView
        Assert.Equal(granted,flags())
        let control = viewing.ConnectAsync(host.Id,true,ignore,show,CancellationToken.None)
        let! input = screens.Reader.ReadAsync().AsTask().WaitAsync(timeout)
        Assert.True(input.NeedsPermission)
        Assert.False(input.AutoApproved)
        input.Stop()
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> control :> Task)
        Assert.Equal(granted,flags())
        do! sharing.StopAsync()
        do! viewing.StopAsync()
    }

let private frameBytes = function
    | FrameRead.Ready data -> data
    | _ -> failwith "Expected an access unit"

let private pendingFrame = function
    | FrameRead.Pending delay -> Assert.True(delay > TimeSpan.Zero)
    | _ -> failwith "Expected wait without a duplicate frame"

[<Fact>]
let ``eight viewers share a single encode, start on a fresh IDR and recover independently`` () =
    let hub = DesktopStreams()
    let readers = Array.init 8 (fun _ -> FrameCursor())
    let mutable opens, calls, requests, closes = 0,0,0,0
    let mutable force = false
    let factory = Func<IDesktopEncoder>(fun () ->
        opens <- opens + 1
        { new IDesktopEncoder with
            member _.Width = 640
            member _.Height = 480
            member _.Capture() =
                calls <- calls + 1
                if calls = 1 then idr 1uy
                elif force then
                    force <- false
                    [|0uy;0uy;1uy;101uy;byte calls|] // Driver omits SPS and PPS on later keyframes.
                else [|0uy;0uy;1uy;65uy;byte calls|]
            member _.Dispose() = closes <- closes + 1
          interface IDesktopKeyFrames with
            member _.RequestKeyFrame() = requests <- requests + 1; force <- true })
    let step = Diagnostics.Stopwatch.Frequency / 50L
    let read viewer tick = hub.Read(readers[viewer],2uy,true,Some factory,(fun () -> failwith "unexpected JPEG"),int64 tick * step)
    let initial = read 0 0 |> frameBytes
    for i in 1..7 do read i 0 |> pendingFrame
    Assert.Equal(1,calls)
    // The existing reader always drives capture. Joiners must request a keyframe
    // even if they never happen to be first on a capture tick.
    let fresh = read 0 1 |> frameBytes
    Assert.NotSame(initial,fresh)
    Assert.Equal(2uy,Array.last fresh)
    Assert.Equal<byte[]>(idr 2uy,fresh[5..])
    for i in 1..7 do Assert.Same(fresh,read i 1 |> frameBytes)
    Assert.Equal(1,requests)
    for tick in 2..40 do
        let single = read 0 tick |> frameBytes
        for viewer in 1..6 do Assert.Same(single,read viewer tick |> frameBytes)
    Assert.Equal(41,calls)
    let recovered = read 7 41 |> frameBytes
    Assert.Equal(101uy,recovered[recovered.Length-2])
    Assert.Same(recovered,read 0 41 |> frameBytes)
    Assert.Equal((1,42,2),(opens,calls,requests))
    for i in 0..6 do hub.Remove readers[i]
    Assert.Equal(0,closes)
    hub.Remove readers[7]
    Assert.Equal(1,closes)

[<Fact>]
let ``different resolutions and a JPEG decoder fallback have separate bounded lifetimes`` () =
    let hub = DesktopStreams()
    let a,b,c = FrameCursor(),FrameCursor(),FrameCursor()
    let mutable opens, closes, jpgs = 0,0,0
    let factory = Func<IDesktopEncoder>(fun () ->
        opens <- opens + 1
        { new IDesktopEncoder with
            member _.Width = 640
            member _.Height = 480
            member _.Capture() = idr 42uy
            member _.Dispose() = closes <- closes + 1 })
    let jpeg () = jpgs <- jpgs+1; [|byte jpgs|]
    let read who profile video tick = hub.Read(who,profile,video,Some factory,jpeg,int64 tick * Diagnostics.Stopwatch.Frequency / 10L)
    read a 1uy true 0 |> frameBytes |> ignore
    read b 1uy true 0 |> pendingFrame
    let shared = read a 1uy true 1 |> frameBytes
    Assert.Same(shared, read b 1uy true 1 |> frameBytes)
    read c 2uy true 1 |> frameBytes |> ignore
    Assert.Equal(2, opens)
    read b 1uy false 2 |> frameBytes |> ignore
    Assert.Equal(0,closes)
    read c 1uy false 2 |> pendingFrame
    Assert.Equal(1,closes)
    let jpg = read c 1uy false 3 |> frameBytes
    Assert.Same(jpg,read b 1uy false 3 |> frameBytes)
    Assert.Equal(2,jpgs)
    Assert.Equal(1uy,Array.head (read a 1uy true 3 |> frameBytes))
    hub.Remove a
    hub.Remove b
    hub.Remove c
    Assert.Equal(2,closes)

[<Fact>]
let ``a driver ignoring sync requests only downgrades the viewer awaiting an IDR`` () =
    let hub = DesktopStreams()
    let a,b = FrameCursor(),FrameCursor()
    let mutable first = true
    let factory = Func<IDesktopEncoder>(fun () ->
        { new IDesktopEncoder with
            member _.Width = 640
            member _.Height = 480
            member _.Capture() =
                if first then first <- false; idr 1uy else [|0uy;0uy;1uy;65uy;5uy|]
            member _.Dispose() = () })
    let read who time = hub.Read(who,2uy,true,Some factory,(fun () -> [|7uy|]),time*Diagnostics.Stopwatch.Frequency)
    read a 0L |> frameBytes |> ignore
    read b 1L |> pendingFrame
    let fallback = read b 4L |> frameBytes
    Assert.Equal<byte[]>([|0uy;7uy|],fallback)
    Assert.Equal(1uy,Array.head (read a 4L |> frameBytes))
    hub.Remove a
    hub.Remove b

[<Fact>]
let ``delivery reduces the rate on TCP queueing without increasing the window`` () =
    let flow = DeliveryPolicy()
    Assert.Equal(3,flow.Window -1)
    Assert.Equal(8,flow.Window 128)
    Assert.Equal(5,flow.Window 50)
    Assert.Equal(2,flow.Window 2)
    for i in 1L..5L do
        Assert.Equal(2,flow.Window 130)
        flow.Observe(1200L*i,130)
    Assert.Equal(3uy,flow.Reduction)
    flow.Observe(7200L,5)
    flow.Observe(8400L,4)
    Assert.Equal(3uy,flow.Reduction)
    flow.Observe(9600L,3)
    Assert.Equal(2uy,flow.Reduction)
    let quality = QualityPolicy()
    for i in 1L..20L do
        quality.Idle(i*500L)
        quality.Sample(i*500L+50L,false)
    Assert.Equal(1uy,quality.Select DesktopQuality.Auto)

[<Fact>]
let ``a sustained idle screen restores text clarity without overriding manual quality`` () =
    let policy = QualityPolicy()
    policy.Sample(1500L,false)
    policy.Sample(3000L,false)
    Assert.Equal(2uy,policy.Select DesktopQuality.Auto)
    policy.Idle 3300L
    policy.Idle 7000L
    Assert.Equal(2uy,policy.Select DesktopQuality.Auto)
    for t in 1L..8L do
        policy.Sample(7000L+t*500L-150L,false)
        policy.Idle(7000L+t*500L)
    Assert.Equal(1uy,policy.Select DesktopQuality.Auto)
    Assert.Equal(3uy,policy.Select DesktopQuality.Economy)

[<Fact>]
let ``no legacy idle ticks or shared bitrate reduction due to a single slow viewer`` () =
    let hub = DesktopStreams()
    let a,b = FrameCursor(),FrameCursor()
    let settings = ResizeArray<int*bool>()
    let mutable active = true
    let factory = Func<IDesktopEncoder>(fun () ->
        { new IDesktopEncoder with
            member _.Width = 640
            member _.Height = 480
            member _.Capture() = if active then idr 1uy else [||]
            member _.Dispose() = ()
          interface IDesktopRateControl with
            member _.ConfigureStream(rate,idle) = settings.Add(rate,idle) })
    let read who ms = hub.Read(who,2uy,true,Some factory,(fun () -> failwith "No JPEG"),ms*Diagnostics.Stopwatch.Frequency/1000L)
    a.Feedback <- ValueSome 3uy
    read a 0L |> frameBytes |> ignore
    Assert.Equal((35,true),settings[0])
    active <- false
    Assert.Equal<byte[]>([|2uy;0uy|],read a 200L |> frameBytes)
    active <- true
    read b 250L |> frameBytes |> ignore
    Assert.Equal((100,false),settings[1])
    active <- false
    read b 450L |> pendingFrame
    active <- true
    b.Feedback <- ValueSome 0uy
    read b 500L |> frameBytes |> ignore
    Assert.Equal((100,true),settings[2])
    read b 1700L |> frameBytes |> ignore
    Assert.Equal(3,settings.Count)
    hub.Remove b
    for i in 0L..3L do read a (1900L+i*50L) |> frameBytes |> ignore
    Assert.Equal((35,true),settings[3])
    hub.Remove a

[<Fact>]
let ``only negotiated frame requests can use the extended window`` () =
    task {
        let w = FrameWindow()
        let ended = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let enter n limit = w.Enter(n,ended.Task,limit) :> Task
        let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> enter 3 3)
        let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> enter 8 8)
        let last = enter 7 8
        Assert.False(last.IsCompleted)
        for i in 0..6 do
            do! enter i 8
            w.Advance()
        do! last.WaitAsync(timeout)
        w.Advance()
    }

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``portal shares keep selected screens and revocation independent at identical quality`` (avc: bool) =
    task {
        use home = new TestDirectory()
        use firstDir = new TestDirectory()
        use secondDir = new TestDirectory()
        use host = new TestNode(home.Path, "Host")
        use a = new TestNode(firstDir.Path, "A")
        use b = new TestNode(secondDir.Path, "B")
        let service = RemoteDesktopService(host.Node)
        let mutable revoked = false
        let mutable fallback = 0
        let approve (share: ScreenShare) =
            let first = share.DeviceId = a.Id
            let capture profile = [| (if first then 11uy else 22uy); profile |]
            let check () = if first && revoked then invalidOp "portal closed"
            let create profile =
                { new IDesktopEncoder with
                    member _.Width = 320
                    member _.Height = 240
                    member _.Capture() =
                        Array.append [|0uy;0uy;1uy;103uy;0uy;0uy;1uy;104uy;0uy;0uy;1uy;101uy|] (capture profile)
                    member _.Dispose() = () }
            if avc then share.SetPrivateCapture(Func<byte,byte[]>(capture), Action(check), Func<byte,IDesktopEncoder>(create))
            else share.SetPrivateCapture(Func<byte,byte[]>(capture), Action(check))
            Assert.True(share.Approve())
        service.RequirePrivateCapture()
        service.EnableSharing(approve, fun () -> fallback <- fallback + 1; [|0uy|])
        service.EnableInvitations(approve)
        do! host.StartAsync()
        do! a.StartAsync()
        do! b.StartAsync()
        let! _ = pairByCode host a
        let! _ = pairByCode host b
        let idA = Guid.NewGuid().ToByteArray()
        let idB = Guid.NewGuid().ToByteArray()
        let start (viewer: TestNode) id = viewer.Node.CallAsync(host.Id,"desktop.v3.view",Array.append id [|1uy|])
        let frame (viewer: TestNode) id n =
            viewer.Node.CallAsync(host.Id,"desktop.v2.frame", Array.append id [|n;0uy;0uy;0uy;1uy;1uy|])
        let! _ = start a idA
        let! _ = start b idB
        let! one = frame a idA 0uy
        let! two = frame b idB 0uy
        let verify (packet: byte[]) marker =
            Assert.Equal((if avc then 1uy else 0uy),packet[0])
            Assert.Equal<byte>([|marker;1uy|], packet[packet.Length-2..])
        verify one 11uy
        verify two 22uy
        let legacy = Array.concat [idB; Guid.NewGuid().ToByteArray(); [|1uy|]]
        let! snapshot = b.Node.CallAsync(host.Id,"desktop.v1.next",legacy)
        Assert.Equal<byte>([|22uy;2uy|], snapshot)
        revoked <- true
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> frame a idA 1uy :> Task)
        let! stillLive = frame b idB 1uy
        verify stillLive 22uy
        Assert.Equal(0,fallback)
        do! service.StopAsync()
    }

// Use the same built-in catalog as AppRuntime. Constructing RemoteDesktopService
// directly would miss a platform accidentally excluded from plugin registration.
let private desktopPlugins (dir: TestDirectory) platform =
    let keys = FileKeyStore(dir.File "keys")
    let identity = DeviceIdentity.LoadOrCreate keys
    let peers = PeerStore(dir.File "peers.json", keys)
    let options = NodeOptions(ListenPort = 0, EnableDiscovery = false, AdvertisedAddresses = Some [Net.IPAddress.Loopback])
    BuiltInPlugins.start (SettingsStore(dir.File "settings.json")) testLoggerFactory (testLoggerFactory.CreateLogger "Test")
        identity (fun () -> platform) platform peers options dir.Path (fun () -> dir.File "Downloads")

[<Theory>]
[<InlineData("Windows", true)>]
[<InlineData("Android", true)>]
[<InlineData("Windows", false)>]
let ``Linux desktop plugin discovers host capabilities in both directions`` (platform: string, linuxCanShare: bool) =
    task {
        use linuxDir = new TestDirectory()
        use peerDir = new TestDirectory()
        let linux = desktopPlugins linuxDir "Linux"
        use _linux = { new IAsyncDisposable with member _.DisposeAsync() = ValueTask(linux.StopAsync()) }
        let peer = desktopPlugins peerDir platform
        use _peer = { new IAsyncDisposable with member _.DisposeAsync() = ValueTask(peer.StopAsync()) }
        Assert.True(linux.IsActive "remote-desktop")
        Assert.False(linux.IsActive "clipboard")
        Assert.True(peer.IsActive "clipboard")
        let attach (plugins: PluginHost) canShare =
            let node = plugins.TryGet<Node>("devices").Value
            let service = plugins.TryGet<RemoteDesktopService>("remote-desktop").Value
            if canShare then
                service.EnableControl((fun request -> request.Stop()), (fun () -> failwith "No screen capture during discovery"))
                service.EnableInvitations(fun request -> request.Stop())
            node, service
        let a, client = attach linux linuxCanShare
        let b, other = attach peer true
        do! a.StartAsync()
        do! b.StartAsync()
        let offer = b.OpenPairingOffer()
        let! _ = a.PairWithCodeAsync(Net.IPEndPoint(Net.IPAddress.Loopback, b.ListenPort), offer.Code)
        do! waitUntil "desktop peers online" timeout (fun () -> a.Status b.DeviceId = Online && b.Status a.DeviceId = Online)
        Assert.True(client.CanView b.DeviceId)
        Assert.True(client.CanControl b.DeviceId)
        Assert.Equal(linuxCanShare, other.CanView a.DeviceId)
        Assert.Equal(linuxCanShare, other.CanControl a.DeviceId)
        Assert.False(client.UnderControl)
        Assert.False(other.UnderControl)
    }
