namespace Relaydo.Core

open System
open System.Collections.Generic
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Relaydo.Protocol

type SharedTurn = { Question: string; Answer: string; Failed: bool; Running: bool }
type SharedPage =
    { Id: Guid
      Count: int
      Earlier: int
      Chats: (Guid * string) list
      Turns: SharedTurn list
      Busy: bool
      CanCancel: bool
      Warning: string }

/// History is authoritative on the plugin host. No provider credentials or client-supplied
/// transcript is accepted by this endpoint. Only an authenticated session can select a peer.
type SharedChats internal
    (node: Node, api: ExtensionService, directory: string,
     generate: string -> ExtensionAction -> string -> ActionRun -> Task<unit>) =
    let route = "extensions.chat.v1"
    let gate = obj()
    let stores = Dictionary<string, PluginChats>()
    let active = Dictionary<Guid, string * ActionRun * ExtensionAction>()
    let mutable stopped = false
    let actions =
        api.Actions |> List.choose (fun action ->
            ExtensionLayout.tryRead action |> Option.bind _.Chat
            |> Option.map (fun (field, _) -> action.Key, (action, field))) |> Map.ofList

    let check (ctx: RpcContext option) (action: ExtensionAction) =
        match ctx with
        | None -> node.DeviceId
        | Some c ->
            match node.TryGetSession c.Peer.DeviceId, node.Peers.TryFind c.Peer.DeviceId with
            | Some session, Some peer when obj.ReferenceEquals(session, c.Session) && not session.IsClosed &&
                                           not peer.RevokedByPeer && peer.PairedAt = c.Peer.PairedAt &&
                                           peer.ExtensionGrants.Contains action.Key && peer.ExtensionGrants.Contains action.HistoryKey ->
                peer.DeviceId
            | _ -> raise (RpcException(RpcStatus.Forbidden, "Нет доступа к общей истории"))

    let start caller (action: ExtensionAction) field (store: PluginChats) (chat: PluginChat) (input: JsonObject) =
        if active.Count >= 4 then invalidOp "Слишком много одновременных запросов"
        let question = Json.str input field |> Option.defaultValue ""
        if String.IsNullOrWhiteSpace question then invalidOp "Введите сообщение"
        if input.ContainsKey "history" then invalidOp "История формируется на хосте"
        let previous =
            chat.Turns |> List.rev |> List.choose (fun (q, run) ->
                if run.Failed || run.IsRunning then None else Some(q, run.Output))
            |> List.truncate 20 |> List.rev
        let payload = ExtensionLayout.withHistory (input.ToJsonString()) previous
        let run = ActionRun()
        store.Open chat
        store.Record(question, run)
        active[chat.Id] <- caller, run, action
        Task.Run(Func<Task>(fun () ->
            task {
                try
                    try
                        if not run.Cancelled then do! generate caller action payload run
                    with _ ->
                        run.Fail()
                        run.Append "Не удалось получить ответ плагина"
                    if run.Cancelled then run.Append "Остановлено"
                finally
                    lock gate (fun () ->
                        run.Finish()
                        active.Remove chat.Id |> ignore)
            })) |> ignore

    let number o name = Json.int64 o name |> Option.defaultValue 0L |> int
    let respond ctx (req: JsonObject) =
        let key = Json.str req "key" |> Option.defaultValue ""
        let action, field = actions.TryFind key |> Option.defaultWith (fun () -> invalidOp "Чат недоступен")
        let caller = check ctx action
        let store =
            match stores.TryGetValue key with
            | true, store -> store
            | _ ->
                let store = PluginChats(directory, node.DeviceId, "shared-v1", key)
                stores.Add(key, store)
                store
        let op = Json.str req "op" |> Option.defaultValue ""
        let id = Json.guid req "id" |> Option.defaultValue Guid.Empty
        let mutable chat =
            if id <> Guid.Empty then
                store.All |> List.tryFind (fun c -> c.Id = id)
                |> Option.defaultWith (fun () -> invalidOp "Диалог удалён. Обновите список.")
            elif op = "latest" && not store.All.IsEmpty then store.All.Head
            else
                store.New()
                store.Current
        let count = chat.Turns.Length
        if op <> "read" && op <> "stream" && op <> "poll" && op <> "latest" && number req "count" <> count then
            invalidOp "Диалог изменился на другом устройстве. Обновите его перед отправкой."
        match op with
        | "send" ->
            if active.ContainsKey chat.Id then invalidOp "В этом чате уже формируется ответ"
            start caller action field store chat ((nonNull req["input"]).AsObject())
        | "cancel" ->
            match active.TryGetValue chat.Id with
            | true, (owner, run, _) when owner = caller || ctx.IsNone -> run.Cancel()
            | _ -> invalidOp "Остановить ответ можно на устройстве отправителя или на хосте"
        | "delete" when ctx.IsNone && id <> Guid.Empty && not (active.ContainsKey id) ->
            store.Open chat
            store.DeleteCurrent()
            chat <- store.Current
        | "read" | "stream" | "poll" | "latest" -> ()
        | _ -> invalidOp "Операция недоступна"

        let result = JsonObject()
        let turns = chat.Turns |> List.toArray
        let until = number req "before"
        let last =
            if op = "poll" && number req "count" = count && not (active.ContainsKey chat.Id) then 0
            elif until > 0 then min turns.Length until
            else turns.Length
        let page = JsonArray()
        let mutable remaining = 600000
        let mutable index = last
        // At most one 64K UTF-16 answer plus a 32KiB question always fits, even escaped.
        let limit =
            if op = "stream" && number req "count" = count && active.ContainsKey chat.Id then 1
            else 20
        while index > 0 && last-index < limit && remaining > 0 do
            let q, run = turns[index-1]
            let item = JsonObject()
            item["q"] <- JsonValue.Create q
            item["a"] <- JsonValue.Create run.Output
            item["running"] <- JsonValue.Create run.IsRunning
            item["failed"] <- JsonValue.Create run.Failed
            remaining <- remaining - item.ToJsonString().Length
            if remaining >= 0 then
                index <- index - 1
                page.Insert(0, item)
        result["earlier"] <- JsonValue.Create index
        result["turns"] <- page
        result["count"] <- JsonValue.Create turns.Length
        result["id"] <- JsonValue.Create(if turns.Length = 0 then Guid.Empty else chat.Id)
        result["busy"] <- JsonValue.Create(active.ContainsKey chat.Id)
        let canCancel =
            match active.TryGetValue chat.Id with
            | true, (owner, _, _) -> owner = caller || ctx.IsNone
            | _ -> false
        result["cancel"] <- JsonValue.Create canCancel
        result["warning"] <- JsonValue.Create store.Warning
        result["chats"] <- Json.ofObjects [
            for c in store.All |> Seq.truncate 512 do
                let entry = JsonObject()
                entry["id"] <- JsonValue.Create c.Id
                entry["title"] <- JsonValue.Create c.Title
                entry["time"] <- Json.timeValue c.Updated
                yield entry ]
        check ctx action |> ignore
        result

    let handle ctx (bytes: byte[]) =
        if bytes.Length > 33792 then invalidOp "Сократите сообщение"
        let request = (JsonNode.Parse(Encoding.UTF8.GetString bytes) |> nonNull).AsObject()
        lock gate (fun () ->
            if stopped then invalidOp "Relaydo завершает работу"
            let result = respond ctx request
            Encoding.UTF8.GetBytes(result.ToJsonString()))

    let revocations =
        node.Peers.Changed.Subscribe(fun () ->
            lock gate (fun () ->
                for KeyValue(_, (caller, run, action)) in active do
                    if caller <> node.DeviceId then
                        match node.Peers.TryFind caller with
                        | Some peer when not peer.RevokedByPeer && peer.ExtensionGrants.Contains action.Key &&
                                         peer.ExtensionGrants.Contains action.HistoryKey -> ()
                        | _ -> run.Cancel()))

    do
        if not actions.IsEmpty then
            node.RegisterRpc(route, Permission.None, fun ctx bytes -> Task.Run(fun () -> handle (Some ctx) bytes))
            node.AddCapability route

    member _.RequestAsync(device, action: ExtensionAction, op: string, id: Guid, count: int, input: string, before: int) =
        task {
            let request = JsonObject()
            request["key"] <- JsonValue.Create action.Key
            request["op"] <- JsonValue.Create op
            request["id"] <- JsonValue.Create id
            request["count"] <- JsonValue.Create count
            request["before"] <- JsonValue.Create before
            if op = "send" then request["input"] <- JsonNode.Parse input
            let bytes = Encoding.UTF8.GetBytes(request.ToJsonString())
            let! reply =
                if device = node.DeviceId then Task.Run(fun () -> handle None bytes)
                else
                    match node.TryGetSession device with
                    | Some session -> session.CallAsync(route, bytes, TimeSpan.FromSeconds 15., CancellationToken.None)
                    | None -> invalidOp "Устройство недоступно"
            let root = (JsonNode.Parse(Encoding.UTF8.GetString reply) |> nonNull).AsObject()
            let flag o name = Json.bool o name = Some true
            let text o name = Json.str o name |> Option.defaultValue ""
            return
                { Id = Json.guid root "id" |> Option.defaultValue Guid.Empty
                  Count = number root "count"
                  Earlier = number root "earlier"
                  Busy = flag root "busy"
                  CanCancel = flag root "cancel"
                  Warning = text root "warning"
                  Chats = [ for item in Json.array root "chats" do
                                let date = Json.time item "time" |> Option.defaultValue DateTimeOffset.MinValue
                                yield (Json.guid item "id").Value, date.LocalDateTime.ToString("dd.MM HH:mm") + "  ·  " + text item "title" ]
                  Turns = [ for t in Json.array root "turns" do
                                yield { Question = text t "q"; Answer = text t "a"; Running = flag t "running"; Failed = flag t "failed" } ] }
        }

    member _.Stop() =
        revocations.Dispose()
        lock gate (fun () ->
            stopped <- true
            for _, run, _ in active.Values do run.Cancel())
