module Relaydo.Core.Tests.FileTransferTests

open System
open System.IO
open System.Security.Cryptography
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.Core.Tests.TestNodes

let private timeout = TimeSpan.FromSeconds 30.0

let private writeRandom (path: string) (size: int) =
    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
    let data = Array.zeroCreate<byte> size
    Random(size).NextBytes data
    File.WriteAllBytes(path, data)
    path

let private sha (path: string) =
    use s = File.OpenRead path
    Convert.ToHexString(SHA256.HashData s)

let private transfer (app: TestApp) (id: Guid) =
    app.Transfers.Transfers |> List.tryFind (fun t -> t.Id = id)

let private stateOf (app: TestApp) (id: Guid) =
    transfer app id |> Option.map (fun t -> t.State)

let private waitState (app: TestApp) (id: Guid) (expected: TransferState) =
    waitUntil $"transfer {id} {expected}" timeout (fun () -> stateOf app id = Some expected)

let private waitFinished (app: TestApp) (id: Guid) =
    task {
        do!
            waitUntil $"transfer {id} finished" timeout (fun () ->
                match stateOf app id with
                | Some Completed
                | Some Cancelled
                | Some(Failed _) -> true
                | _ -> false)
        return (stateOf app id).Value
    }

let private paired (dirA: TestDirectory) (dirB: TestDirectory) =
    task {
        let! a = startedApp (new TestApp(dirA.Path, "A"))
        let! b = startedApp (new TestApp(dirB.Path, "B"))
        let! _ = pairApps a b
        return a, b
    }

[<Fact>]
let ``a file and a folder arrive intact in the receive folder`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let src = Path.Combine(dirA.Path, "src")
        let file = writeRandom (Path.Combine(src, "big.bin")) (3 * 1024 * 1024 + 17)
        writeRandom (Path.Combine(src, "Album", "one.jpg")) 100_000 |> ignore
        writeRandom (Path.Combine(src, "Album", "nested", "two.jpg")) 1 |> ignore
        File.WriteAllBytes(Path.Combine(src, "Album", "empty.txt"), [||])

        let! id = a.Transfers.SendAsync(b.Id, [ file; Path.Combine(src, "Album") ])
        let! state = waitFinished a id
        Assert.Equal(Completed, state)
        do! waitState b id Completed

        let inbox = b.ReceiveDirectory
        Assert.Equal(sha file, sha (Path.Combine(inbox, "big.bin")))
        Assert.Equal(sha (Path.Combine(src, "Album", "one.jpg")), sha (Path.Combine(inbox, "Album", "one.jpg")))
        Assert.Equal(sha (Path.Combine(src, "Album", "nested", "two.jpg")), sha (Path.Combine(inbox, "Album", "nested", "two.jpg")))
        Assert.Equal(0L, FileInfo(Path.Combine(inbox, "Album", "empty.txt")).Length)
        Assert.Empty(Directory.GetDirectories(inbox, ".relaydo-*"))
        let info = (transfer a id).Value
        Assert.Equal(4, info.FileCount)
        Assert.Equal(info.TotalBytes, info.DoneBytes)
    }

[<Fact>]
let ``a second transfer with the same names does not overwrite`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let file = writeRandom (Path.Combine(dirA.Path, "src", "same.txt")) 10
        let! first = a.Transfers.SendAsync(b.Id, [ file ])
        let! firstState = waitFinished a first
        Assert.Equal(Completed, firstState)
        writeRandom file 20 |> ignore
        let! second = a.Transfers.SendAsync(b.Id, [ file ])
        let! state = waitFinished a second
        Assert.Equal(Completed, state)
        Assert.Equal(10L, FileInfo(Path.Combine(b.ReceiveDirectory, "same.txt")).Length)
        Assert.Equal(20L, FileInfo(Path.Combine(b.ReceiveDirectory, "same (1).txt")).Length)
    }

[<Fact>]
let ``without ReceiveFiles the transfer fails with the receiver's reason`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        b.Node.SetPermissions(a.Id, Permission.Messages)
        let file = writeRandom (Path.Combine(dirA.Path, "x.bin")) 1000
        let! id = a.Transfers.SendAsync(b.Id, [ file ])
        let! state = waitFinished a id
        match state with
        | Failed reason -> Assert.Contains("файлы", reason)
        | other -> failwith $"expected a failure, got {other}"
        Assert.False(Directory.Exists b.ReceiveDirectory && Directory.EnumerateFileSystemEntries(b.ReceiveDirectory).GetEnumerator().MoveNext())
    }

