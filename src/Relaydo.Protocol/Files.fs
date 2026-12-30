namespace Relaydo.Protocol

open System
open NetSync.Serialization

/// RPC method names of file transfers and shared folders.
module FileMethods =
    /// Sender → receiver: announce or resume a transfer. Answer: TransferReply.
    [<Literal>]
    let Offer = "files.offer"

    /// Sender → receiver after the last frame: wait until every file is verified. Answer: FinishReply.
    [<Literal>]
    let Finish = "files.finish"

    /// Either side: stop a transfer. Payload: transfer id.
    [<Literal>]
    let Cancel = "files.cancel"

    /// Shared folders of the callee. Answer: SharedRoot list.
    [<Literal>]
    let Roots = "fs.roots"

    /// One directory of a shared folder. Payload: ListRequest. Answer: ListReply.
    [<Literal>]
    let ListDir = "fs.list"

    /// Ask the callee to send files of a shared folder. Payload: DownloadRequest. Answer: transfer id.
    [<Literal>]
    let Download = "fs.download"

/// A file of a transfer. Path is relative, '/'-separated, as named on the sender.
type FileEntry = { Path: string; Size: int64 }

/// Where the receiver puts the files.
type TransferTarget =
    /// The receive folder (the sender needs the ReceiveFiles permission).
    | Inbox
    /// Files the receiver asked for with fs.download; the token is the one from its request.
    | Requested of token: byte[]
    /// A directory of the receiver's shared folder (the sender needs WriteFiles, the folder must be writable).
    | Shared of rootId: string * directory: string

type TransferOffer =
    { TransferId: Guid
      Target: TransferTarget
      Entries: FileEntry list }

/// Per-file start position chosen by the receiver.
module ResumeOffset =
    /// The file already arrived and was verified: skip it.
    [<Literal>]
    let Done = -1L

type TransferReply =
    { Accepted: bool
      /// Why the receiver refused (for the user).
      Reason: string
      /// One per entry: byte offset to continue from, or ResumeOffset.Done.
      Offsets: int64 list }

type FileResult =
    | Ok = 0uy
    | HashMismatch = 1uy
    | Incomplete = 2uy
    | WriteFailed = 3uy

type FinishReply = { Results: FileResult list }

/// Frames of the bulk channel: [kind][transfer id][body]. Ordered and reliable within one session.
type BulkFrame =
    /// Bytes of entry Index starting at Offset.
    | Chunk of transferId: Guid * index: int * offset: int64 * data: ReadOnlyMemory<byte>
    /// Entry Index is complete; Sha256 of the whole file.
    | FileEnd of transferId: Guid * index: int * sha256: byte[]

type SharedRoot =
    { Id: string
      Name: string
      Writable: bool }

type ListRequest = { RootId: string; Path: string }

type DirEntry =
    { Name: string
      IsDirectory: bool
      Size: int64
      Modified: DateTimeOffset }

type ListReply =
    { Entries: DirEntry list
      /// The directory has more entries than one reply carries.
      Truncated: bool }

type DownloadRequest =
    { RootId: string
      /// Files or directories, relative to the root.
      Paths: string list
      /// Echoed in the transfer target so the requester accepts the transfer.
      Token: byte[] }

