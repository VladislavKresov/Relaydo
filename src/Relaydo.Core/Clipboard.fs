namespace Relaydo.Core

open System
open System.IO
open System.Threading.Tasks
open Relaydo.Platform
open Relaydo.Protocol

/// One manual push to the recipient's system clipboard over the current session.
[<Sealed>]
type ClipboardService(node: Node) =
    let gate = obj ()
    let mutable clipboard: ITextClipboard option = None

    let currentClipboard () =
        lock gate (fun () -> clipboard)
        |> Option.defaultWith (fun () -> invalidOp "Буфер обмена Relaydo пока недоступен")

    let receive (context: RpcContext) (payload: byte[]) =
        task {
            match ClipboardText.decode (ReadOnlyMemory payload) with
            | Error error -> return raise (InvalidDataException error)
            | Ok text ->
                context.CancellationToken.ThrowIfCancellationRequested()
                do! (currentClipboard ()).WriteTextAsync text
                return [||]
        }

    do
        node.RegisterRpc(ClipboardText.PushMethod, Permission.Clipboard, receive)
        node.AddCapability ClipboardText.Capability

    member _.AttachClipboard(adapter: ITextClipboard option) =
        lock gate (fun () -> clipboard <- adapter)

    member _.SendAsync(deviceId: string) : Task =
        task {
            match node.TryGetSession deviceId with
            | None -> raise (PeerUnavailableException "Устройство не в сети")
            | Some session ->
                if not (session.PeerInfo |> Option.exists (fun info -> List.contains ClipboardText.Capability info.Capabilities)) then
                    invalidOp "На устройстве получателя недоступен плагин буфера обмена"
                let! text = (currentClipboard ()).ReadTextAsync()
                match text with
                | Some value when value.Length > 0 ->
                    let payload = ClipboardText.encode value
                    try
                        let! _ = node.CallAsync(deviceId, ClipboardText.PushMethod, payload)
                        ()
                    with :? RpcException as error when error.Status = RpcStatus.Forbidden ->
                        raise (RpcException(error.Status, "Устройство получателя не разрешило вам присылать текст в буфер обмена"))
                | _ -> invalidOp "В буфере обмена нет текста"
        }
