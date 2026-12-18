namespace Relaydo.Core

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Relaydo.Protocol

/// The descriptor is safe to share with an authorized peer. Local credentials stay in the adapter.
type ExtensionAction =
    { Id: string
      Title: string
      Revision: string
      Example: string
      Mode: string
      Choices: string
      Ui: string
      Shared: bool }
    member this.HistoryKey = this.Key + "/history"
    member this.Key = this.Id + "@" + this.Revision

type IExtensionAction =
    abstract Descriptor: ExtensionAction
    abstract InvokeAsync: caller: string * input: string * cancellation: CancellationToken -> Task<string>

module private ExtensionWire =
    let capability = "extensions/1"
    let listMethod = "extensions.v1.list"
    let invokeMethod = "extensions.v1.invoke"
    let utf8 = UTF8Encoding(false, true)

    let require condition =
        if not condition then raise (InvalidDataException "Некорректные данные расширения")

    let json limit (value: string) =
        require (utf8.GetByteCount value <= limit)
        use doc = JsonDocument.Parse(value, JsonDocumentOptions(MaxDepth = 32, AllowDuplicateProperties = false))
        value

    let parse (bytes: byte[]) =
        JsonNode.Parse(utf8.GetString bytes, documentOptions = JsonDocumentOptions(MaxDepth = 32, AllowDuplicateProperties = false))
        |> nonNull

    let field (o: JsonObject) key = Json.str o key |> Option.defaultWith (fun () -> invalidOp "Некорректный запрос расширения")

    let validate (action: ExtensionAction) =
        require (action.Id.Length > 0 && action.Id.Length <= 96 &&
                 action.Id |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || ".-_".Contains c))
        require (action.Title.Length > 0 && action.Title.Length <= 100 && not (action.Title |> Seq.exists Char.IsControl))
        require (action.Revision.Length = 64 && action.Revision |> Seq.forall Uri.IsHexDigit)
        require (List.contains action.Mode [ "call"; "stream"; "events" ])
        json 8192 action.Ui |> ignore
        json 1024 action.Choices |> ignore
        json 1024 action.Example |> ignore
        action

    let encode (node: JsonNode) = utf8.GetBytes(node.ToJsonString())

    let catalog actions =
        let entries = JsonArray()
        for action: ExtensionAction in actions do
            let o = JsonObject()
            o["id"] <- JsonValue.Create action.Id
            o["title"] <- JsonValue.Create action.Title
            o["revision"] <- JsonValue.Create action.Revision
            o["example"] <- JsonValue.Create action.Example
            o["mode"] <- JsonValue.Create action.Mode
            o["choices"] <- JsonNode.Parse action.Choices
            if action.Ui <> "{}" then o["ui"] <- JsonNode.Parse action.Ui
            if action.Shared then o["sharedChat"] <- JsonValue.Create true
            entries.Add o
        encode entries

    let readCatalog (bytes: byte[]) =
        require (bytes.Length <= Message.MaxRpcPayload)
        let entries = (parse bytes).AsArray()
        require (entries.Count <= 64)
        [ for entry in entries do
              let o = (nonNull entry).AsObject()
              yield validate { Id = field o "id"; Title = field o "title"
                               Revision = field o "revision"; Example = field o "example"
                               Mode = Json.str o "mode" |> Option.defaultValue "call"
                               Shared = Json.bool o "sharedChat" = Some true
                               Ui = match o["ui"] with null -> "{}" | u -> u.ToJsonString()
                               Choices = match o["choices"] with null -> "{}" | c -> c.ToJsonString() } ]

    let request (action: ExtensionAction) input =
        let o = JsonObject()
        o["key"] <- JsonValue.Create action.Key
        o["input"] <- JsonValue.Create(json 32768 input)
        encode o

