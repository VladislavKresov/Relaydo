module Relaydo.Core.Tests.ClipboardTests

open System
open System.IO
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

type private MemoryClipboard(initial: ClipboardPart list) =
    let gate = obj ()
    let mutable parts = initial

    member _.Parts = lock gate (fun () -> parts)
    member _.Set(value) = lock gate (fun () -> parts <- value)

    interface IClipboardAdapter with
        member this.ReadAsync() = Task.FromResult this.Parts
        member this.WriteAsync(value) =
            this.Set value
            Task.CompletedTask

let private textPart value =
    { Kind = ClipboardKind.Text; Path = ""; Bytes = ClipboardSnapshot.Utf8.GetBytes(value: string) }

let private enable (node: TestNode) (adapter: IClipboardAdapter) =
    let service = ClipboardService(node.Node)
    service.AttachClipboard(adapter)
    service

[<Fact>]
let ``clipboard cache prunes old copies while keeping files still on the clipboard`` () =
    use dir = new TestDirectory()
    let active = dir.File(Guid.NewGuid().ToString("N"))
    let old = dir.File(Guid.NewGuid().ToString("N"))
    let other = dir.File("unmanaged")
    let name = Path.Combine("folder", "sample.txt")
    for copy in [ active; old; other ] do
        Directory.CreateDirectory(Path.Combine(copy, "folder")) |> ignore
        File.WriteAllText(Path.Combine(copy, name), "hello")
    let cache = ClipboardFileCache dir.Path
    let clipboardPaths = Some [ Path.Combine(active, name) ]
    cache.Prune(clipboardPaths, 0L)
    cache.Prune(clipboardPaths, 299999L)
    Assert.True(Directory.Exists old)
    cache.Prune(clipboardPaths, 300000L)
    Assert.False(Directory.Exists old)
    Assert.True(File.Exists(Path.Combine(active, name)))
    Assert.True(Directory.Exists other)
    cache.Prune(Some [], 300001L)
    cache.Prune(Some [], 600001L)
    Assert.False(Directory.Exists active)

[<Fact>]
let ``clipboard cache restarts the grace period after an unknown or renewed reference`` () =
    use dir = new TestDirectory()
    let copy = dir.File(Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory copy |> ignore
    let cache = ClipboardFileCache dir.Path
    cache.Prune(Some [], 0L)
    cache.Prune(None, 300001L)
    cache.Prune(Some [], 300002L)
    cache.Prune(Some [ dir.Path ], 600003L)
    cache.Prune(Some [], 600004L)
    Assert.True(Directory.Exists copy)
    cache.Prune(Some [], 900004L)
    Assert.False(Directory.Exists copy)

[<Fact>]
let ``reading several clipboard formats requires a grant and leaves the local clipboard intact until copy`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use a = new TestNode(dirA.Path, "Reader")
        use b = new TestNode(dirB.Path, "Source")
        let sample =
            [ textPart "  Привет 🌍\r\nвторая строка\n"
              { Kind = ClipboardKind.Html; Path = ""; Bytes = ClipboardSnapshot.Utf8.GetBytes("<b>hi</b>") }
              { Kind = ClipboardKind.Png; Path = ""; Bytes = Array.create (ClipboardSnapshot.ChunkBytes + 100) 21uy }
              { Kind = ClipboardKind.Folder; Path = "sample"; Bytes = [||] }
              { Kind = ClipboardKind.File; Path = "sample/file.txt"; Bytes = [| 1uy; 2uy |] } ]
        let local = MemoryClipboard([ textPart "before" ])
        let source = MemoryClipboard(sample)
        let reader = enable a local
        enable b source |> ignore
        do! a.StartAsync()
        do! b.StartAsync()
        let! _ = pairByCode b a

        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.Clipboard)
        let! denied = Assert.ThrowsAsync<RpcException>(fun () -> reader.ReadRemoteAsync b.Id :> Task)
        Assert.Equal(RpcStatus.Forbidden, denied.Status)
        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.ReadClipboard)
        let! snapshot = reader.ReadRemoteAsync b.Id
        Assert.Equal<ClipboardPart list>(sample, snapshot)
        Assert.Equal<ClipboardPart list>([ textPart "before" ], local.Parts)

        source.Set([ textPart "another snapshot" ])
        do! reader.CopyLocalAsync snapshot
        Assert.Equal<ClipboardPart list>(sample, local.Parts)
        Assert.Equal<ClipboardPart list>([ textPart "another snapshot" ], source.Parts)

        b.Node.SetPermissions(a.Id, Permission.defaults)
        let! revoked = Assert.ThrowsAsync<RpcException>(fun () -> reader.ReadRemoteAsync b.Id :> Task)
        Assert.Equal(RpcStatus.Forbidden, revoked.Status)
        Assert.Equal<ClipboardPart list>(sample, local.Parts)
    }

[<Fact>]
let ``reading a clipboard through a relay uses permission on the final device`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use a = new TestNode(dirA.Path, "A")
        use b = new TestNode(dirB.Path, "B")
        use c = new TestNode(dirC.Path, "C")
        let source = MemoryClipboard([ textPart "Текст через B" ])
        let local = MemoryClipboard([])
        let reader = enable a local
        enable c source |> ignore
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

        c.Node.SetPermissions(b.Id, Permission.defaults ||| Permission.ReadClipboard)
        let! denied = Assert.ThrowsAsync<RpcException>(fun () -> reader.ReadRemoteAsync c.Id :> Task)
        Assert.Equal(RpcStatus.Forbidden, denied.Status)
        Assert.Empty(local.Parts)

        c.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.ReadClipboard)
        let! snapshot = reader.ReadRemoteAsync c.Id
        do! reader.CopyLocalAsync snapshot
        Assert.Equal<ClipboardPart list>(source.Parts, local.Parts)
    }
