module Relaydo.Core.Tests.ClipboardTests

open System
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Platform
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

type private MemoryClipboard(initial: string option) =
    let gate = obj ()
    let mutable text = initial

    member _.Text = lock gate (fun () -> text)
    member _.Set(value) = lock gate (fun () -> text <- value)

    interface ITextClipboard with
        member this.ReadTextAsync() = Task.FromResult this.Text
        member this.WriteTextAsync(value) =
            this.Set(Some value)
            Task.CompletedTask

let private enable (node: TestNode) (adapter: ITextClipboard) =
    let service = ClipboardService(node.Node)
    service.AttachClipboard(Some adapter)
    service

[<Fact>]
let ``clipboard push requires permission and preserves the original text`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use a = new TestNode(dirA.Path, "A")
        use b = new TestNode(dirB.Path, "B")
        let sample = "  Привет 🌍\r\nвторая строка\n"
        let source = MemoryClipboard(Some sample)
        let destination = MemoryClipboard(Some "before")
        let sender = enable a source
        enable b destination |> ignore
        do! a.StartAsync()
        do! b.StartAsync()
        let! _ = pairByCode b a

        let! denied = Assert.ThrowsAsync<RpcException>(fun () -> sender.SendAsync b.Id)
        Assert.Equal(RpcStatus.Forbidden, denied.Status)
        Assert.Equal(Some "before", destination.Text)

        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.Clipboard)
        let! malformed = Assert.ThrowsAsync<RpcException>(fun () ->
            a.Node.CallAsync(b.Id, ClipboardText.PushMethod, [| 1uy; 255uy |]) :> Task)
        Assert.Equal(RpcStatus.Failed, malformed.Status)
        Assert.Equal(Some "before", destination.Text)

        source.Set(Some(String('я', ClipboardText.MaxUtf8Bytes / 2 + 1)))
        let! _ = Assert.ThrowsAsync<ArgumentException>(fun () -> sender.SendAsync b.Id)
        Assert.Equal(Some "before", destination.Text)

        source.Set(Some sample)
        do! sender.SendAsync b.Id
        Assert.Equal(Some sample, destination.Text)

        b.Node.SetPermissions(a.Id, Permission.defaults)
        source.Set(Some "after revoke")
        let! revoked = Assert.ThrowsAsync<RpcException>(fun () -> sender.SendAsync b.Id)
        Assert.Equal(RpcStatus.Forbidden, revoked.Status)
        Assert.Equal(Some sample, destination.Text)
    }

[<Fact>]
let ``clipboard push through a relay uses permission on the final device`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use a = new TestNode(dirA.Path, "A")
        use b = new TestNode(dirB.Path, "B")
        use c = new TestNode(dirC.Path, "C")
        let source = MemoryClipboard(Some "Текст через B")
        let destination = MemoryClipboard(None)
        let sender = enable a source
        enable c destination |> ignore
        do! a.StartAsync()
        do! b.StartAsync()
        do! c.StartAsync()
        let! _ = pairByCode b a
        let! _ = pairByCode b c
        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.Relay)

        let offer = c.Node.OpenPairingOffer()
        let parsed =
            match PairingLink.tryParse offer.Link with
            | Ok link -> link
            | Error error -> failwith error
        // B answers at the advertised address with its own key, forcing the pinned relay path.
        let! _ = a.Node.PairWithLinkAsync(PairingLink.toUri { parsed with EndPoints = [ b.EndPoint ] })
        Assert.True((a.Node.TryGetSession c.Id).Value.IsRelayed)

        c.Node.SetPermissions(b.Id, Permission.defaults ||| Permission.Clipboard)
        let! denied = Assert.ThrowsAsync<RpcException>(fun () -> sender.SendAsync c.Id)
        Assert.Equal(RpcStatus.Forbidden, denied.Status)
        Assert.Equal(None, destination.Text)

        c.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.Clipboard)
        do! sender.SendAsync c.Id
        Assert.Equal(source.Text, destination.Text)
    }