/// Only this broker sees sessions and grants. Extensions cannot register network handlers.
[<Sealed>]
type ExtensionService(node: Node, actions: IExtensionAction[], log: ILogger) =
    let slots = new SemaphoreSlim(4, 4)
    let catalog =
        actions |> Array.map (fun implementation ->
            let action = ExtensionWire.validate implementation.Descriptor
            let concurrency = if action.Mode = "call" then 1 else 4
            action.Key, (action, implementation, new SemaphoreSlim(concurrency, concurrency))) |> Map.ofArray

    let streamGrants () =
        node.Peers.All
        |> Seq.collect (fun peer ->
            peer.ExtensionGrants |> Seq.choose (fun key ->
                match catalog.TryFind key with
                | Some(action, _, _) when action.Mode <> "call" && not peer.RevokedByPeer -> Some(peer.DeviceId, key)
                | _ -> None))
        |> Set.ofSeq

    let watchGrants () =
        let gate = obj()
        let mutable previous = streamGrants ()
        node.Peers.Changed.Add(fun () ->
            let revoked =
                lock gate (fun () ->
                    let next = streamGrants ()
                    let removed = Set.difference previous next
                    previous <- next
                    removed)
            for device, key in revoked do
                let _, implementation, _ = catalog[key]
                task {
                    try
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let! _ = implementation.InvokeAsync(device, """{"op":"cancelAll"}""", deadline.Token)
                        ()
                    with _ -> log.LogWarning("Stream cancellation failed for {Device}", device)
                } |> ignore)

    let current (ctx: RpcContext) =
        match node.TryGetSession ctx.Peer.DeviceId, node.Peers.TryFind ctx.Peer.DeviceId with
        | Some session, Some peer when obj.ReferenceEquals(session, ctx.Session) && not session.IsClosed &&
                                      not peer.RevokedByPeer && peer.PairedAt = ctx.Peer.PairedAt -> peer
        | _ -> invalidOp "Сеанс завершён"

    let list (ctx: RpcContext) (payload: byte[]) =
        ExtensionWire.require (payload.Length = 0)
        let peer = current ctx
        catalog |> Map.toList |> List.choose (fun (key, (action, _, _)) ->
            if peer.ExtensionGrants.Contains key then
                Some { action with Shared = peer.ExtensionGrants.Contains action.HistoryKey }
            else None)
        |> ExtensionWire.catalog |> Task.FromResult

    let invoke (ctx: RpcContext) (payload: byte[]) =
        task {
            let peer = current ctx
            if peer.ExtensionGrants.IsEmpty then raise (RpcException(RpcStatus.Forbidden, "Действие недоступно"))
            let key, input =
                try
                    // A UTF-8 input can expand to six times its size in a JSON string.
                    ExtensionWire.require (payload.Length <= 6 * 32768 + 512)
                    let request = (ExtensionWire.parse payload).AsObject()
                    ExtensionWire.field request "key", ExtensionWire.field request "input" |> ExtensionWire.json 32768
                with _ -> invalidOp "Некорректный запрос расширения"
            if not (peer.ExtensionGrants.Contains key && catalog.ContainsKey key) then
                raise (RpcException(RpcStatus.Forbidden, "Действие недоступно"))
            let action, implementation, gate = catalog[key]
            if not (gate.Wait 0) then invalidOp "Действие уже выполняется"
            try
                if not (slots.Wait 0) then invalidOp "Слишком много запросов"
                try
                    use timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken)
                    timeout.CancelAfter(TimeSpan.FromSeconds 10.)
                    use subscription =
                        node.Peers.Changed.Subscribe(fun () ->
                            let allowed =
                                node.Peers.TryFind peer.DeviceId
                                |> Option.exists (fun p -> not p.RevokedByPeer && p.PairedAt = peer.PairedAt && p.ExtensionGrants.Contains key)
                            if not allowed then
                                try timeout.Cancel() with :? ObjectDisposedException -> ())
                    if not ((current ctx).ExtensionGrants.Contains key) then raise (RpcException(RpcStatus.Forbidden, "Доступ отозван"))
                    log.LogInformation("Invoking {Action} for {Peer}", action.Id, peer.DeviceId)
                    let! result =
                        task {
                            try
                                let! output = implementation.InvokeAsync(peer.DeviceId, input, timeout.Token)
                                return ExtensionWire.json 65536 output
                            with _ ->
                                log.LogWarning("Invocation failed for {Action} by {Peer}", action.Id, peer.DeviceId)
                                return invalidOp "Расширение не ответило или вернуло ошибку"
                        }
                    if not ((current ctx).ExtensionGrants.Contains key) then raise (RpcException(RpcStatus.Forbidden, "Доступ отозван"))
                    log.LogInformation("Completed {Action} for {Peer}", action.Id, peer.DeviceId)
                    return ExtensionWire.utf8.GetBytes result
                finally
                    slots.Release() |> ignore
            finally
                gate.Release() |> ignore
        }

    let remote deviceId methodName bytes =
        match node.TryGetSession deviceId with
        | Some session when session.PeerInfo |> Option.exists (fun info -> List.contains ExtensionWire.capability info.Capabilities) ->
            session.CallAsync(methodName, bytes, TimeSpan.FromSeconds 15., CancellationToken.None)
        | _ -> invalidOp "Устройство недоступно или не поддерживает Relaydo API v1"

    do
        if catalog.Count <> actions.Length || catalog.Count > 64 then invalidArg "actions" "Invalid extension catalog"
        if not catalog.IsEmpty then
            if actions |> Array.exists (fun a -> a.Descriptor.Mode <> "call") then watchGrants ()
            node.RegisterRpc(ExtensionWire.listMethod, Permission.None, list)
            node.RegisterRpc(ExtensionWire.invokeMethod, Permission.None, invoke)
            node.AddCapability ExtensionWire.capability

    member _.Actions = catalog |> Map.toList |> List.map (fun (_, (action, _, _)) -> action)

    member _.SetAllowed(deviceId, action: ExtensionAction, allowed) =
        if not (catalog.ContainsKey action.Key) then invalidArg "action" "Unknown action"
        let updated =
            node.Peers.Update(deviceId, fun peer ->
                let grants = if allowed then peer.ExtensionGrants.Add action.Key else peer.ExtensionGrants.Remove(action.Key).Remove(action.HistoryKey)
                { peer with ExtensionGrants = grants })
        if updated.IsNone then invalidOp "Устройство не спарено"
        log.LogInformation("Access to {Action} for {Peer} set to {Allowed}", action.Id, deviceId, allowed)

    member _.SetShared(deviceId, action: ExtensionAction, allowed) =
        if not (catalog.ContainsKey action.Key) then invalidArg "action" "Unknown action"
        let updated =
            node.Peers.Update(deviceId, fun peer ->
                if allowed && not (peer.ExtensionGrants.Contains action.Key) then invalidOp "Сначала разрешите плагин"
                let grants =
                    if allowed then peer.ExtensionGrants.Add action.HistoryKey
                    else peer.ExtensionGrants.Remove action.HistoryKey
                { peer with ExtensionGrants = grants })
        if updated.IsNone then invalidOp "Устройство не спарено"
        log.LogInformation("Shared chat grant {Action} for {Peer} set to {Allowed}", action.Id, deviceId, allowed)

    /// In-process entry point. Never infer a local caller from a wire field.
    member internal _.InvokeHostedAsync(caller, action: ExtensionAction, input: string) =
        task {
            let _, implementation, gate = catalog[action.Key]
            if not (gate.Wait 0) then invalidOp "Действие уже выполняется"
            try
                if not (slots.Wait 0) then invalidOp "Слишком много запросов"
                try
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                    let! output = implementation.InvokeAsync(caller, ExtensionWire.json 32768 input, timeout.Token)
                    return ExtensionWire.json 65536 output
                finally slots.Release() |> ignore
            finally gate.Release() |> ignore
        }

    member _.ListAsync(deviceId) =
        task {
            let! bytes = remote deviceId ExtensionWire.listMethod [||]
            return ExtensionWire.readCatalog bytes
        }

    member this.InvokeAsync(deviceId, action, input) =
        task {
            if deviceId = node.DeviceId then
                return! this.InvokeHostedAsync(node.DeviceId, action, input)
            else
                let! bytes = remote deviceId ExtensionWire.invokeMethod (ExtensionWire.request action input)
                return ExtensionWire.utf8.GetString bytes |> ExtensionWire.json 65536
        }
