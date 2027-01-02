module Relaydo.Core.Tests.ChatTests

open System
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

let private timeout = TimeSpan.FromSeconds 10.0

[<Fact>]
let ``a message to an online device is delivered and stored on both sides`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        let! _ = pairApps a b
        let received = ResizeArray<ChatMessage>()
        b.Chat.MessageReceived.Add(fun m -> lock received (fun () -> received.Add m))

        let sent = a.Chat.Send(b.Id, "  привет  ")
        do! waitUntil "delivered" timeout (fun () -> a.Chat.History b.Id |> List.exists (fun m -> m.Id = sent.Id && m.State = Delivered))

        let inbox = b.Chat.History a.Id
        Assert.Single inbox |> ignore
        Assert.Equal("привет", inbox.Head.Text)
        Assert.Equal(Incoming, inbox.Head.Direction)
        Assert.Equal(sent.Id, inbox.Head.Id)
        Assert.Equal(1, b.Chat.Unread a.Id)
        Assert.Single received |> ignore
        b.Chat.MarkRead a.Id
        Assert.Equal(0, b.Chat.Unread a.Id)
    }

[<Fact>]
let ``messages queued offline survive a restart of the sender and arrive in order, once`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a1 = startedApp (new TestApp(dirA.Path, "A"))
        let! b1 = startedApp (new TestApp(dirB.Path, "B"))
        let! _ = pairApps a1 b1
        let bId = b1.Id
        do! (b1 :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "B offline" timeout (fun () -> a1.Node.Status bId <> Online)

        for i in 1..3 do
            a1.Chat.Send(bId, $"msg {i}") |> ignore
        Assert.All(a1.Chat.History bId, fun m -> Assert.Equal(Pending, m.State))
        do! (a1 :> IAsyncDisposable).DisposeAsync()

        // Both devices restart; A's queue comes back from disk.
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        a.Node.AddEndPoint(b.Id, b.EndPoint)
        do! waitUntil "all delivered" timeout (fun () ->
            let h = a.Chat.History b.Id
            h.Length = 3 && h |> List.forall (fun m -> m.State = Delivered))
        let inbox = b.Chat.History a.Id |> List.map (fun m -> m.Text)
        Assert.Equal<string list>([ "msg 1"; "msg 2"; "msg 3" ], inbox)
    }

[<Fact>]
let ``without the Messages permission the message is refused and not retried`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        let! _ = pairApps a b
        b.Node.SetPermissions(a.Id, Permission.None)

        let sent = a.Chat.Send(b.Id, "hi")
        do! waitUntil "refused" timeout (fun () ->
            a.Chat.History b.Id
            |> List.exists (fun m ->
                m.Id = sent.Id
                && match m.State with
                   | Refused _ -> true
                   | _ -> false))
        Assert.Empty(b.Chat.History a.Id)
    }

[<Fact>]
let ``a redelivered message is stored once`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        let! _ = pairApps a b
        let alerts = AppNotifications(b.Node, AccessRequests(b.Node, (fun _ -> true), [], None), Some b.Chat, None)
        let notices = ResizeArray<AppNotification>()
        alerts.Received.Add notices.Add
        let payload = ChatPayload.encode { Id = Guid.NewGuid(); SentAt = DateTimeOffset.Now; Text = "once" }
        let! _ = a.Node.CallAsync(b.Id, ChatPayload.SendMethod, payload)
        let! _ = a.Node.CallAsync(b.Id, ChatPayload.SendMethod, payload)
        Assert.Single(b.Chat.History a.Id) |> ignore
        let notice = Assert.Single notices
        Assert.Equal(NotificationKind.Message, notice.Kind)
        Assert.Equal(a.Id, notice.DeviceId)
        Assert.Equal("A",notice.Name)
        Assert.Null notice.Ended
    }

[<Fact>]
let ``history is read back from disk`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a1 = startedApp (new TestApp(dirA.Path, "A"))
        let! b = startedApp (new TestApp(dirB.Path, "B"))
        let! _ = pairApps a1 b
        let m = a1.Chat.Send(b.Id, "persisted")
        do! waitUntil "delivered" timeout (fun () -> a1.Chat.History b.Id |> List.exists (fun x -> x.State = Delivered))
        do! (a1 :> IAsyncDisposable).DisposeAsync()
        do! (b :> IAsyncDisposable).DisposeAsync()

        // The same device after a restart, before it connects anywhere.
        use! again = startedApp (new TestApp(dirA.Path, "A"))
        let history = again.Chat.History b.Id
        Assert.Single history |> ignore
        Assert.Equal(m.Id, history.Head.Id)
        Assert.Equal("persisted", history.Head.Text)
        Assert.Equal(Delivered, history.Head.State)
    }
