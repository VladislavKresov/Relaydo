namespace Relaydo.Core

open System
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

type AccessChoice = { Key: string; Label: string }

/// The requester supplies only a key. The host resolves the label, dependencies
/// and exact installed plugin revision from its own catalog at approval time.
type AccessInvitation internal (peer: PeerRecord, label: string, desktop: bool) =
    let result = TaskCompletionSource<bool * bool>(TaskCreationOptions.RunContinuationsAsynchronously)
    member _.Name = peer.Name
    member _.DeviceId = peer.DeviceId
    member _.Label = label
    member _.Desktop = desktop
    member _.Approve(always: bool) = result.TrySetResult(true, desktop && always) |> ignore
    member _.Reject() = result.TrySetResult(false,false) |> ignore
    member _.Ended = result.Task :> Task
    member internal _.Result = result.Task

type AccessRequests(node: Node, enabled: string -> bool, actions: ExtensionAction list, desktop: RemoteDesktopService option) =
    let listMethod, askMethod = "access.v1.list", "access.v1.ask"
    let capability = "access/1"
    let requested = Event<AccessInvitation>()
    let mutable active = false
    let recent = Collections.Generic.Dictionary<string,int64>()
    let mutable prompt: (AccessInvitation -> unit) option = None
    let view = Permission.RemoteView

    let catalog () =
        let standard name label permission =
            { Key = name; Label = label }, permission, Set.empty
        [ if enabled "chat" then yield standard "messages" "Присылать сообщения" Permission.Messages
          if enabled "clipboard" then yield standard "clipboard" "Читать буфер обмена по запросу" Permission.ReadClipboard
          if enabled "files" then yield standard "files" "Присылать файлы" Permission.ReceiveFiles
          if enabled "shared-folders" then
              yield standard "browse" "Просматривать и скачивать файлы из общих папок" Permission.BrowseFiles
              yield standard "write" "Изменять и удалять файлы в папках с разрешённой записью" Permission.WriteFiles
          if enabled "relay" then
              yield standard "relay" "Подключаться к другим устройствам через это устройство" Permission.Relay
              yield standard "visible" "Показывать это устройство соседям через запрашивающее устройство" Permission.ShareViaRelay
          if desktop |> Option.exists _.CanShare then
              yield standard "view" "Просматривать экран" view
              if desktop |> Option.exists _.CanHostControl then
                  yield standard "control" "Просматривать экран и управлять устройством" (view ||| Permission.RemoteControl)
              if desktop |> Option.exists _.CanHostAudio then
                  yield standard "audio" "Просматривать экран и слушать системный звук" (view ||| Permission.RemoteAudio)
          for action in actions do
              yield { Key = "action:" + action.Key; Label = "Запускать действие • " + action.Title }, Permission.None, Set.singleton action.Key
              if ExtensionLayout.tryRead action |> Option.bind _.Chat |> Option.isSome then
                  yield { Key = "history:" + action.Key; Label = "Использовать плагин и общую историю чатов • " + action.Title },
                        Permission.None, set [action.Key;action.HistoryKey] ]

    let available (peer: PeerRecord) =
        catalog ()
        |> List.filter (fun (_, flags, grants) ->
            not (Permission.has flags peer.Permissions && Set.isSubset grants peer.ExtensionGrants))

    let valid (ctx: RpcContext) (peer: PeerRecord) =
        if peer.PairedAt <> ctx.Peer.PairedAt || peer.RevokedByPeer || ctx.Session.IsClosed then invalidOp "Сопряжение изменилось"

    let current (ctx: RpcContext) =
        match node.TryGetSession ctx.Peer.DeviceId, node.Peers.TryFind ctx.Peer.DeviceId with
        | Some session, Some peer when obj.ReferenceEquals(session,ctx.Session) ->
            valid ctx peer
            peer
        | _ -> invalidOp "Подключение завершено"

    let list ctx (bytes: byte[]) =
        if bytes.Length <> 0 then invalidOp "Неверный запрос прав"
        let data = JsonObject()
        for choice,_,_ in available (current ctx) do data[choice.Key] <- JsonValue.Create choice.Label
        Task.FromResult(Encoding.UTF8.GetBytes(data.ToJsonString()))

    let request (ctx: RpcContext) (bytes: byte[]) =
        task {
            if bytes.Length < 1 || bytes.Length > 512 then invalidOp "Неверный запрос права"
            let peer = current ctx
            let key = Encoding.UTF8.GetString bytes
            let resolve p =
                available p |> List.tryFind (fun (item,_,_) -> item.Key = key)
                |> Option.defaultWith (fun () -> invalidOp "Право недоступно или уже выдано")
            let choice, flags, grants = resolve peer
            let invite = AccessInvitation(peer, choice.Label, Permission.has view flags)
            lock recent (fun () ->
                let now = Environment.TickCount64
                if active || (match recent.TryGetValue peer.DeviceId with | true,due -> due > now | _ -> false) then
                    invalidOp "Повторите запрос позже"
                active <- true
                recent[peer.DeviceId] <- now + 5000L)
            try
                use pause = desktop |> Option.map _.PauseInput() |> Option.toObj
                requested.Trigger invite
                prompt.Value invite
                let! completed = Task.WhenAny(invite.Ended, ctx.Session.Ended, Task.Delay(45000,ctx.CancellationToken))
                if not (obj.ReferenceEquals(completed,invite.Ended)) then invite.Reject()
                let! approved, always = invite.Result
                if approved && obj.ReferenceEquals(completed,invite.Ended) then
                    ctx.CancellationToken.ThrowIfCancellationRequested()
                    current ctx |> ignore
                    let updated =
                        node.Peers.Update(peer.DeviceId, fun p ->
                            valid ctx p
                            if resolve p <> (choice,flags,grants) then invalidOp "Право изменилось"
                            let trust = if always then Permission.remember flags else Permission.None
                            { p with Permissions = p.Permissions ||| flags ||| trust
                                     ExtensionGrants = Set.union p.ExtensionGrants grants })
                    if updated.IsNone then invalidOp "Сопряжение удалено"
                    lock recent (fun () -> recent.Remove peer.DeviceId |> ignore)
                    return [|1uy|]
                else return [|0uy|]
            finally
                invite.Reject()
                lock recent (fun () -> active <- false)
        }

    let ensure ctx (bytes: byte[]) =
        if bytes.Length < 1 || bytes.Length > 512 then invalidOp "Неверный запрос права"
        let peer = current ctx
        let key = Encoding.UTF8.GetString bytes
        match catalog () |> List.tryFind (fun (item,_,_) -> item.Key = key) with
        | None -> invalidOp "Функция недоступна на устройстве"
        | Some (_,flags,grants) when Permission.has flags peer.Permissions && Set.isSubset grants peer.ExtensionGrants ->
            Task.FromResult [|1uy|]
        | _ -> request ctx bytes

    member internal _.Requested = requested.Publish
    member _.Enable(handler: Action<AccessInvitation>) =
        prompt <- Some handler.Invoke
        node.RegisterRpc(listMethod, Permission.None, list)
        node.RegisterRpc(askMethod, Permission.None, request)
        node.RegisterRpc("access.v1.ensure", Permission.None, ensure)
        node.AddCapability capability

    member _.Supported(deviceId) =
        node.TryGetSession deviceId |> Option.bind _.PeerInfo
        |> Option.exists (fun info -> List.contains capability info.Capabilities)

    member _.ListAsync(deviceId) =
        task {
            let! bytes = node.CallAsync(deviceId,listMethod,[||])
            if bytes.Length > 262144 then invalidOp "Слишком большой список прав"
            match JsonNode.Parse(Encoding.UTF8.GetString bytes) with
            | :? JsonObject as obj when obj.Count <= 150 ->
                return [ for item in obj do
                             match Json.str obj item.Key with
                             | Some label when label.Length <= 512 && item.Key.Length <= 512 ->
                                 yield { Key = item.Key; Label = label }
                             | _ -> () ]
            | _ -> return invalidOp "Неверный список прав"
        }

    /// Called only on a user gesture, never by discovery, retries or background sync.
    member this.EnsureAsync(deviceId, key: string) =
        task {
            if this.Supported deviceId then
                let! bytes = node.CallAsync(deviceId,"access.v1.ensure",Encoding.UTF8.GetBytes key, TimeSpan.FromSeconds 50.)
                if bytes <> [|1uy|] then invalidOp "Запрос отклонён или время ожидания истекло."
        }

    member _.RequestAsync(deviceId, key: string) =
        task {
            let! bytes = node.CallAsync(deviceId,askMethod,Encoding.UTF8.GetBytes key, TimeSpan.FromSeconds 50.)
            return bytes = [|1uy|]
        }
