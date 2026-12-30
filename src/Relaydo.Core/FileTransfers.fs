namespace Relaydo.Core

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Relaydo.Protocol

type TransferDirection =
    | Sending
    | Receiving

type TransferState =
    /// Queued or interrupted: continues when the device is online.
    | Waiting
    | Running
    | Completed
    | Failed of reason: string
    | Cancelled

/// A transfer as shown to the user.
type TransferInfo =
    { Id: Guid
      PeerId: string
      Direction: TransferDirection
      /// "photo.jpg" or "Photos (+12)".
      Title: string
      FileCount: int
      TotalBytes: int64
      DoneBytes: int64
      State: TransferState
      /// Receiving: the folder the files go to.
      Location: string option
      CreatedAt: DateTimeOffset }

type internal OutgoingFile =
    { Source: string
      Path: string
      Size: int64 }

type internal Outgoing =
    { Id: Guid
      PeerId: string
      Target: TransferTarget
      Files: OutgoingFile list
      CreatedAt: DateTimeOffset
      mutable State: TransferState
      mutable Done: int64
      mutable Cancel: CancellationTokenSource | null }

type internal IncomingFile =
    { Path: string
      Size: int64
      mutable Final: string
      mutable Done: bool }

type internal Incoming =
    { Id: Guid
      PeerId: string
      Target: TransferTarget option
      /// Folder the entries are placed in.
      Location: string
      /// Hidden folder with the partial files, inside Location (same volume: the final move is a rename).
      Staging: string
      Files: IncomingFile[]
      CreatedAt: DateTimeOffset
      mutable State: TransferState
      mutable Received: int64
      /// SHA-256 state of partial files at the moment of the offer, by entry index.
      Prefix: Dictionary<int, IncrementalHash>
      mutable Worker: IncomingWorker option }

/// Writes the frames of one transfer from one session to disk, off the network thread.
/// The queue is bounded: when the disk is slower than the network, the network thread waits and the
/// sender's window fills up.
and [<Sealed>] internal IncomingWorker(transfer: Incoming, session: Session, needed: Set<int>, log: ILogger, checkpoint: string, persist: unit -> unit) =
    let queue =
        Channel.CreateBounded<struct (BulkFrame * byte[])>(
            BoundedChannelOptions(256, FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false)
        )
    // The NetSync receive memory expires when its callback returns. Keep a pooled
    // copy of the body only until the single writer finishes (or drops) the frame.
    let release (rental: byte[]) =
        if rental.Length > 0 then ArrayPool<byte>.Shared.Return(rental, clearArray = true)

    let mutable remaining = needed.Count
    let mutable useMarkers = transfer.Files.Length > 1
    let markers = lazy (new FileStream(checkpoint, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1))
    let results = System.Collections.Concurrent.ConcurrentDictionary<int, FileResult>()
    let allEnded = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable current = -1
    let mutable stream: FileStream | null = null
    let mutable hash: IncrementalHash | null = null
    let mutable expected = 0L
    let mutable broken = false
    let mutable discarding = 0
    let mutable lastActivity = Environment.TickCount64

    let partOf (index: int) = Path.Combine(transfer.Staging, $"{index}.part")

    let closeStream () =
        match stream with
        | null -> ()
        | s ->
            stream <- null
            try
                try s.Flush(true)
                finally s.Dispose()
            with ex ->
                broken <- true
                log.LogWarning(ex, "Transfer {Id}: flush failed", transfer.Id)

    let record (index: int) (result: FileResult) =
        if results.TryAdd(index, result) then
            remaining <- remaining - 1
            if remaining = 0 then allEnded.TrySetResult() |> ignore

    let openEntry (index: int) =
        closeStream ()
        if current >= 0 then
            record current FileResult.Incomplete
            if not (isNull hash) then (nonNull hash).Dispose()
            hash <- null
        current <- index
        broken <- false
        let file = transfer.Files[index]
        let part = partOf index
        // The channel already buffers complete 64 KiB frames. A second 64 KiB stream
        // buffer per file is wasteful for folders full of small documents.
        let s = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1)
        stream <- s
        match transfer.Prefix.TryGetValue index with
        | true, prefix ->
            hash <- prefix
            transfer.Prefix.Remove index |> ignore
            expected <- s.Length
        | _ ->
            hash <- IncrementalHash.CreateHash HashAlgorithmName.SHA256
            if s.Length <> 0L then s.SetLength 0L
            expected <- 0L
        s.Position <- expected
        if expected > file.Size then broken <- true

    let finishEntry (index: int) (sha: byte[]) =
        let file = transfer.Files[index]
        let planned = file.Final
        let h = hash
        closeStream ()
        current <- -1
        let part = partOf index
        let result =
            if broken || isNull h then
                FileResult.WriteFailed
            elif expected <> file.Size then
                FileResult.Incomplete
            else
                let actual = (nonNull h).GetHashAndReset()
                if not (CryptographicOperations.FixedTimeEquals(ReadOnlySpan actual, ReadOnlySpan sha)) then
                    log.LogWarning("Transfer {Id}: SHA-256 of {Path} differs; the file will be sent again", transfer.Id, file.Path)
                    try File.Delete part with _ -> ()
                    FileResult.HashMismatch
                else
                    try
                        let dir = Path.GetDirectoryName file.Final |> nonNull
                        Directory.CreateDirectory dir |> ignore
                        if File.Exists file.Final || Directory.Exists file.Final then
                            file.Final <- Path.Combine(dir, SafePath.uniqueName dir (Path.GetFileName file.Final |> nonNull) (fun _ -> false))
                        File.Move(part, file.Final)
                        file.Done <- true
                        FileResult.Ok
                    with ex ->
                        log.LogWarning(ex, "Transfer {Id}: cannot place {Path}", transfer.Id, file.Final)
                        FileResult.WriteFailed
        (match h with
         | null -> ()
         | h -> h.Dispose())
        hash <- null
        if result <> FileResult.Ok && result <> FileResult.HashMismatch then
            // Keep what arrived for the next attempt only when it is a clean prefix.
            if broken then try File.Delete part with _ -> ()
        if result = FileResult.Ok then
            // A one-byte completion marker replaces a full manifest rewrite per file.
            // Keep the full checkpoint if a late name conflict changed the destination.
            if file.Final <> planned || not useMarkers then persist ()
            else
                try
                    markers.Value.Position <- int64 index
                    markers.Value.WriteByte 1uy
                with ex ->
                    // The next full snapshot includes any entries completed while storage
                    // was unavailable. A later connection will try the journal again.
                    useMarkers <- false
                    log.LogWarning(ex, "Transfer {Id}: cannot mark file complete", transfer.Id)
                    persist ()
        record index result

    let handle (frame: BulkFrame) =
        Volatile.Write(&lastActivity, Environment.TickCount64)
        match frame with
        | Chunk(_, index, offset, data) ->
            if index <> current then openEntry index
            if not broken then
                if offset <> expected || expected + int64 data.Length > transfer.Files[index].Size then
                    log.LogWarning("Transfer {Id}: chunk of entry {Index} at {Offset}, expected {Expected}", transfer.Id, index, offset, expected)
                    broken <- true
                else
                    (nonNull stream).Write(data.Span)
                    (nonNull hash).AppendData(data.Span)
                    expected <- expected + int64 data.Length
                    Interlocked.Add(&transfer.Received, int64 data.Length) |> ignore
        | FileEnd(_, index, sha) ->
            if index <> current then openEntry index
            finishEntry index sha

    let run () : Task =
        task {
            try
                try
                    let mutable go = true
                    while go do
                        let! more = queue.Reader.WaitToReadAsync()
                        if not more then
                            go <- false
                        else
                            let mutable item = Unchecked.defaultof<struct (BulkFrame * byte[])>
                            while queue.Reader.TryRead(&item) do
                                let struct (frame, rental) = item
                                try
                                    try
                                        let index = match frame with | Chunk(_, i, _, _) | FileEnd(_, i, _) -> i
                                        if Volatile.Read(&discarding) = 0 && not (results.ContainsKey index) then handle frame
                                    with ex ->
                                        log.LogWarning(ex, "Transfer {Id}: write failed", transfer.Id)
                                        broken <- true
                                finally release rental
                with ex -> log.LogError(ex, "Transfer {Id}: worker failed", transfer.Id)
            finally
                queue.Writer.TryComplete() |> ignore
                let mutable pending = Unchecked.defaultof<struct (BulkFrame * byte[])>
                while queue.Reader.TryRead(&pending) do
                    let struct (_, rental) = pending
                    release rental
                if markers.IsValueCreated then
                    try markers.Value.Dispose()
                    with ex ->
                        log.LogWarning(ex, "Transfer {Id}: cannot close completion markers", transfer.Id)
                        persist ()
                closeStream ()
                match hash with
                | null -> ()
                | h -> h.Dispose()
                hash <- null
                allEnded.TrySetResult() |> ignore
        }

    let completion = Task.Run(Func<Task>(run))

    do if needed.IsEmpty then allEnded.TrySetResult() |> ignore

    member _.Session = session

    /// Discards queued frames while the sender is being notified of cancellation.
    member _.DiscardPendingFrames() = Volatile.Write(&discarding, 1)

    /// Called on the network thread; waits while the queue is full. False once the worker stopped.
    member _.Enqueue(frame: BulkFrame) : bool =
        let index = match frame with | Chunk(_, i, _, _) | FileEnd(_, i, _) -> i
        if not (needed.Contains index) || Volatile.Read(&discarding) <> 0 then false
        else
            let struct (_, rental) as item =
                match frame with
                | FileEnd _ -> struct (frame, Array.empty<byte>)
                | Chunk(id, i, offset, data) ->
                    let buffer = ArrayPool<byte>.Shared.Rent(data.Length)
                    data.Span.CopyTo(buffer.AsSpan())
                    struct (Chunk(id, i, offset, ReadOnlyMemory(buffer, 0, data.Length)), buffer)
            try
                if not (queue.Writer.TryWrite item) then
                    queue.Writer.WriteAsync(item).AsTask().GetAwaiter().GetResult()
                true
            with _ ->
                release rental
                false

    /// Waits until every needed entry ended, or until no frame came for `idle`.
    member _.WaitEndedAsync(idle: TimeSpan, ct: CancellationToken) : Task =
        task {
            while not allEnded.Task.IsCompleted && Environment.TickCount64 - Volatile.Read(&lastActivity) < int64 idle.TotalMilliseconds do
                try
                    do! allEnded.Task.WaitAsync(TimeSpan.FromSeconds 1.0, ct)
                with :? TimeoutException ->
                    ()
        }

    member _.Result(index: int) : FileResult option =
        match results.TryGetValue index with
        | true, r -> Some r
        | _ -> None

    /// Stops accepting frames and closes the open file (what arrived stays for resuming).
    member _.StopAsync() : Task =
        queue.Writer.TryComplete() |> ignore
        completion