module Files =
    [<Literal>]
    let MaxPathLength = 1024

    [<Literal>]
    let MaxEntries = 10000

    [<Literal>]
    let MaxListEntries = 5000

    [<Literal>]
    let TokenSize = 16

    /// Data bytes per chunk frame.
    [<Literal>]
    let ChunkSize = 64 * 1024

    [<Literal>]
    let private Version = 1uy

    let private checkVersion (r: NetReader) =
        let v = r.ReadByte()
        if v <> Version then Codec.violation $"Unsupported files version {v}"

    let private readSize (r: NetReader) =
        let size = r.ReadInt64()
        if size < 0L then Codec.violation "Negative size"
        size

    let private readToken (r: NetReader) = r.ReadRaw TokenSize

    let private writeToken (w: NetWriter) (token: byte[]) =
        if token.Length <> TokenSize then invalidArg (nameof token) "Token must be 16 bytes"
        w.WriteRaw(ReadOnlySpan token) |> ignore

    let private ensureFits (bytes: byte[]) =
        if bytes.Length > Message.MaxRpcPayload then
            invalidOp "Слишком много файлов в одной передаче"
        bytes

    // ------------------------------------------------------------ offer

    let encodeOffer (offer: TransferOffer) : byte[] =
        if offer.Entries.Length > MaxEntries then invalidOp $"Не больше {MaxEntries} файлов за одну передачу"
        let w = NetWriter(256)
        w.WriteByte Version |> ignore
        w.WriteGuid offer.TransferId |> ignore
        match offer.Target with
        | Inbox -> w.WriteByte 1uy |> ignore
        | Requested token ->
            w.WriteByte 2uy |> ignore
            writeToken w token
        | Shared(root, dir) ->
            w.WriteByte 3uy |> ignore
            Codec.writeString w 64 root
            Codec.writeUtf8 w dir
        w.WriteVarUInt(uint32 offer.Entries.Length) |> ignore
        for e in offer.Entries do
            if e.Path.Length > MaxPathLength then invalidOp $"Слишком длинный путь: {e.Path}"
            Codec.writeUtf8 w e.Path
            w.WriteInt64 e.Size |> ignore
        ensureFits (w.ToArray())

    let decodeOffer (data: ReadOnlyMemory<byte>) : Result<TransferOffer, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            let id = r.ReadGuid()
            let target =
                match r.ReadByte() with
                | 1uy -> Inbox
                | 2uy -> Requested(readToken r)
                | 3uy ->
                    let root = Codec.readString r 64
                    let dir = Codec.readString r MaxPathLength
                    Shared(root, dir)
                | other -> Codec.violation $"Unknown target {other}"
            let entries =
                Codec.readList r MaxEntries (fun r ->
                    let path = Codec.readString r MaxPathLength
                    let size = readSize r
                    { Path = path; Size = size })
            { TransferId = id
              Target = target
              Entries = entries })

    let encodeReply (reply: TransferReply) : byte[] =
        let w = NetWriter(64 + reply.Offsets.Length * 8)
        w.WriteByte Version |> ignore
        w.WriteBool reply.Accepted |> ignore
        Codec.writeString w 500 reply.Reason
        w.WriteVarUInt(uint32 reply.Offsets.Length) |> ignore
        for o in reply.Offsets do
            w.WriteInt64 o |> ignore
        w.ToArray()

    let decodeReply (data: ReadOnlyMemory<byte>) : Result<TransferReply, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            let accepted = r.ReadBool()
            let reason = Codec.readString r 500
            let offsets =
                Codec.readList r MaxEntries (fun r ->
                    let o = r.ReadInt64()
                    if o < ResumeOffset.Done then Codec.violation "Bad offset"
                    o)
            { Accepted = accepted
              Reason = reason
              Offsets = offsets })

    // ------------------------------------------------------------ finish / cancel

    let encodeTransferId (id: Guid) : byte[] =
        let w = NetWriter(17)
        w.WriteByte Version |> ignore
        w.WriteGuid id |> ignore
        w.ToArray()

    let decodeTransferId (data: ReadOnlyMemory<byte>) : Result<Guid, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            r.ReadGuid())

    let encodeFinish (reply: FinishReply) : byte[] =
        let w = NetWriter(8 + reply.Results.Length)
        w.WriteByte Version |> ignore
        w.WriteVarUInt(uint32 reply.Results.Length) |> ignore
        for x in reply.Results do
            w.WriteByte(byte x) |> ignore
        w.ToArray()

    let decodeFinish (data: ReadOnlyMemory<byte>) : Result<FinishReply, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            let results =
                Codec.readList r MaxEntries (fun r ->
                    match r.ReadByte() with
                    | b when b <= 3uy -> (LanguagePrimitives.EnumOfValue b: FileResult)
                    | b -> Codec.violation $"Unknown file result {b}")
            { Results = results })

    // ------------------------------------------------------------ bulk frames

    [<Literal>]
    let private KindChunk = 1uy

    [<Literal>]
    let private KindFileEnd = 2uy

    /// One packet owned by the sender. Always fill the whole body before sending,
    /// and await the send before calling Prepare again.
    type ChunkBuffer(transferId: Guid, index: int) =
        let prefix = NetWriter(24)
        do
            prefix.WriteByte KindChunk |> ignore
            prefix.WriteGuid transferId |> ignore
            prefix.WriteVarUInt(uint32 index) |> ignore
        let headerSize = prefix.Length + sizeof<int64>
        let mutable packet = Array.empty<byte>

        member _.Prepare(offset: int64, count: int) =
            if count < 0 || count > ChunkSize then invalidArg (nameof count) "Invalid chunk size"
            if packet.Length <> headerSize + count then
                packet <- Array.zeroCreate (headerSize + count)
                prefix.WrittenMemory.Span.CopyTo(packet.AsSpan())
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(prefix.Length), offset)
            struct (packet, packet.AsMemory(headerSize, count))

    /// Builds a standalone chunk frame.
    let encodeChunk (transferId: Guid) (index: int) (offset: int64) (data: ReadOnlySpan<byte>) : byte[] =
        let w = NetWriter(32 + data.Length)
        w.WriteByte KindChunk |> ignore
        w.WriteGuid transferId |> ignore
        w.WriteVarUInt(uint32 index) |> ignore
        w.WriteInt64 offset |> ignore
        w.WriteRaw data |> ignore
        w.ToArray()

    let encodeFileEnd (transferId: Guid) (index: int) (sha256: byte[]) : byte[] =
        if sha256.Length <> 32 then invalidArg (nameof sha256) "SHA-256 is 32 bytes"
        let w = NetWriter(64)
        w.WriteByte KindFileEnd |> ignore
        w.WriteGuid transferId |> ignore
        w.WriteVarUInt(uint32 index) |> ignore
        w.WriteRaw(ReadOnlySpan sha256) |> ignore
        w.ToArray()

    /// Decodes a bulk frame; a chunk's data is a slice of the input (no copy).
    let decodeFrame (data: ReadOnlyMemory<byte>) : Result<BulkFrame, string> =
        Codec.tryRead data (fun r ->
            let kind = r.ReadByte()
            let id = r.ReadGuid()
            let index = r.ReadVarUInt()
            if index >= uint32 MaxEntries then Codec.violation "Entry index out of range"
            match kind with
            | KindChunk ->
                let offset = readSize r
                let body = data.Slice(r.Position)
                if body.Length > ChunkSize then Codec.violation "Chunk too large"
                Chunk(id, int index, offset, body)
            | KindFileEnd -> FileEnd(id, int index, r.ReadRaw 32)
            | other -> Codec.violation $"Unknown frame {other}")

    // ------------------------------------------------------------ shared folders

    let encodeRoots (roots: SharedRoot list) : byte[] =
        let w = NetWriter(128)
        w.WriteByte Version |> ignore
        Codec.writeList w 256 (fun w (x: SharedRoot) ->
            Codec.writeString w 64 x.Id
            Codec.writeString w 128 x.Name
            w.WriteBool x.Writable |> ignore) roots
        w.ToArray()

    let decodeRoots (data: ReadOnlyMemory<byte>) : Result<SharedRoot list, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            Codec.readList r 256 (fun r ->
                let id = Codec.readString r 64
                let name = Codec.readString r 128
                let writable = r.ReadBool()
                { Id = id; Name = name; Writable = writable }))

    let encodeListRequest (req: ListRequest) : byte[] =
        let w = NetWriter(64)
        w.WriteByte Version |> ignore
        Codec.writeString w 64 req.RootId
        if req.Path.Length > MaxPathLength then invalidOp "Слишком длинный путь"
        Codec.writeUtf8 w req.Path
        w.ToArray()

    let decodeListRequest (data: ReadOnlyMemory<byte>) : Result<ListRequest, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            let root = Codec.readString r 64
            let path = Codec.readString r MaxPathLength
            { RootId = root; Path = path })

    let encodeList (reply: ListReply) : byte[] =
        let w = NetWriter(256)
        w.WriteByte Version |> ignore
        w.WriteBool reply.Truncated |> ignore
        Codec.writeList w MaxListEntries (fun w (e: DirEntry) ->
            Codec.writeString w 255 e.Name
            w.WriteBool e.IsDirectory |> ignore
            w.WriteInt64(max 0L e.Size) |> ignore
            w.WriteInt64(e.Modified.ToUnixTimeMilliseconds()) |> ignore) reply.Entries
        ensureFits (w.ToArray())

    let decodeList (data: ReadOnlyMemory<byte>) : Result<ListReply, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            let truncated = r.ReadBool()
            let entries =
                Codec.readList r MaxListEntries (fun r ->
                    let name = Codec.readString r 255
                    let isDir = r.ReadBool()
                    let size = readSize r
                    let ms = r.ReadInt64()
                    let modified =
                        if ms < -62135596800000L || ms > 253402300799999L then DateTimeOffset.UnixEpoch
                        else DateTimeOffset.FromUnixTimeMilliseconds ms
                    { Name = name
                      IsDirectory = isDir
                      Size = size
                      Modified = modified })
            { Entries = entries; Truncated = truncated })

    let encodeDownload (req: DownloadRequest) : byte[] =
        let w = NetWriter(128)
        w.WriteByte Version |> ignore
        Codec.writeString w 64 req.RootId
        w.WriteVarUInt(uint32 req.Paths.Length) |> ignore
        for p in req.Paths do
            if p.Length > MaxPathLength then invalidOp "Слишком длинный путь"
            Codec.writeUtf8 w p
        writeToken w req.Token
        ensureFits (w.ToArray())

    let decodeDownload (data: ReadOnlyMemory<byte>) : Result<DownloadRequest, string> =
        Codec.tryRead data (fun r ->
            checkVersion r
            let root = Codec.readString r 64
            let paths = Codec.readList r 256 (fun r -> Codec.readString r MaxPathLength)
            let token = readToken r
            { RootId = root
              Paths = paths
              Token = token })