let private offerPendingFile (a: TestApp) (b: TestApp) =
    task {
        let id = Guid.NewGuid()
        let offer =
            { TransferId = id
              Target = Inbox
              Entries = [ { Path = "pending.bin"; Size = 1024L } ] }
        let! reply = a.Node.CallAsync(b.Id, FileMethods.Offer, Files.encodeOffer offer)
        let accepted =
            match Files.decodeReply (ReadOnlyMemory reply) with
            | Ok info -> info.Accepted
            | Error error -> failwith error
        Assert.True accepted
        return id
    }

[<Fact>]
let ``finishing a transfer after receiver shutdown closes the session without a permanent error`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let! id = offerPendingFile a b
        do! b.Transfers.StopAsync()
        let! _ = Assert.ThrowsAsync<PeerUnavailableException>(fun () ->
            a.Node.CallAsync(b.Id, FileMethods.Finish, Files.encodeTransferId id) :> Task)
        ()
    }

[<Fact>]
let ``the receiver keeps the transfer active until the sender acknowledges cancellation`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let! id = offerPendingFile a b
        let notified = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let allowReply = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        a.Node.RegisterRpc(FileMethods.Cancel, Permission.None, fun _ _ ->
            task {
                notified.TrySetResult() |> ignore
                do! allowReply.Task
                return [||]
            })
        let cancellation = b.Transfers.CancelAsync id
        let! state =
            task {
                try
                    do! notified.Task.WaitAsync(TimeSpan.FromSeconds 5.0)
                    return stateOf b id
                finally
                    allowReply.TrySetResult() |> ignore
            }
        do! cancellation
        Assert.Equal(Some Running, state)
        Assert.Equal(Some Cancelled, stateOf b id)
    }

/// Starts sending a large file and stops the receiver once part of it arrived. Returns the receiver's part file.
let private interruptedTransfer (a: TestApp) (b: TestApp) (file: string) =
    task {
        let! id = a.Transfers.SendAsync(b.Id, [ file ])
        do! waitUntil "some bytes received" timeout (fun () ->
            match transfer b id with
            | Some t when t.State = Completed -> failwith "The file completed before the receiver could be stopped."
            | Some t -> t.DoneBytes > 512L * 1024L
            | None -> false)
        do! (b :> IAsyncDisposable).DisposeAsync()
        do! waitUntil $"sender waits for transfer {id}" timeout (fun () ->
            match stateOf a id with
            | Some Waiting -> true
            | Some(Completed | Cancelled | Failed _) as state ->
                failwith $"Transfer {id} reached {state} instead of waiting for the receiver."
            | _ -> false)
        let part =
            Directory.GetFiles(b.ReceiveDirectory, "0.part", SearchOption.AllDirectories) |> Array.exactlyOne
        return id, part
    }

[<Fact>]
let ``an interrupted transfer resumes where it stopped after the receiver restarts`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b1 = paired dirA dirB
        use _a = a
        let file = writeRandom (Path.Combine(dirA.Path, "movie.bin")) (24 * 1024 * 1024)
        let! id, part = interruptedTransfer a b1 file
        let kept = FileInfo(part).Length
        Assert.True(kept > 0L, "the partial file stays for resuming")

        use! b = startedApp (new TestApp(dirB.Path, "B"))
        Assert.Equal(Some Waiting, stateOf b id) // known from disk before the sender comes back
        a.Node.AddEndPoint(b.Id, b.EndPoint)
        let! state = waitFinished a id
        Assert.Equal(Completed, state)
        do! waitState b id Completed
        Assert.Equal(sha file, sha (Path.Combine(b.ReceiveDirectory, "movie.bin")))
    }

[<Fact>]
let ``a corrupted partial file is detected by SHA-256 and sent again`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b1 = paired dirA dirB
        use _a = a
        let file = writeRandom (Path.Combine(dirA.Path, "data.bin")) (24 * 1024 * 1024)
        let! id, part = interruptedTransfer a b1 file
        // Flip a byte the receiver already has: the prefix hash no longer matches the sender's.
        using (new FileStream(part, FileMode.Open, FileAccess.ReadWrite)) (fun s ->
            s.Position <- 10L
            let b = s.ReadByte()
            s.Position <- 10L
            s.WriteByte(byte (b ^^^ 0xFF)))

        use! b = startedApp (new TestApp(dirB.Path, "B"))
        a.Node.AddEndPoint(b.Id, b.EndPoint)
        let! state = waitFinished a id
        Assert.Equal(Completed, state)
        Assert.Equal(sha file, sha (Path.Combine(b.ReceiveDirectory, "data.bin")))
    }

