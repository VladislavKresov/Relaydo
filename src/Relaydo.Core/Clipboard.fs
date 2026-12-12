namespace Relaydo.Core

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Relaydo.Protocol

/// The platform adapter accesses the clipboard on its UI thread.
type IClipboardAdapter =
    abstract ReadAsync: unit -> Task<ClipboardPart list>
    abstract WriteAsync: parts: ClipboardPart list -> Task

[<Sealed>]
type ClipboardService(node: Node) =
    let gate = obj ()
    let reader = new SemaphoreSlim(1)
    let mutable clipboard: IClipboardAdapter option = None
    // Bound the memory used by pending snapshots and keep them tied to their requesting sessions.
    let snapshots = Dictionary<Guid, Session * byte[] * int64>()

    let adapter () =
        lock gate (fun () -> clipboard)
        |> Option.defaultWith (fun () -> invalidOp "Системный буфер обмена недоступен")

    let openSnapshot (context: RpcContext) (payload: byte[]) =
        task {
            if payload.Length <> 0 then raise (InvalidDataException "Недопустимый запрос буфера обмена")
            if not (reader.Wait 0) then invalidOp "Буфер обмена занят, попробуйте ещё раз"
            try
                lock gate (fun () ->
                    let now = Environment.TickCount64
                    for KeyValue(id, (session, _, expires)) in Seq.toArray snapshots do
                        if expires <= now || session.IsClosed || obj.ReferenceEquals(session, context.Session) then
                            snapshots.Remove id |> ignore
                    if snapshots.Count >= 2 then invalidOp "Буфер обмена занят, попробуйте ещё раз")
                let! parts = (adapter ()).ReadAsync()
                let bytes = ClipboardSnapshot.encode parts
                let id = Guid.NewGuid()
                context.CancellationToken.ThrowIfCancellationRequested()
                lock gate (fun () -> snapshots.Add(id, (context.Session, bytes, Environment.TickCount64 + 60000L)))
                let header = Array.zeroCreate<byte> 20
                id.TryWriteBytes(header.AsSpan(0, 16)) |> ignore
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), bytes.Length)
                return header
            finally
                reader.Release() |> ignore
        }

    let readChunk (context: RpcContext) (payload: byte[]) =
        task {
            if payload.Length <> 20 then raise (InvalidDataException "Недопустимый запрос части буфера")
            let id = Guid(payload.AsSpan(0, 16))
            let offset = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan(payload, 16, 4))
            return
                lock gate (fun () ->
                    let now = Environment.TickCount64
                    match snapshots.TryGetValue id with
                    | true, (session, bytes, expires) when
                        obj.ReferenceEquals(session, context.Session) && expires > now
                        && offset >= 0 && offset < bytes.Length ->
                        let length = min ClipboardSnapshot.ChunkBytes (bytes.Length - offset)
                        let chunk = bytes.AsSpan(offset, length).ToArray()
                        if offset + length = bytes.Length then snapshots.Remove id |> ignore
                        else snapshots[id] <- session, bytes, now + 60000L
                        chunk
                    | _ -> invalidOp "Снимок буфера обмена устарел. Прочитайте его ещё раз.")
        }

    do
        node.RegisterRpc(ClipboardSnapshot.OpenMethod, Permission.ReadClipboard, openSnapshot)
        node.RegisterRpc(ClipboardSnapshot.ChunkMethod, Permission.ReadClipboard, readChunk)
        node.AddCapability ClipboardSnapshot.Capability

    member _.AttachClipboard(value: IClipboardAdapter) =
        lock gate (fun () -> clipboard <- Some value)

    member _.ReadRemoteAsync(deviceId: string) : Task<ClipboardPart list> =
        task {
            let session =
                node.TryGetSession deviceId
                |> Option.defaultWith (fun () -> raise (PeerUnavailableException "Устройство не в сети"))
            if not (session.PeerInfo |> Option.exists (fun info -> List.contains ClipboardSnapshot.Capability info.Capabilities)) then
                invalidOp "Чтение буфера недоступно. Проверьте версию Relaydo и включите плагин «Буфер обмена» на другом устройстве."
            try
                let call methodName payload =
                    session.CallAsync(methodName, payload, TimeSpan.FromSeconds 15., CancellationToken.None)
                let! header = call ClipboardSnapshot.OpenMethod [||]
                if header.Length <> 20 then raise (InvalidDataException "Повреждённый заголовок буфера обмена")
                let size = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan(header, 16, 4))
                if size < 5 || size > ClipboardSnapshot.MaxBytes then raise (InvalidDataException "Недопустимый размер буфера обмена")
                let bytes = Array.zeroCreate<byte> size
                for offset in 0 .. ClipboardSnapshot.ChunkBytes .. (size - 1) do
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), offset)
                    let! chunk = call ClipboardSnapshot.ChunkMethod header
                    if chunk.Length <> min ClipboardSnapshot.ChunkBytes (size - offset) then
                        raise (InvalidDataException "Снимок буфера обмена получен не полностью")
                    chunk.CopyTo(bytes, offset)
                return ClipboardSnapshot.decode bytes
            with :? RpcException as error when error.Status = RpcStatus.Forbidden ->
                return raise (RpcException(error.Status, "На другом устройстве включите «Читать мой буфер обмена по запросу» для этого компьютера."))
        }

    member _.CopyLocalAsync(parts: ClipboardPart list) : Task =
        if parts.IsEmpty then Task.CompletedTask else (adapter ()).WriteAsync parts