/// Sending and receiving files and folders, browsing shared folders of other devices.
/// Transfers survive disconnects and restarts: the sender re-offers with the same id and the receiver
/// answers with how much of each file it already has. Every file is checked with SHA-256.
[<Sealed>]
type TransferService
    (
        node: Node,
        initialFolders: SharedFolderStore option,
        dataDirectory: string,
        receiveDirectory: unit -> string,
        loggerFactory: ILoggerFactory
    ) =
    static let offerTimeout = TimeSpan.FromMinutes 10.0
    static let idleTimeout = TimeSpan.FromSeconds 60.0
    static let maxAttempts = 3
    static let keepFinished = 50
    static let stagingPrefix = ".relaydo-"

    let log = loggerFactory.CreateLogger "Relaydo.Files"
    let mutable stopping = false
    let gate = obj ()
    let changed = Event<unit>()
    let finished = Event<TransferInfo>()
    let outgoing = Dictionary<Guid, Outgoing>()
    let incoming = Dictionary<Guid, Incoming>()
    let activeOffers = Dictionary<Guid, SemaphoreSlim * int>()
    /// Finished transfers, newest first (for the list on screen).
    let history = ResizeArray<TransferInfo>()
    /// Peers whose outgoing queue is being sent.
    let pumping = Dictionary<string, bool>()
    /// fs.download tokens we issued: token (hex) -> peer, destination, expiry.
    let pendingDownloads = Dictionary<string, struct (string * string * DateTimeOffset)>()
    let mutable lastProgressEvent = DateTimeOffset.MinValue

    let mutable sharedFolders: SharedFolderStore option = None

    let requireSharedFolders () =
        if sharedFolders.IsNone then invalidOp "Плагин общих папок выключен"

    let transfersDir = Path.Combine(dataDirectory, "transfers")
    let pickedDirectory = Path.Combine(transfersDir, "picked")

    // Each picker invocation owns a separate batch. Queued batches survive restarts.
    let pickedBatch (source: string) =
        if source.StartsWith(pickedDirectory + string Path.DirectorySeparatorChar, StringComparison.Ordinal) then
            let name = Path.GetRelativePath(pickedDirectory, source).Split(Path.DirectorySeparatorChar)[0]
            match Guid.TryParseExact(name, "N") with
            | true, _ -> Some(Path.Combine(pickedDirectory, name))
            | _ -> None
        else None

    let releaseBatches (batches: string seq) =
        for path in Seq.distinct batches do
            try
                if Directory.Exists path then Directory.Delete(path, true)
            with ex -> log.LogWarning(ex, "Could not remove outgoing batch")

    let outgoingFile = Path.Combine(transfersDir, "outgoing.json")
    let incomingDir = Path.Combine(transfersDir, "incoming")

    let fire (e: Event<'T>) (value: 'T) =
        try e.Trigger value
        with ex -> log.LogError(ex, "Transfer event handler failed")

    let changedNow () = fire changed ()

    let progress () =
        let now = DateTimeOffset.Now
        if now - lastProgressEvent > TimeSpan.FromMilliseconds 250.0 then
            lastProgressEvent <- now
            changedNow ()

    let title (paths: string list) =
        let tops = paths |> List.map (fun p -> p.Split('/').[0]) |> List.distinct
        match tops, paths with
        | [ single ], [ _ ] -> single
        | [ single ], _ -> $"{single} ({paths.Length} файлов)"
        | first :: rest, _ -> $"{first} (+{rest.Length})"
        | [], _ -> "—"

    let infoOfOutgoing (o: Outgoing) =
        { Id = o.Id
          PeerId = o.PeerId
          Direction = Sending
          Title = title (o.Files |> List.map (fun f -> f.Path))
          FileCount = o.Files.Length
          TotalBytes = o.Files |> List.sumBy (fun f -> f.Size)
          DoneBytes = Interlocked.Read(&o.Done)
          State = o.State
          Location = None
          CreatedAt = o.CreatedAt }

    let infoOfIncoming (i: Incoming) =
        { Id = i.Id
          PeerId = i.PeerId
          Direction = Receiving
          Title = title (i.Files |> Array.map (fun f -> f.Path) |> List.ofArray)
          FileCount = i.Files.Length
          TotalBytes = i.Files |> Array.sumBy (fun f -> f.Size)
          DoneBytes = Interlocked.Read(&i.Received)
          State = i.State
          Location = Some i.Location
          CreatedAt = i.CreatedAt }

    /// Caller holds the gate.
    let addHistory (info: TransferInfo) =
        history.Insert(0, info)
        if history.Count > keepFinished then history.RemoveAt(history.Count - 1)

    // ------------------------------------------------------------ persistence

    let targetToJson (t: TransferTarget) =
        let o = JsonObject()
        match t with
        | Inbox -> o["kind"] <- JsonValue.Create "inbox"
        | Requested token ->
            o["kind"] <- JsonValue.Create "requested"
            o["token"] <- JsonValue.Create(Convert.ToBase64String token)
        | Shared(root, dir) ->
            o["kind"] <- JsonValue.Create "shared"
            o["root"] <- JsonValue.Create root
            o["dir"] <- JsonValue.Create dir
        o

    let targetOfJson (o: JsonObject) =
        match Json.str o "kind" with
        | Some "requested" -> Json.str o "token" |> Option.map (fun t -> Requested(Convert.FromBase64String t))
        | Some "shared" ->
            match Json.str o "root", Json.str o "dir" with
            | Some r, Some d -> Some(Shared(r, d))
            | _ -> None
        | Some "inbox" -> Some Inbox
        | _ -> None

    /// Caller holds the gate.
    let saveOutgoing () =
        let root = JsonObject()
        root["version"] <- JsonValue.Create 1
        root["transfers"] <-
            Json.ofObjects (
                outgoing.Values
                |> Seq.filter (fun o -> o.State = Waiting || o.State = Running)
                |> Seq.map (fun o ->
                    let x = JsonObject()
                    x["id"] <- JsonValue.Create(o.Id.ToString "N")
                    x["peer"] <- JsonValue.Create o.PeerId
                    x["target"] <- targetToJson o.Target
                    x["createdAt"] <- Json.timeValue o.CreatedAt
                    x["files"] <-
                        Json.ofObjects (
                            o.Files
                            |> List.map (fun f ->
                                let fo = JsonObject()
                                fo["source"] <- JsonValue.Create f.Source
                                fo["path"] <- JsonValue.Create f.Path
                                fo["size"] <- JsonValue.Create f.Size
                                fo)
                        )
                    x)
            )
        try Json.save outgoingFile root
        with ex -> log.LogWarning(ex, "Cannot save the outgoing transfer queue")

    let loadOutgoing () =
        match Json.tryLoad outgoingFile with
        | None -> ()
        | Some root ->
            for x in Json.array root "transfers" do
                let files =
                    Json.array x "files"
                    |> List.choose (fun f ->
                        match Json.str f "source", Json.str f "path", Json.int64 f "size" with
                        | Some s, Some p, Some n -> Some { Source = s; Path = p; Size = n }
                        | _ -> None)
                let target = x["target"] |> function | :? JsonObject as t -> targetOfJson t | _ -> None
                match Json.guid x "id", Json.str x "peer", target with
                | Some id, Some peer, Some target when not files.IsEmpty ->
                    outgoing[id] <-
                        { Id = id
                          PeerId = peer
                          Target = target
                          Files = files
                          CreatedAt = Json.time x "createdAt" |> Option.defaultValue DateTimeOffset.Now
                          State = Waiting
                          Done = 0L
                          Cancel = null }
                | _ -> ()

    let incomingFileOf (id: Guid) = Path.Combine(incomingDir, id.ToString "N" + ".json")

    // Keep progress under the application's private directory. Bind markers to a
    // local creation time too, so a later offer reusing an id starts with a clean slate.
    let checkpointOf id (created: DateTimeOffset) =
        Path.ChangeExtension(incomingFileOf id, $"{created.UtcTicks}.done") |> nonNull

    let restoreCompletions id created (files: IncomingFile[]) =
        let path = checkpointOf id created
        if File.Exists path then
            try
                use markers = File.OpenRead path
                for file in files do
                    if markers.ReadByte() = 1 && not file.Done then
                        let final = FileInfo file.Final
                        file.Done <- final.Exists && final.Length = file.Size
            with ex -> log.LogWarning(ex, "Cannot load file completion markers for {Id}", id)

    let writeIncoming (i: Incoming) =
        let x = JsonObject()
        x["id"] <- JsonValue.Create(i.Id.ToString "N")
        x["peer"] <- JsonValue.Create i.PeerId
        i.Target |> Option.iter (fun target -> x["target"] <- targetToJson target)
        x["location"] <- JsonValue.Create i.Location
        x["staging"] <- JsonValue.Create i.Staging
        x["createdAt"] <- Json.timeValue i.CreatedAt
        x["files"] <-
            Json.ofObjects (
                i.Files
                |> Array.map (fun f ->
                    let fo = JsonObject()
                    fo["path"] <- JsonValue.Create f.Path
                    fo["size"] <- JsonValue.Create f.Size
                    fo["final"] <- JsonValue.Create f.Final
                    fo["done"] <- JsonValue.Create f.Done
                    fo)
            )
        try Json.save (incomingFileOf i.Id) x
        with ex -> log.LogWarning(ex, "Cannot save incoming transfer {Id}", i.Id)

    let saveIncoming (i: Incoming) =
        lock gate (fun () ->
            match incoming.TryGetValue i.Id with
            | true, current when obj.ReferenceEquals(current, i) -> writeIncoming i
            | _ -> ())

    let deleteStaging (i: Incoming) =
        try
            if Directory.Exists i.Staging then Directory.Delete(i.Staging, true)
        with ex -> log.LogDebug("Cannot delete {Staging}: {Error}", i.Staging, ex.Message)

    let forgetIncoming (i: Incoming) =
        try File.Delete(incomingFileOf i.Id) with _ -> ()
        try File.Delete(checkpointOf i.Id i.CreatedAt) with _ -> ()
        deleteStaging i
        for KeyValue(_, h) in i.Prefix do
            h.Dispose()
        i.Prefix.Clear()

    let loadIncoming () =
        if Directory.Exists incomingDir then
            for file in Directory.EnumerateFiles(incomingDir, "*.json") do
                match Json.tryLoad file with
                | Some x ->
                    let files =
                        Json.array x "files"
                        |> List.choose (fun f ->
                            match Json.str f "path", Json.int64 f "size", Json.str f "final" with
                            | Some p, Some n, Some final ->
                                Some
                                    { Path = p
                                      Size = n
                                      Final = final
                                      Done = Json.bool f "done" |> Option.defaultValue false }
                            | _ -> None)
                        |> Array.ofList
                    match Json.guid x "id", Json.str x "peer", Json.str x "location", Json.str x "staging" with
                    | Some id, Some peer, Some location, Some staging when files.Length > 0 ->
                        let created = Json.time x "createdAt" |> Option.defaultValue DateTimeOffset.Now
                        restoreCompletions id created files
                        let i =
                            { Id = id
                              PeerId = peer
                              Target = match x["target"] with | :? JsonObject as target -> targetOfJson target | _ -> None
                              Location = location
                              Staging = staging
                              Files = files
                              CreatedAt = created
                              State = Waiting
                              Received = files |> Array.sumBy (fun f -> if f.Done then f.Size else 0L)
                              Prefix = Dictionary()
                              Worker = None }
                        if DateTimeOffset.Now - created > TimeSpan.FromDays 7.0 then
                            log.LogInformation("Dropping abandoned incoming transfer {Id}", id)
                            forgetIncoming i
                        else
                            incoming[id] <- i
                    | _ -> try File.Delete file with _ -> ()
                | None -> ()

    // ------------------------------------------------------------ local files to send

    /// Expands the files and folders the user picked. Folder links are not followed.
    let expandLocal (paths: string list) : OutgoingFile list =
        let acc = ResizeArray<OutgoingFile>()
        let add (f: FileInfo) (entry: string) =
            if acc.Count >= Files.MaxEntries then invalidOp $"Не больше {Files.MaxEntries} файлов за одну передачу"
            acc.Add { Source = f.FullName; Path = entry; Size = f.Length }
        let rec walk (dir: DirectoryInfo) (prefix: string) =
            let entries =
                try dir.EnumerateFileSystemInfos() |> Array.ofSeq
                with :? UnauthorizedAccessException -> [||]
            for e in entries do
                match e with
                | :? DirectoryInfo as d when isNull d.LinkTarget -> walk d (prefix + d.Name + "/")
                | :? FileInfo as f when isNull f.LinkTarget -> add f (prefix + f.Name)
                | :? FileInfo as f ->
                    match f.ResolveLinkTarget true with
                    | :? FileInfo as t when t.Exists -> add (FileInfo t.FullName) (prefix + f.Name)
                    | _ -> ()
                | _ -> ()
        for p in paths do
            let full = Path.GetFullPath p
            if File.Exists full then add (FileInfo full) (Path.GetFileName full |> nonNull)
            elif Directory.Exists full then
                let d = DirectoryInfo full
                let name = match d.Name with | "" -> "folder" | n -> n
                walk d (name + "/")
            else invalidArg (nameof paths) $"Не найдено: {full}"
        if acc.Count = 0 then invalidOp "В выбранных папках нет файлов"
        List.ofSeq acc

    // ------------------------------------------------------------ sending

    let finishOutgoing (o: Outgoing) (state: TransferState) =
        let info =
            lock gate (fun () ->
                o.State <- state
                outgoing.Remove o.Id |> ignore
                saveOutgoing ()
                let info = infoOfOutgoing o
                addHistory info
                info)
        o.Files |> Seq.choose (fun file -> pickedBatch file.Source) |> releaseBatches
        match state with
        | Completed -> log.LogInformation("Sent {Title} to {Peer}", info.Title, o.PeerId)
        | Failed reason -> log.LogWarning("Sending {Title} to {Peer} failed: {Reason}", info.Title, o.PeerId, reason)
        | _ -> ()
        changedNow ()
        fire finished info

    /// Sends one file from its offset; returns when the FileEnd frame is queued.
    let sendFile (s: Session) (o: Outgoing) (index: int) (file: OutgoingFile) (offset: int64) (ct: CancellationToken) =
        task {
            let info = FileInfo file.Source
            if not info.Exists || info.Length <> file.Size then
                raise (InvalidDataException $"Файл изменился или удалён: {file.Path}")
            use stream =
                new FileStream(
                    file.Source,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite ||| FileShare.Delete,
                    1,
                    FileOptions.Asynchronous ||| FileOptions.SequentialScan
                )
            use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
            let chunks = Files.ChunkBuffer(o.Id, index)
            let mutable position = 0L
            while position < file.Size do
                ct.ThrowIfCancellationRequested()
                // Hash an existing prefix without resending it. Stop exactly at the resume
                // offset even if the previous session ended halfway through a chunk.
                let send = position >= offset
                let limit = if send then file.Size else offset
                let n = int (min (int64 Files.ChunkSize) (limit - position))
                let struct (packet, body) = chunks.Prepare(position, n)
                try
                    do! stream.ReadExactlyAsync(body, ct)
                with :? EndOfStreamException ->
                    raise (InvalidDataException $"Файл изменился: {file.Path}")
                hash.AppendData(body.Span)
                if send then
                    do! s.SendOn(Channels.Bulk, packet)
                    Interlocked.Add(&o.Done, int64 n) |> ignore
                    progress ()
                position <- position + int64 n
            do! s.SendOn(Channels.Bulk, Files.encodeFileEnd o.Id index (hash.GetHashAndReset()))
        }

    /// One attempt over one session. Ok true: done; Ok false: some files must be sent again.
    let attempt (s: Session) (o: Outgoing) (ct: CancellationToken) : Task<Result<bool, string>> =
        task {
            let offer =
                { TransferId = o.Id
                  Target = o.Target
                  Entries = o.Files |> List.map (fun f -> { Path = f.Path; Size = f.Size }) }
            log.LogDebug("Offering transfer {Id} over {Session}", o.Id, s)
            let! replyBytes = s.CallAsync(FileMethods.Offer, Files.encodeOffer offer, offerTimeout, ct)
            match Files.decodeReply (ReadOnlyMemory replyBytes) with
            | Error e -> return Error $"Неверный ответ устройства: {e}"
            | Ok reply when not reply.Accepted -> return Error reply.Reason
            | Ok reply when reply.Offsets.Length <> o.Files.Length -> return Error "Неверный ответ устройства"
            | Ok reply ->
                let offsets = Array.ofList reply.Offsets
                let files = Array.ofList o.Files
                for i in 0 .. files.Length - 1 do
                    if offsets[i] > files[i].Size then offsets[i] <- 0L
                Interlocked.Exchange(
                    &o.Done,
                    Array.fold2 (fun acc (f: OutgoingFile) off -> acc + (if off = ResumeOffset.Done then f.Size else off)) 0L files offsets
                )
                |> ignore
                changedNow ()
                for i in 0 .. files.Length - 1 do
                    if offsets[i] <> ResumeOffset.Done then
                        do! sendFile s o i files[i] offsets[i] ct
                log.LogDebug("Waiting for completion of transfer {Id} over {Session}", o.Id, s)
                let! finishBytes = s.CallAsync(FileMethods.Finish, Files.encodeTransferId o.Id, offerTimeout, ct)
                match Files.decodeFinish (ReadOnlyMemory finishBytes) with
                | Error e -> return Error $"Неверный ответ устройства: {e}"
                | Ok finish ->
                    let bad =
                        finish.Results
                        |> List.mapi (fun i r -> i, r)
                        |> List.filter (fun (_, r) -> r <> FileResult.Ok)
                    match bad |> List.tryFind (fun (_, r) -> r = FileResult.WriteFailed) with
                    | _ when bad.IsEmpty -> return Ok true
                    | Some(i, _) -> return Error $"Получатель не смог записать {files[i].Path}"
                    | None -> return Ok false
        }

    let rec pump (peerId: string) =
        let start =
            lock gate (fun () ->
                match pumping.TryGetValue peerId with
                | _ when stopping -> false
                | true, _ ->
                    pumping[peerId] <- true
                    false
                | _ ->
                    pumping[peerId] <- false
                    true)
        if start then
            let work () : Task =
                task {
                    let mutable go = true
                    while go do
                        let next =
                            lock gate (fun () ->
                                outgoing.Values
                                |> Seq.filter (fun o -> o.PeerId = peerId && o.State = Waiting
                                                        && (sharedFolders.IsSome || o.Target = Inbox))
                                |> Seq.sortBy (fun o -> o.CreatedAt)
                                |> Seq.tryHead)
                        let session = if lock gate (fun () -> stopping) then None else node.TryGetSession peerId
                        match next, session with
                        | Some o, Some s ->
                            use cts = new CancellationTokenSource()
                            lock gate (fun () ->
                                o.State <- Running
                                o.Cancel <- cts)
                            changedNow ()
                            let mutable outcome = None
                            let mutable tries = 0
                            while outcome.IsNone do
                                tries <- tries + 1
                                try
                                    match! attempt s o cts.Token with
                                    | Ok true -> outcome <- Some Completed
                                    | Ok false when tries < maxAttempts ->
                                        log.LogInformation("Transfer {Id}: resending files that failed verification", o.Id)
                                    | Ok false -> outcome <- Some(Failed "Контрольная сумма не совпала после нескольких попыток")
                                    | Error reason -> outcome <- Some(Failed reason)
                                with
                                | :? OperationCanceledException when cts.IsCancellationRequested ->
                                    outcome <- Some Cancelled
                                | :? RpcException as ex -> outcome <- Some(Failed ex.Message)
                                | :? InvalidDataException as ex -> outcome <- Some(Failed ex.Message)
                                | :? IOException as ex when not s.IsClosed -> outcome <- Some(Failed ex.Message)
                                | :? UnauthorizedAccessException as ex -> outcome <- Some(Failed ex.Message)
                                | ex ->
                                    // The connection dropped: wait for the device and resume.
                                    log.LogInformation("Transfer {Id} interrupted: {Error}", o.Id, ex.Message)
                                    outcome <- Some Waiting
                            lock gate (fun () -> o.Cancel <- null)
                            match outcome with
                            | Some Waiting ->
                                lock gate (fun () -> o.State <- Waiting)
                                changedNow ()
                                go <- false
                            | Some Cancelled ->
                                finishOutgoing o Cancelled
                                try
                                    let! _ = node.CallAsync(peerId, FileMethods.Cancel, Files.encodeTransferId o.Id)
                                    ()
                                with _ -> ()
                            | Some state -> finishOutgoing o state
                            | None -> ()
                        | _ -> go <- false
                    let again =
                        lock gate (fun () ->
                            let again = pumping[peerId]
                            pumping.Remove peerId |> ignore
                            again)
                    if again then pump peerId
                }
            Task.Run(Func<Task>(work)) |> ignore

    let enqueue (peerId: string) (target: TransferTarget) (files: OutgoingFile list) =
        if files.Length > Files.MaxEntries then invalidOp $"Не больше {Files.MaxEntries} файлов за одну передачу"
        let o =
            { Id = Guid.NewGuid()
              PeerId = peerId
              Target = target
              Files = files
              CreatedAt = DateTimeOffset.Now
              State = Waiting
              Done = 0L
              Cancel = null }
        lock gate (fun () ->
            outgoing[o.Id] <- o
            saveOutgoing ())
        changedNow ()
        pump peerId
        o.Id

    // ------------------------------------------------------------ receiving

    let stopWorkerMatching (i: Incoming) (matches: IncomingWorker -> bool) : Task =
        task {
            let worker = lock gate (fun () -> i.Worker |> Option.filter matches)
            match worker with
            | None -> ()
            | Some w ->
                // Leave the worker visible until its writes have drained, including to concurrent offers.
                do! w.StopAsync()
                lock gate (fun () ->
                    match i.Worker with
                    | Some current when obj.ReferenceEquals(current, w) -> i.Worker <- None
                    | _ -> ())
        }

    let stopWorker (i: Incoming) = stopWorkerMatching i (fun _ -> true)

    let finishIncoming (i: Incoming) (state: TransferState) =
        let info =
            lock gate (fun () ->
                match incoming.TryGetValue i.Id with
                | true, current when obj.ReferenceEquals(current, i) ->
                    i.State <- state
                    incoming.Remove i.Id |> ignore
                    let info = infoOfIncoming i
                    addHistory info
                    Some info
                | _ -> None)
        info |> Option.iter (fun info ->
            // Files that already arrived stay; partial ones go with the staging folder.
            forgetIncoming i
            match state with
            | Completed -> log.LogInformation("Received {Title} from {Peer} into {Location}", info.Title, i.PeerId, i.Location)
            | _ -> ()
            changedNow ()
            fire finished info)

    let hasFreeSpace (folder: string) (bytes: int64) =
        try
            // Unix mount points (notably Android /data) can differ from the root filesystem.
            let mutable dir = DirectoryInfo folder
            while not dir.Exists && not (isNull dir.Parent) do dir <- nonNull dir.Parent
            let drive = DriveInfo(if OperatingSystem.IsWindows() then dir.Root.FullName else dir.FullName)
            not drive.IsReady || bytes < drive.AvailableFreeSpace - 64L * 1024L * 1024L
        with _ ->
            true

    /// Places the entries of a new transfer under the folder: safe names, no overwriting.
    let planFiles (location: string) (entries: FileEntry list) : Result<IncomingFile[], string> =
        let renamedTop = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        let usedTop = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let taken = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let mutable error = None
        let files =
            entries
            |> List.map (fun e ->
                match SafePath.sanitizeRelative e.Path with
                | Error reason ->
                    error <- Some reason
                    None
                | Ok parts ->
                    let top = parts.Head
                    let newTop =
                        match renamedTop.TryGetValue top with
                        | true, t -> t
                        | _ ->
                            let t = SafePath.uniqueName location top usedTop.Contains
                            usedTop.Add t |> ignore
                            renamedTop[top] <- t
                            t
                    let parts = newTop :: parts.Tail
                    match SafePath.resolveUnder location parts with
                    | Error reason ->
                        error <- Some reason
                        None
                    | Ok full ->
                        // Two entries that became the same name after cleaning.
                        let mutable final = full
                        let mutable n = 1
                        while not (taken.Add final) do
                            let dir = Path.GetDirectoryName full |> nonNull
                            let ext = Path.GetExtension full
                            final <- Path.Combine(dir, $"{Path.GetFileNameWithoutExtension full} ({n}){ext}")
                            n <- n + 1
                        Some
                            { Path = e.Path
                              Size = e.Size
                              Final = final
                              Done = false })
        match error with
        | Some e -> Error e
        | None -> Ok(files |> List.choose id |> Array.ofList)

    /// Where a new transfer from this peer goes, or why it is refused.
    let destinationFor (peer: PeerRecord) (target: TransferTarget) : Result<string, string> =
        match target with
        | Inbox ->
            if Permission.has Permission.ReceiveFiles peer.Permissions then
                let dir = receiveDirectory ()
                Directory.CreateDirectory dir |> ignore
                Ok dir
            else
                Error "Это устройство не разрешает присылать ему файлы"
        | Requested token ->
            let key = Convert.ToHexString token
            lock gate (fun () ->
                match pendingDownloads.TryGetValue key with
                | true, struct (p, dest, expires) when p = peer.DeviceId && expires > DateTimeOffset.Now ->
                    pendingDownloads.Remove key |> ignore
                    Directory.CreateDirectory dest |> ignore
                    Ok dest
                | _ -> Error "Неизвестный запрос на скачивание")
        | Shared(rootId, dir) ->
            if not (Permission.has Permission.WriteFiles peer.Permissions) then
                Error "Нет разрешения на запись в общие папки"
            else
                match sharedFolders |> Option.bind (fun folders -> folders.TryFind rootId) with
                | None -> Error "Общая папка не найдена"
                | Some f when not (FolderAccess.canWrite peer f) -> Error "Нет разрешения на запись в эту папку"
                | Some f ->
                    match SharedFolderAccess.resolve f dir with
                    | Ok full when Directory.Exists full -> Ok full
                    | Ok _ -> Error "Папка не найдена"
                    | Error e -> Error e

    let sameEntries (i: Incoming) (entries: FileEntry list) =
        entries.Length = i.Files.Length
        && List.forall2 (fun (e: FileEntry) (f: IncomingFile) -> e.Path = f.Path && e.Size = f.Size) entries (List.ofArray i.Files)

    let mayResume (peer: PeerRecord) (target: TransferTarget) (incoming: Incoming) =
        let sameLocation path =
            let comparison = if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal
            String.Equals(Path.GetFullPath incoming.Location, Path.GetFullPath path, comparison)
        match incoming.Target, target with
        | Some original, _ when original <> target -> false
        | _, Shared _ ->
            match destinationFor peer target with
            | Ok location -> sameLocation location
            | Error _ -> false
        | Some _, Inbox -> Permission.has Permission.ReceiveFiles peer.Permissions
        | None, Inbox -> Permission.has Permission.ReceiveFiles peer.Permissions && sameLocation (receiveDirectory ())
        | None, Requested _ -> sameLocation (receiveDirectory ())
        | Some _, Requested _ -> true

    /// How much of each entry is already here; hashes the partial files (may take a while: not on the network thread).
    let resumeOffsets (i: Incoming) : int64 list =
        for KeyValue(_, h) in i.Prefix do
            h.Dispose()
        i.Prefix.Clear()
        let mutable received = 0L
        let offsets =
            i.Files
            |> Array.mapi (fun index f ->
                if f.Done then
                    received <- received + f.Size
                    ResumeOffset.Done
                else
                    let part = Path.Combine(i.Staging, $"{index}.part")
                    let length = if File.Exists part then FileInfo(part).Length else 0L
                    if length = 0L || length > f.Size then
                        0L
                    else
                        let h = IncrementalHash.CreateHash HashAlgorithmName.SHA256
                        use s = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 <<< 16, FileOptions.SequentialScan)
                        let buffer = Array.zeroCreate<byte> (1 <<< 16)
                        let mutable left = length
                        while left > 0L do
                            let n = s.Read(buffer, 0, int (min left (int64 buffer.Length)))
                            if n = 0 then left <- 0L
                            else
                                h.AppendData(buffer, 0, n)
                                left <- left - int64 n
                        i.Prefix[index] <- h
                        received <- received + length
                        length)
            |> List.ofArray
        Interlocked.Exchange(&i.Received, received) |> ignore
        offsets

    let refuse (reason: string) =
        Task.FromResult(Files.encodeReply { Accepted = false; Reason = reason; Offsets = [] })

    let interruptSession (session: Session) =
        // A closed session leaves the sender's transfer queued. An RPC error would fail it permanently.
        session.Close()
        [||]

    let isCurrent (session: Session) =
        not session.IsClosed
        && (node.TryGetSession session.PeerDeviceId |> Option.exists (fun s -> obj.ReferenceEquals(s, session)))

    let acceptOffer (ctx: RpcContext) (offer: TransferOffer) : Task<byte[]> =
        task {
            let peer = ctx.Peer
            let existing = lock gate (fun () -> match incoming.TryGetValue offer.TransferId with | true, i -> Some i | _ -> None)
            let prepared: Result<Incoming, string> =
                match existing with
                | _ when sharedFolders.IsNone && offer.Target <> Inbox ->
                    Error "Плагин общих папок выключен"
                | Some i when i.PeerId <> peer.DeviceId -> Error "Неизвестная передача"
                | Some i when not (mayResume peer offer.Target i) -> Error "Доступ к месту назначения передачи изменился"
                | Some i when not (sameEntries i offer.Entries) -> Error "Список файлов передачи изменился"
                | Some i -> Ok i
                | None ->
                    destinationFor peer offer.Target
                    |> Result.bind (fun location ->
                        planFiles location offer.Entries
                        |> Result.map (fun files ->
                            { Id = offer.TransferId
                              PeerId = peer.DeviceId
                              Target = Some offer.Target
                              Location = location
                              Staging = Path.Combine(location, stagingPrefix + offer.TransferId.ToString("N").Substring(0, 12))
                              Files = files
                              CreatedAt = DateTimeOffset.Now
                              State = Waiting
                              Received = 0L
                              Prefix = Dictionary()
                              Worker = None }))
            match prepared with
            | Error reason ->
                log.LogInformation("Refused files from {Peer}: {Reason}", peer.DeviceId, reason)
                return! refuse reason
            | Ok i ->
                do! stopWorker i
                let offsets = resumeOffsets i
                let remaining =
                    List.fold2 (fun acc (f: IncomingFile) off -> if off = ResumeOffset.Done then acc else acc + f.Size - off) 0L (List.ofArray i.Files) offsets
                if not (hasFreeSpace i.Location remaining) then
                    return! refuse "Недостаточно места на диске получателя"
                else
                    let needed =
                        offsets |> List.indexed |> List.choose (fun (index, off) -> if off = ResumeOffset.Done then None else Some index) |> Set.ofList
                    Directory.CreateDirectory i.Staging |> ignore
                    try File.SetAttributes(i.Staging, File.GetAttributes i.Staging ||| FileAttributes.Hidden) with _ -> ()
                    let started =
                        lock gate (fun () ->
                            if stopping || not (isCurrent ctx.Session) then false
                            else
                                i.Worker <- Some(IncomingWorker(i, ctx.Session, needed, log, checkpointOf i.Id i.CreatedAt, (fun () -> saveIncoming i)))
                                i.State <- Running
                                incoming[i.Id] <- i
                                true)
                    if not started then
                        return interruptSession ctx.Session
                    else
                        saveIncoming i
                        changedNow ()
                        let already = Interlocked.Read(&i.Received)
                        if already > 0L then
                            log.LogInformation("Resuming transfer {Id} from {Peer}: {Bytes} bytes already here", i.Id, peer.DeviceId, already)
                        else
                            log.LogInformation("Receiving {Id}: {Count} files from {Peer} into {Location}", i.Id, i.Files.Length, peer.DeviceId, i.Location)
                        return Files.encodeReply { Accepted = true; Reason = ""; Offsets = offsets }
        }

    let onOffer (ctx: RpcContext) (payload: byte[]) : Task<byte[]> =
        match Files.decodeOffer (ReadOnlyMemory payload) with
        | Error e -> Task.FromException<byte[]>(InvalidDataException $"Повреждённое предложение: {e}")
        | Ok offer ->
            task {
                let id = offer.TransferId
                // A reconnect can send the next offer before the previous session's handler has exited.
                let mutex =
                    lock gate (fun () ->
                        match activeOffers.TryGetValue id with
                        | true, (mutex, users) ->
                            activeOffers[id] <- mutex, users + 1
                            mutex
                        | _ ->
                            let mutex = new SemaphoreSlim(1)
                            activeOffers.Add(id, (mutex, 1))
                            mutex)
                try
                    do! mutex.WaitAsync(ctx.CancellationToken)
                    try
                        if isCurrent ctx.Session then return! acceptOffer ctx offer
                        else return interruptSession ctx.Session
                    finally
                        mutex.Release() |> ignore
                finally
                    lock gate (fun () ->
                        let _, users = activeOffers[id]
                        if users = 1 then
                            activeOffers.Remove id |> ignore
                            mutex.Dispose()
                        else
                            activeOffers[id] <- mutex, users - 1)
            }

    let onFinish (ctx: RpcContext) (payload: byte[]) : Task<byte[]> =
        task {
            match Files.decodeTransferId (ReadOnlyMemory payload) with
            | Error e -> return raise (InvalidDataException e)
            | Ok id ->
                let isStopping, active =
                    lock gate (fun () ->
                        let active =
                            match incoming.TryGetValue id with
                            | true, i when i.PeerId = ctx.Peer.DeviceId -> Some(i, i.Worker)
                            | _ -> None
                        stopping, active)
                match isStopping, active with
                | true, _ -> return interruptSession ctx.Session
                | false, Some(i, worker) ->
                    match worker with
                    | None -> return raise (InvalidOperationException "Передача не активна")
                    | Some w when not (obj.ReferenceEquals(w.Session, ctx.Session)) -> return interruptSession ctx.Session
                    | Some w ->
                        do! w.WaitEndedAsync(idleTimeout, ctx.CancellationToken)
                        if lock gate (fun () -> stopping || not (isCurrent ctx.Session)) then
                            return interruptSession ctx.Session
                        else
                            let results =
                                i.Files
                                |> Array.mapi (fun index f ->
                                    if f.Done then FileResult.Ok
                                    else w.Result index |> Option.defaultValue FileResult.Incomplete)
                                |> List.ofArray
                            if results |> List.forall (fun r -> r = FileResult.Ok) then
                                do! stopWorker i
                                finishIncoming i Completed
                            else
                                saveIncoming i
                            return Files.encodeFinish { Results = results }
                | _ -> return raise (InvalidOperationException "Неизвестная передача")
        }

    let onCancel (ctx: RpcContext) (payload: byte[]) : Task<byte[]> =
        task {
            match Files.decodeTransferId (ReadOnlyMemory payload) with
            | Error e -> return raise (InvalidDataException e)
            | Ok id ->
                let o, i =
                    lock gate (fun () ->
                        (match outgoing.TryGetValue id with | true, o when o.PeerId = ctx.Peer.DeviceId -> Some o | _ -> None),
                        (match incoming.TryGetValue id with | true, i when i.PeerId = ctx.Peer.DeviceId -> Some i | _ -> None))
                match o with
                | Some o ->
                    match lock gate (fun () -> o.Cancel) with
                    | null -> finishOutgoing o Cancelled
                    | cts -> cts.Cancel()
                | None -> ()
                match i with
                | Some i ->
                    do! stopWorker i
                    finishIncoming i Cancelled
                | None -> ()
                return [||]
        }

    let onBulk (s: Session) (data: ReadOnlyMemory<byte>) =
        match Files.decodeFrame data with
        | Error reason -> log.LogDebug("{Session}: bad bulk frame ({Reason})", s, reason)
        | Ok frame ->
            let id = match frame with | Chunk(id, _, _, _) | FileEnd(id, _, _) -> id
            let worker =
                lock gate (fun () ->
                    match incoming.TryGetValue id with
                    | true, i when i.PeerId = s.PeerDeviceId ->
                        match i.Worker with
                        | Some w when obj.ReferenceEquals(w.Session, s) -> Some w
                        | _ -> None
                    | _ -> None)
            match worker with
            | Some w -> w.Enqueue frame |> ignore
            | None -> ()

    /// The session ended: what arrived stays in the staging folder until the sender resumes.
    let onPeerDisconnected (peerId: string) =
        let stopped =
            lock gate (fun () ->
                incoming.Values
                |> Seq.filter (fun i -> i.PeerId = peerId && i.Worker.IsSome)
                |> List.ofSeq)
        for i in stopped do
            (stopWorkerMatching i (fun worker -> worker.Session.IsClosed))
                .ContinueWith(fun (_: Task) ->
                    lock gate (fun () -> if i.State = Running && i.Worker.IsNone then i.State <- Waiting)
                    saveIncoming i
                    changedNow ())
            |> ignore

    // ------------------------------------------------------------ shared folders (serving)

    let onRoots (ctx: RpcContext) (_: byte[]) : Task<byte[]> =
        sharedFolders.Value.All
        |> List.filter (FolderAccess.canRead ctx.Peer)
        |> List.map (fun f -> { Id = f.Id; Name = f.Name; Writable = FolderAccess.canWrite ctx.Peer f })
        |> Files.encodeRoots
        |> Task.FromResult

    let readableFolder (ctx: RpcContext) id =
        sharedFolders.Value.TryFind id |> Option.filter (FolderAccess.canRead ctx.Peer)

    let onList (ctx: RpcContext) (payload: byte[]) : Task<byte[]> =
        match Files.decodeListRequest (ReadOnlyMemory payload) with
        | Error e -> Task.FromException<byte[]>(InvalidDataException e)
        | Ok req ->
            match readableFolder ctx req.RootId with
            | None -> Task.FromException<byte[]>(InvalidOperationException "Общая папка не найдена")
            | Some f ->
                match SharedFolderAccess.list f req.Path with
                | Ok reply ->
                    let visible = reply.Entries |> List.filter (fun e -> not (e.Name.StartsWith stagingPrefix))
                    Task.FromResult(Files.encodeList { reply with Entries = visible })
                | Error e -> Task.FromException<byte[]>(InvalidOperationException e)

    let onDownload (ctx: RpcContext) (payload: byte[]) : Task<byte[]> =
        match Files.decodeDownload (ReadOnlyMemory payload) with
        | Error e -> Task.FromException<byte[]>(InvalidDataException e)
        | Ok req ->
            match readableFolder ctx req.RootId with
            | None -> Task.FromException<byte[]>(InvalidOperationException "Общая папка не найдена")
            | Some f ->
                match SharedFolderAccess.collect f req.Paths with
                | Error e -> Task.FromException<byte[]>(InvalidOperationException e)
                | Ok sources ->
                    let files =
                        sources
                        |> List.filter (fun x -> not (x.EntryPath.Split('/') |> Array.exists (fun p -> p.StartsWith stagingPrefix)))
                        |> List.map (fun x -> { Source = x.FullPath; Path = x.EntryPath; Size = x.Size })
                    if files.IsEmpty then
                        Task.FromException<byte[]>(InvalidOperationException "Нет файлов для отправки")
                    else
                        let id = enqueue ctx.Peer.DeviceId (Requested req.Token) files
                        Task.FromResult(Files.encodeTransferId id)

    let enableSharedFolders (store: SharedFolderStore) =
        if sharedFolders.IsSome then invalidOp "Shared folders already enabled"
        sharedFolders <- Some store
        node.RegisterRpc(FileMethods.Roots, Permission.None, onRoots)
        node.RegisterRpc(FileMethods.ListDir, Permission.None, onList)
        node.RegisterRpc(FileMethods.Download, Permission.None, onDownload)
        node.AddCapability "shared-folders/1"

    do
        lock gate (fun () ->
            loadOutgoing ()
            loadIncoming ())
        if Directory.Exists pickedDirectory then
            let queued =
                outgoing.Values |> Seq.collect (fun o -> o.Files)
                |> Seq.choose (fun f -> pickedBatch f.Source) |> Set.ofSeq
            Directory.GetDirectories pickedDirectory
            |> Seq.filter (fun path -> pickedBatch path = Some path && not (queued.Contains path))
            |> releaseBatches
        node.RegisterRpc(FileMethods.Offer, Permission.None, onOffer) // checked per target
        node.RegisterRpc(FileMethods.Finish, Permission.None, onFinish)
        node.RegisterRpc(FileMethods.Cancel, Permission.None, onCancel)
        node.RegisterMemoryChannel(Channels.Bulk, onBulk)
        node.AddCapability "files/1"
        node.PeerConnected.Add(fun s -> pump s.PeerDeviceId)
        node.PeerDisconnected.Add onPeerDisconnected
        initialFolders |> Option.iter enableSharedFolders

    member internal _.EnableSharedFolders(store: SharedFolderStore) = enableSharedFolders store

    /// Raised on any change of the list; progress changes are throttled to a few per second.
    [<CLIEvent>]
    member _.Changed = changed.Publish

    /// A transfer completed, failed or was cancelled.
    [<CLIEvent>]
    member _.Finished = finished.Publish

    /// Active transfers first (oldest first), then finished ones (newest first).
    member _.Transfers: TransferInfo list =
        lock gate (fun () ->
            let active =
                Seq.append (outgoing.Values |> Seq.map infoOfOutgoing) (incoming.Values |> Seq.map infoOfIncoming)
                |> Seq.sortBy (fun t -> t.CreatedAt)
                |> List.ofSeq
            active @ List.ofSeq history)

    /// Private working directory for documents without a local path.
    member _.PickedDirectory = pickedDirectory

    /// Sends files and folders to the device's receive folder. Queued while the device is offline.
    member _.SendAsync(peerId: string, paths: string list) : Task<Guid> =
        task {
            if (node.Peers.TryFind peerId).IsNone then invalidOp "Устройство не спарено"
            let! files = Task.Run(fun () -> expandLocal paths)
            return enqueue peerId Inbox files
        }

    /// Uploads into a directory of the device's writable shared folder.
    member _.UploadAsync(peerId: string, rootId: string, directory: string, paths: string list) : Task<Guid> =
        task {
            requireSharedFolders ()
            if (node.Peers.TryFind peerId).IsNone then invalidOp "Устройство не спарено"
            let! files = Task.Run(fun () -> expandLocal paths)
            return enqueue peerId (Shared(rootId, directory)) files
        }

    /// Asks the device to send files of its shared folder here (into `destination`, default: the receive folder).
    member _.DownloadAsync(peerId: string, rootId: string, paths: string list, ?destination: string) : Task<Guid> =
        task {
            requireSharedFolders ()
            let token = RandomNumberGenerator.GetBytes Files.TokenSize
            let dest = defaultArg destination (receiveDirectory ())
            lock gate (fun () ->
                for KeyValue(k, struct (_, _, expires)) in List.ofSeq pendingDownloads do
                    if expires < DateTimeOffset.Now then pendingDownloads.Remove k |> ignore
                pendingDownloads[Convert.ToHexString token] <- struct (peerId, dest, DateTimeOffset.Now + TimeSpan.FromMinutes 10.0))
            let! reply =
                node.CallAsync(peerId, FileMethods.Download, Files.encodeDownload { RootId = rootId; Paths = paths; Token = token })
            match Files.decodeTransferId (ReadOnlyMemory reply) with
            | Ok id -> return id
            | Error e -> return raise (InvalidDataException e)
        }

    member _.GetRootsAsync(peerId: string) : Task<SharedRoot list> =
        task {
            requireSharedFolders ()
            let! reply = node.CallAsync(peerId, FileMethods.Roots, [||])
            match Files.decodeRoots (ReadOnlyMemory reply) with
            | Ok roots -> return roots
            | Error e -> return raise (InvalidDataException e)
        }

    member _.ListAsync(peerId: string, rootId: string, path: string) : Task<ListReply> =
        task {
            requireSharedFolders ()
            let! reply = node.CallAsync(peerId, FileMethods.ListDir, Files.encodeListRequest { RootId = rootId; Path = path })
            match Files.decodeList (ReadOnlyMemory reply) with
            | Ok list -> return list
            | Error e -> return raise (InvalidDataException e)
        }

    /// Stops a transfer on both sides. Files that already arrived stay; partial files are deleted.
    member _.CancelAsync(id: Guid) : Task =
        task {
            let o, i =
                lock gate (fun () ->
                    (match outgoing.TryGetValue id with | true, o -> Some o | _ -> None),
                    (match incoming.TryGetValue id with | true, i -> Some i | _ -> None))
            match o with
            | Some o ->
                match lock gate (fun () -> o.Cancel) with
                | null ->
                    finishOutgoing o Cancelled
                    try
                        let! _ = node.CallAsync(o.PeerId, FileMethods.Cancel, Files.encodeTransferId id, TimeSpan.FromSeconds 5.0)
                        ()
                    with _ -> ()
                | cts -> cts.Cancel() // the pump tells the receiver
            | None -> ()
            match i with
            | Some i ->
                lock gate (fun () -> i.Worker |> Option.iter (fun w -> w.DiscardPendingFrames()))
                // A concurrent Finish must see an active worker until the sender has cancelled its RPC.
                try
                    let! _ = node.CallAsync(i.PeerId, FileMethods.Cancel, Files.encodeTransferId id, TimeSpan.FromSeconds 5.0)
                    ()
                with _ -> ()
                do! stopWorker i
                finishIncoming i Cancelled
            | None -> ()
        }

    /// Closes open files and pauses transfers so they can resume on the next start.
    member _.StopAsync() : Task =
        task {
            let receiving =
                lock gate (fun () ->
                    stopping <- true
                    for o in outgoing.Values do
                        o.Cancel <- null
                        if o.State = Running then o.State <- Waiting
                    saveOutgoing ()
                    incoming.Values |> Seq.filter (fun i -> i.Worker.IsSome) |> List.ofSeq)
            for i in receiving do
                do! stopWorker i
                lock gate (fun () -> if i.State = Running then i.State <- Waiting)
                saveIncoming i
        }

    /// Removes finished transfers from the list.
    member _.ClearFinished() =
        lock gate (fun () -> history.Clear())
        changedNow ()