[<Fact>]
let ``cancelling stops both sides and removes partial files`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let file = writeRandom (Path.Combine(dirA.Path, "huge.bin")) (64 * 1024 * 1024)
        let! id = a.Transfers.SendAsync(b.Id, [ file ])
        do! waitUntil "receiving" timeout (fun () ->
            match transfer b id with
            | Some t -> t.DoneBytes > 0L
            | None -> false)
        do! b.Transfers.CancelAsync id
        let! state = waitFinished a id
        Assert.Equal(Cancelled, state)
        Assert.Equal(Some Cancelled, stateOf b id)
        Assert.Empty(Directory.GetFileSystemEntries b.ReceiveDirectory)
    }

[<Fact>]
let ``a transfer queued while the device is offline survives a restart of the sender`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a1, b1 = paired dirA dirB
        let bId = b1.Id
        do! (b1 :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "B offline" timeout (fun () -> a1.Node.Status bId <> Online)
        let file = writeRandom (Path.Combine(dirA.Path, "later.bin")) 200_000
        let! id = a1.Transfers.SendAsync(bId, [ file ])
        Assert.Equal(Some Waiting, stateOf a1 id)
        do! (a1 :> IAsyncDisposable).DisposeAsync()

        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        Assert.Equal(Some Waiting, stateOf a id)
        a.Node.AddEndPoint(b.Id, b.EndPoint)
        let! state = waitFinished a id
        Assert.Equal(Completed, state)
        Assert.Equal(sha file, sha (Path.Combine(b.ReceiveDirectory, "later.bin")))
    }

[<Fact>]
let ``picker batches survive queued restart and are released separately on cancellation and completion`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a1, b1 = paired dirA dirB
        let bId = b1.Id
        do! (b1 :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "B offline" timeout (fun () -> a1.Node.Status bId <> Online)
        let batch () = Path.Combine(a1.Transfers.PickedDirectory, Guid.NewGuid().ToString("N"))
        let queued, cancelled, orphan = batch (), batch (), batch ()
        let source = writeRandom (Path.Combine(queued, "picked.bin")) 8193
        let expected = sha source
        let other = writeRandom (Path.Combine(cancelled, "second.bin")) 8193
        let ordinary = writeRandom (Path.Combine(dirA.Path, "kept.bin")) 8193
        let! id = a1.Transfers.SendAsync(bId, [ source; ordinary ])
        let! cancelId = a1.Transfers.SendAsync(bId, [ other ])
        do! a1.Transfers.CancelAsync cancelId
        Assert.False(Directory.Exists cancelled)
        Assert.True(File.Exists source)
        do! (a1 :> IAsyncDisposable).DisposeAsync()
        writeRandom (Path.Combine(orphan, "partial.bin")) 32 |> ignore
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        Assert.False(Directory.Exists orphan)
        Assert.True(File.Exists source)
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        a.Node.AddEndPoint(b.Id, b.EndPoint)
        do! waitState a id Completed
        do! waitUntil "release picker batch" timeout (fun () -> not (Directory.Exists queued))
        Assert.True(File.Exists ordinary)
        Assert.Equal(expected, sha (Path.Combine(b.ReceiveDirectory, "picked.bin")))
    }

[<Fact>]
let ``shared folders: permissions, browsing, download and upload`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let share = Path.Combine(dirB.Path, "share")
        writeRandom (Path.Combine(share, "docs", "report.pdf")) 50_000 |> ignore
        writeRandom (Path.Combine(share, "docs", "old", "v1.pdf")) 1234 |> ignore
        writeRandom (Path.Combine(share, "top.txt")) 10 |> ignore
        let folder = b.Folders.Add(share, "Общая", access = FolderAccess.DevicePermissions)

        // Default permissions: no browsing.
        let! denied = a.Transfers.GetRootsAsync b.Id
        Assert.Empty denied

        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.BrowseFiles)
        let! roots = a.Transfers.GetRootsAsync b.Id
        let root = Assert.Single roots
        Assert.Equal("Общая", root.Name)
        Assert.False root.Writable

        let! top = a.Transfers.ListAsync(b.Id, root.Id, "")
        Assert.Equal<string list>([ "docs"; "top.txt" ], top.Entries |> List.map (fun e -> e.Name))
        let! docs = a.Transfers.ListAsync(b.Id, root.Id, "docs")
        Assert.Equal<string list>([ "old"; "report.pdf" ], docs.Entries |> List.map (fun e -> e.Name))
        let! escape = Assert.ThrowsAsync<RpcException>(fun () -> a.Transfers.ListAsync(b.Id, root.Id, "../..") :> Task)
        Assert.Equal(RpcStatus.Failed, escape.Status)
        let! unknown = Assert.ThrowsAsync<RpcException>(fun () -> a.Transfers.ListAsync(b.Id, "nope", "") :> Task)
        Assert.Equal(RpcStatus.Failed, unknown.Status)

        // Download a folder: B sends it, A accepts because it asked.
        let! downloadId = a.Transfers.DownloadAsync(b.Id, root.Id, [ "docs" ])
        let! state = waitFinished b downloadId
        Assert.Equal(Completed, state)
        do! waitState a downloadId Completed
        Assert.Equal(sha (Path.Combine(share, "docs", "old", "v1.pdf")), sha (Path.Combine(a.ReceiveDirectory, "docs", "old", "v1.pdf")))

        // Upload into a read-only folder, then with permission into a writable one.
        let upload = writeRandom (Path.Combine(dirA.Path, "up", "new.bin")) 4096
        let! refused = a.Transfers.UploadAsync(b.Id, root.Id, "docs", [ upload ])
        let! refusedState = waitFinished a refused
        Assert.True(match refusedState with | Failed _ -> true | _ -> false)

        b.Folders.SetWritable(folder.Id, true)
        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.BrowseFiles ||| Permission.WriteFiles)
        let! uploaded = a.Transfers.UploadAsync(b.Id, root.Id, "docs", [ upload ])
        let! uploadState = waitFinished a uploaded
        Assert.Equal(Completed, uploadState)
        Assert.Equal(sha upload, sha (Path.Combine(share, "docs", "new.bin")))

        // A crafted target outside the folder is refused by the receiver.
        let offer =
            { TransferId = Guid.NewGuid()
              Target = Shared(root.Id, "../..")
              Entries = [ { Path = "evil.txt"; Size = 1L } ] }
        let! reply = a.Node.CallAsync(b.Id, FileMethods.Offer, Files.encodeOffer offer)
        match Files.decodeReply (ReadOnlyMemory reply) with
        | Ok r -> Assert.False r.Accepted
        | Error e -> failwith e
    }

[<Fact>]
let ``folder audiences are enforced for listing files and subfolders`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use dirC = new TestDirectory()
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        use! c = startedApp (new TestApp(dirC.Path, "C"))
        let! _ = pairApps b a
        let! _ = pairApps b c
        let allPath = Path.Combine(dirB.Path, "for-all")
        let privatePath = Path.Combine(dirB.Path, "selected")
        writeRandom (Path.Combine(allPath, "common.txt")) 10 |> ignore
        writeRandom (Path.Combine(privatePath, "sub", "only-for-a.txt")) 20 |> ignore
        let shared = b.Folders.Add(allPath, access = FolderAccess.AllPaired)
        let selected = b.Folders.Add(privatePath)
        b.Folders.SetAccess(selected.Id, FolderAccess.SelectedDevices(Set.singleton a.Id))
        let reopened = SharedFolderStore(Path.Combine(dirB.Path, "shared-folders.json"))
        Assert.Equal(FolderAccess.SelectedDevices(Set.singleton a.Id), (reopened.TryFind selected.Id).Value.Access)
        let! rootsA = a.Transfers.GetRootsAsync b.Id
        let! rootsC = c.Transfers.GetRootsAsync b.Id
        Assert.Equal<string list>([ shared.Id; selected.Id ], rootsA |> List.map (fun folder -> folder.Id))
        Assert.Equal(shared.Id, (Assert.Single rootsC).Id)
        let! contents = a.Transfers.ListAsync(b.Id, selected.Id, "")
        Assert.True((Assert.Single contents.Entries).IsDirectory)
        let! sub = a.Transfers.ListAsync(b.Id, selected.Id, "sub")
        Assert.Equal("only-for-a.txt", (Assert.Single sub.Entries).Name)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> c.Transfers.ListAsync(b.Id, selected.Id, "sub") :> Task)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () ->
            c.Transfers.DownloadAsync(b.Id, selected.Id, [ "sub/only-for-a.txt" ]) :> Task)
        b.Folders.SetWritable(selected.Id, true)
        b.Node.SetPermissions(c.Id, Permission.defaults ||| Permission.BrowseFiles ||| Permission.WriteFiles)
        let offer =
            { TransferId = Guid.NewGuid()
              Target = Shared(selected.Id, "sub")
              Entries = [ { Path = "new.txt"; Size = 0L } ] }
        let! reply = c.Node.CallAsync(b.Id, FileMethods.Offer, Files.encodeOffer offer)
        match Files.decodeReply (ReadOnlyMemory reply) with
        | Ok result -> Assert.False result.Accepted
        | Error error -> failwith error
        b.Folders.SetAccess(selected.Id, FolderAccess.SelectedDevices Set.empty)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> a.Transfers.ListAsync(b.Id, selected.Id, "") :> Task)
        ()
    }

[<Fact>]
let ``hostile entry names are cleaned on the receiver`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, b = paired dirA dirB
        use _a = a
        use _b = b
        let offer =
            { TransferId = Guid.NewGuid()
              Target = Inbox
              Entries =
                [ { Path = "../../escape.txt"; Size = 0L }
                  { Path = "/etc/passwd"; Size = 0L }
                  { Path = "CON"; Size = 0L }
                  { Path = @"C:\Windows\win.ini"; Size = 0L } ] }
        let! reply = a.Node.CallAsync(b.Id, FileMethods.Offer, Files.encodeOffer offer)
        match Files.decodeReply (ReadOnlyMemory reply) with
        | Ok r ->
            Assert.True(r.Accepted, r.Reason)
            Assert.Equal<int64 list>([ 0L; 0L; 0L; 0L ], r.Offsets)
        | Error e -> failwith e
        let info = (transfer b offer.TransferId).Value
        Assert.Equal(Some b.ReceiveDirectory, info.Location)
        // Nothing can be planned outside the receive folder: the parent folder stays clean.
        Assert.False(File.Exists(Path.Combine(dirB.Path, "escape.txt")))
    }

[<Fact>]
let ``a file crosses a lossy, slow link intact`` () =
    // Mild on purpose: with jitter (reordering) or more loss NetSync's reliable channel slows down a lot
    // (measurements in docs/PLAN.md, NetSync backlog).
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let sim () = NetSync.Transports.Simulation.NetworkSimulation(LatencyMs = 20, JitterMs = 0, LossRate = 0.01, Seed = 11)
        use! a = startedApp (new TestApp(dirA.Path, "A", sim ()))
        use! b = startedApp (new TestApp(dirB.Path, "B", sim ()))
        let! _ = pairApps a b
        let file = writeRandom (Path.Combine(dirA.Path, "lossy.bin")) (1024 * 1024)
        let! id = a.Transfers.SendAsync(b.Id, [ file ])
        let! state = waitFinished a id
        Assert.Equal(Completed, state)
        Assert.Equal(sha file, sha (Path.Combine(b.ReceiveDirectory, "lossy.bin")))
    }

[<Fact>]
let ``without the shared folders plugin only ordinary file transfers are available`` () =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        use! a = startedApp (new TestApp(dirA.Path, "A"))
        use! b = startedApp (new TestApp(dirB.Path, "B", enableSharedFolders = false))
        let! _ = pairApps a b
        b.Node.SetPermissions(a.Id, Permission.defaults ||| Permission.BrowseFiles ||| Permission.WriteFiles)
        let capabilities = (a.Node.TryGetSession b.Id).Value.PeerInfo.Value.Capabilities
        Assert.Contains("files/1", capabilities)
        Assert.DoesNotContain("shared-folders/1", capabilities)
        let! error = Assert.ThrowsAsync<RpcException>(fun () -> a.Transfers.GetRootsAsync b.Id :> Task)
        Assert.Equal(RpcStatus.UnknownMethod, error.Status)

        let file = writeRandom (dirA.File "sample.txt") 64
        let! id = a.Transfers.SendAsync(b.Id, [ file ])
        do! waitState b id Completed
        Assert.Equal(sha file, sha (Path.Combine(b.ReceiveDirectory, "sample.txt")))
    }

[<Fact>]
let ``reusable send buffer preserves the files v1 wire format and truncates the final chunk`` () =
    let id = Guid.NewGuid()
    for index in [0; 127; 128; Files.MaxEntries - 1] do
        let chunks = Files.ChunkBuffer(id, index)
        let struct (first, _) = chunks.Prepare(0L, Files.ChunkSize)
        let struct (second, full) = chunks.Prepare(11L, Files.ChunkSize)
        Assert.Same(first, second)
        full.Span.Fill 7uy
        Assert.Equal<byte[]>(Files.encodeChunk id index 11L (ReadOnlySpan(full.ToArray())), second)
        let offset = int64 Int32.MaxValue + 987L
        let struct (last, tail) = chunks.Prepare(offset, 3)
        tail.Span.Fill 9uy
        Assert.Equal<byte[]>(Files.encodeChunk id index offset (ReadOnlySpan [|9uy;9uy;9uy|]), last)

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``crash recovery retains verified files even if the completion journal is unavailable`` (blocked: bool) =
    task {
        use dirA = new TestDirectory()
        use dirB = new TestDirectory()
        let! a, receiver = paired dirA dirB
        use _a = a
        let id = Guid.NewGuid()
        let entries = [ for i in 0..2 -> { Path = $"file{i}.bin"; Size = 3L } ]
        let offer = Files.encodeOffer { TransferId = id; Target = Inbox; Entries = entries }
        let status (b: TestApp) =
            task {
                let! reply = a.Node.CallAsync(b.Id, FileMethods.Offer, offer)
                match Files.decodeReply (ReadOnlyMemory reply) with
                | Ok info when info.Accepted -> return info.Offsets
                | other -> return failwith $"Offer failed {other}"
            }
        let! initial = status receiver
        Assert.Equal<int64 list>([0L; 0L; 0L], initial)
        let incoming = dirB.File "transfers/incoming"
        let path = Directory.GetFiles(incoming, "*.json") |> Array.exactlyOne
        let original = File.ReadAllBytes path
        let created = (transfer receiver id).Value.CreatedAt.UtcTicks
        let markers = Path.ChangeExtension(path, $"{created}.done") |> nonNull
        if blocked then Directory.CreateDirectory markers |> ignore
        let session = (a.Node.TryGetSession receiver.Id).Value
        let send i =
            task {
                let bytes = [|1uy;2uy;3uy|]
                do! session.SendOn(Channels.Bulk, Files.encodeChunk id i 0L (ReadOnlySpan bytes))
                do! session.SendOn(Channels.Bulk, Files.encodeFileEnd id i (SHA256.HashData bytes))
            }
        do! send 0
        do! send 1
        // The disk worker handles packets in order. A byte of the third file means both
        // earlier completions have been persisted, even if the journal could not open.
        do! session.SendOn(Channels.Bulk, Files.encodeChunk id 2 0L (ReadOnlySpan [|1uy|]))
        do! waitUntil "two completions and a prefix" timeout (fun () -> (transfer receiver id).Value.DoneBytes = 7L)
        let persisted = File.ReadAllBytes path
        if not blocked then
            Assert.Equal<byte[]>(original, persisted)
            Assert.Equal(2L, FileInfo(markers).Length)
        do! (receiver :> IAsyncDisposable).DisposeAsync()
        // Simulate an interrupted process before graceful shutdown saved the full manifest.
        File.WriteAllBytes(path, persisted)
        if blocked then Directory.Delete markers
        else File.Delete(Path.Combine(receiver.ReceiveDirectory, "file1.bin"))
        use! b = startedApp (new TestApp(dirB.Path, "B"))
        a.Node.AddEndPoint(b.Id, b.EndPoint)
        do! waitUntil "reconnected" timeout (fun () -> a.Node.Status b.Id = Online && b.Node.Status a.Id = Online)
        let! resumed = status b
        let second = if blocked then ResumeOffset.Done else 0L
        Assert.Equal<int64 list>([ResumeOffset.Done; second; 1L], resumed)
        Assert.Equal((if blocked then 7L else 4L), (transfer b id).Value.DoneBytes)
        do! b.Transfers.CancelAsync id
        Assert.Empty(Directory.GetFiles incoming)
    }
