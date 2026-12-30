namespace Relaydo.ViewModels

open Relaydo
open System
open System.Collections.ObjectModel
open System.Text.Json.Nodes
open System.Text.Json
open System.Threading.Tasks
open CommunityToolkit.Mvvm.Input
open Relaydo.Core
open Relaydo.Protocol

/// One chat bubble.
type ChatItemViewModel(message: ChatMessage, retry: Guid -> unit) =
    inherit ViewModelBase()
    let retryCommand = RelayCommand(fun () -> retry message.Id)

    member _.Id = message.Id
    member _.Text = message.Text
    member _.IsOutgoing = message.Direction = Outgoing
    member _.IsIncoming = message.Direction = Incoming
    member _.TimeText = message.At.LocalDateTime.ToString("g", Format.culture ())

    member _.StateText =
        match message.Direction, message.State with
        | Incoming, _ -> ""
        | Outgoing, Pending -> (Locale.Text("ждёт отправки", "queued"))
        | Outgoing, Delivered -> (Locale.Text("доставлено", "delivered"))
        | Outgoing, Refused reason -> (Locale.Text($"не принято: {LocalText.error reason}", $"not accepted: {LocalText.error reason}"))

    member _.CanRetry =
        match message.State with
        | Refused _ -> true
        | _ -> false

    member _.RetryCommand = retryCommand

/// A file or folder in a shared folder of the other device.
type RemoteEntryViewModel(entry: DirEntry, openDir: string -> unit, download: string -> unit) =
    inherit ViewModelBase()
    let openCommand = RelayCommand(fun () -> openDir entry.Name)
    let downloadCommand = RelayCommand(fun () -> download entry.Name)

    member _.Name = entry.Name
    member _.IsDirectory = entry.IsDirectory
    member _.Icon = if entry.IsDirectory then "📁" else "📄"
    member _.SizeText = if entry.IsDirectory then "" else Format.bytes entry.Size
    member _.ModifiedText = entry.Modified.LocalDateTime.ToString("g", Format.culture ())
    member _.OpenCommand = openCommand
    member _.DownloadCommand = downloadCommand

type ActionGrantViewModel(runtime: AppRuntime, deviceId: string, action: ExtensionAction, report: string -> unit) as this =
    inherit ViewModelBase()

    member _.Label =
        let changed =
            runtime.Peers.TryFind deviceId
            |> Option.exists (fun peer ->
                not (peer.ExtensionGrants.Contains action.Key) &&
                peer.ExtensionGrants |> Seq.exists (fun k -> k.StartsWith(action.Id + "@", StringComparison.Ordinal)))
        let suffix = if changed then (Locale.Text(" · версия изменилась, разрешите заново", " · version changed, grant access again")) else ""
        $"{action.Id} · {action.Title}{suffix}"
    member _.IsChat = ExtensionLayout.tryRead action |> Option.bind _.Chat |> Option.isSome
    member _.Refresh() =
        this.Notify(nameof this.Allowed)
        this.Notify(nameof this.Shared)
        this.Notify(nameof this.Label)
    member _.Shared
        with get () =
            runtime.Peers.TryFind deviceId
            |> Option.exists (fun peer -> peer.ExtensionGrants.Contains action.HistoryKey)
        and set value =
            try
                if value && runtime.RemoteDesktop |> Option.exists _.UnderControl then invalidOp (Locale.Text("Сначала завершите удалённое управление.", "End remote control first."))
                runtime.Extensions.SetShared(deviceId, action, value)
            with ex -> report (LocalText.error ex.Message)
            this.Refresh()
    member _.Allowed
        with get () =
            runtime.Peers.TryFind deviceId
            |> Option.exists (fun peer -> peer.ExtensionGrants.Contains action.Key)
        and set value =
            try
                if value && runtime.RemoteDesktop |> Option.exists _.UnderControl then invalidOp (Locale.Text("Сначала завершите удалённое управление.", "End remote control first."))
                runtime.Extensions.SetAllowed(deviceId, action, value)
            with ex -> report (LocalText.error ex.Message)
            this.Refresh()

type ActionFieldViewModel(name: string, value: JsonNode, options: string list) =
    inherit ViewModelBase()
    let kind = value.GetValueKind()
    let mutable text = if kind = JsonValueKind.String then value.ToString() else value.ToJsonString()
    let mutable flag = kind = JsonValueKind.True
    let values = ObservableCollection<string>(options)
    member _.Name = name
    member _.Options = values
    member _.Switch = kind = JsonValueKind.True || kind = JsonValueKind.False
    member this.Select = not this.Switch && not options.IsEmpty
    member this.Edit = not this.Switch && not this.Select
    member this.Text
        with get () = text
        and set v = if not (obj.ReferenceEquals(v, null)) then this.SetProperty(&text, v) |> ignore
    member this.Flag
        with get () = flag
        and set v = this.SetProperty(&flag, v) |> ignore
    member this.Value() : JsonNode =
        if this.Switch then JsonValue.Create flag
        elif kind = JsonValueKind.Number then
            match JsonNode.Parse text with
            | NonNull number when number.GetValueKind() = JsonValueKind.Number -> number
            | _ -> invalidOp (Locale.Text($"Введите число для {name}", $"Enter a number for {name}"))
        else nonNull (JsonValue.Create text) :> JsonNode

type RemoteActionViewModel(service: AutomationService, deviceId: string, action: ExtensionAction, actions: ExtensionAction list) as this =
    inherit ViewModelBase()
    let chats = lazy (service.Chats(deviceId, action.Key))
    let rule = service.Rule(deviceId, action.Key)
    let mutable input = rule |> Option.map snd |> Option.defaultValue action.Example
    let mutable output = ""
    let mutable running = false
    let sources = actions |> List.filter (fun a -> action.Mode = "call" && a.Mode = "events")
    let triggers () = [ (Locale.Text("Вручную", "Manually")); (Locale.Text("При подключении", "On connection")) ] @ (sources |> List.map (fun a -> (Locale.Text("Событие · ", "Event · ")) + a.Id))
    let mutable index =
        match rule with
        | Some("connected", _) -> 1
        | Some(key, _) -> sources |> List.tryFindIndex (fun a -> a.Key = key) |> Option.map ((+) 2) |> Option.defaultValue 0
        | _ -> 0
    let status = DisplayText((fun () -> this.Notify(nameof this.Status)), (fun () -> if rule.IsSome then (Locale.Text("Правило сохранено", "Rule saved")) else ""))
    let fields =
        match JsonNode.Parse input, JsonNode.Parse action.Choices with
        | (:? JsonObject as values), (:? JsonObject as choices)
            when values.Count <= 32 && values |> Seq.forall (fun kv -> kv.Value :? JsonValue) ->
            Some [ for pair in values do
                       let options =
                           match choices[pair.Key] with
                           | :? JsonArray as opts -> opts |> Seq.choose (fun v -> Option.ofObj v |> Option.map string) |> Seq.toList
                           | _ -> []
                       yield ActionFieldViewModel(pair.Key, nonNull pair.Value, options) ]
        | _ -> None
    let parameters () =
        match fields with
        | None -> input
        | Some items ->
            let result = JsonObject()
            for field in items do result[field.Name] <- field.Value()
            result.ToJsonString()
    let layout = if fields.IsSome then ExtensionLayout.tryRead action else None
    let invoke = RelayCommand(fun () ->
        try
            service.Start(deviceId, action, parameters ()) |> ignore
            this.Refresh()
        with ex -> this.Output <- LocalText.error ex.Message)
    let cancel = RelayCommand(fun () -> service.Find(deviceId, action.Key) |> Option.iter (fun run -> run.Cancel()))
    let save = RelayCommand(fun () ->
        try
            let source = if index >= 2 then Some sources[index - 2] else None
            let key = if index = 1 then "connected" else source |> Option.map (fun a -> a.Key) |> Option.defaultValue ""
            service.Configure(deviceId, action, key, source, if index <= 0 then "" else parameters ())
            status.Show(fun () -> if key = "" then (Locale.Text("Правило удалено", "Rule removed")) else (Locale.Text("Правило сохранено", "Rule saved")))
        with ex -> status.Error ex.Message)

    member _.Label = $"{action.Id} · {action.Title}"
    member _.Descriptor = action
    member _.IsChat = (layout |> Option.bind _.Chat).IsSome
    member _.IsHost = service.IsHost deviceId
    member _.Shared = (service.IsHost deviceId || action.Shared) && (layout |> Option.bind _.Chat).IsSome
    member _.CanOpenPrivate = action.Shared && not (service.IsHost deviceId) && (layout |> Option.bind _.Chat).IsSome
    member _.ReloadChoicesAsync() =
        task {
            let! json = service.LoadChoicesAsync(deviceId, action)
            let data = (JsonNode.Parse json |> nonNull).AsObject()
            for field in fields.Value do
                if field.Select then
                    match data[field.Name] with
                    | :? JsonArray as items when items.Count > 0 && items.Count <= 100 ->
                        let names = items |> Seq.map (fun v -> (nonNull v).GetValue<string>()) |> Seq.toList
                        if names |> List.forall (fun n -> not (String.IsNullOrWhiteSpace n) && n.Length <= 128 && not (Seq.exists Char.IsControl n)) then
                            let previous = field.Text
                            field.Options.Clear()
                            for n in names do field.Options.Add n
                            field.Text <- if List.contains previous names then previous else names.Head
                    | _ -> ()
            return data["_status"] |> Option.ofObj |> Option.map string |> Option.defaultValue ""
        }
    member _.PrivateCopy() = RemoteActionViewModel(service, deviceId, { action with Shared = false }, actions)
    member _.RequestAsync(op, id, count, question, before) =
        let input =
            if op = "send" then
                let field, _ = layout.Value.Chat.Value
                let values = JsonNode.Parse(parameters ()) |> nonNull
                values[field] <- JsonValue.Create(question: string)
                values.ToJsonString()
            else ""
        service.Shared.RequestAsync(deviceId, action, op, id, count, input, before)
    // The device and its actions can outlive a language change. Resolve labels
    // when the page opens, keeping the original layout for all action requests.
    member _.Layout = layout |> Option.bind (fun _ -> ExtensionLayout.tryReadLocalized Locale.Language action)
    member _.HasLayout = layout.IsSome
    member _.ShowAutomation = layout |> Option.forall (fun screen -> screen.Chat.IsNone)
    member _.Title = action.Title
    member _.Chats = chats.Value
    member _.Turns = chats.Value.Current.Turns
    member _.SubmitLayout() =
        match layout |> Option.bind _.Chat with
        | None -> service.Start(deviceId, action, parameters ())
        | Some(name, _) ->
            let prompt = fields.Value |> List.find (fun f -> f.Name = name)
            let question = prompt.Text
            if String.IsNullOrWhiteSpace question then invalidOp (Locale.Text("Введите сообщение", "Enter a message"))
            let history =
                [ for q, run in this.Turns |> List.rev |> List.truncate 20 |> List.rev do
                    if not run.IsRunning && not run.Failed then yield q, run.Output ]
            let payload = ExtensionLayout.withHistory (parameters ()) history
            let run = service.Start(deviceId, action, payload)
            chats.Value.Record(question, run)
            prompt.Text <- ""
            run
    member _.CurrentRun = service.Find(deviceId, action.Key)
    member _.StartLabel = if action.Mode = "events" then (Locale.Text("Подписаться", "Subscribe")) else (Locale.Text("Выполнить", "Run"))
    member _.Fields = fields |> Option.defaultValue []
    member _.Raw = fields.IsNone
    member _.Triggers = triggers ()
    member _.Index
        with get () = index
        and set value = if value >= 0 && value <= sources.Length + 1 then this.SetProperty(&index, value) |> ignore
    member _.Input
        with get () = input
        and set value = this.SetProperty(&input, value) |> ignore
    member _.Output
        with get () = output
        and set value = this.SetProperty(&output, value) |> ignore
    member _.Status
        with get () = status.Value
        and set v = status.Value <- v
    member _.Running = running
    member _.CanStop = running && (action.Mode <> "call" || index >= 2)
    member _.InvokeCommand = invoke
    member _.CancelCommand = cancel
    member _.SaveCommand = save
    member internal _.RefreshLanguage() =
        this.Notify(nameof this.StartLabel)
        this.Notify(nameof this.Status)
        this.Notify(nameof this.Triggers)
        this.Notify(nameof this.Index)
    member _.Refresh() =
        service.Find(deviceId, action.Key) |> Option.iter (fun run ->
            this.Output <- run.Output
            if running <> run.IsRunning then
                running <- run.IsRunning
                this.Notify(nameof this.Running)
                this.Notify(nameof this.CanStop))

type FunctionAccessViewModel(label: string, request: unit -> Task) =
    inherit ViewModelBase()
    let command = AsyncRelayCommand(Func<Task>(request))
    member _.Label = LocalText.permission label
    member _.RequestCommand = command

/// The page of one paired device: permissions, chat, sending files, its shared folders.
type DeviceViewModel(runtime: AppRuntime, deviceId: string, ui: unit -> IUiServices | null, report: string -> unit) as this =
    inherit ViewModelBase()

    let node = runtime.Node
    let chat = runtime.Chat
    let clipboard = runtime.Clipboard
    let transfers = runtime.Transfers
    let files () = transfers |> Option.defaultWith (fun () -> invalidOp (Locale.Text("Плагин передачи файлов выключен", "The file transfer plugin is disabled.")))
    let messages = ObservableCollection<ChatItemViewModel>()
    let roots = ObservableCollection<SharedRoot>()
    let entries = ObservableCollection<RemoteEntryViewModel>()

    let mutable draft = ""
    let mutable selectedRoot: SharedRoot option = None
    let mutable remotePath = ""
    let remoteMessage = DisplayText((fun () -> this.Notify(nameof this.RemoteMessage)), (fun () -> ""))
    let mutable remoteBusy = false
    let mutable navigationRevision = 0
    let mutable dropHint = false
    let mutable snapshot: ClipboardPart list = []
    let mutable clipboardSummary: unit -> string = fun () -> ""
    let mutable clipboardPreview = ""
    let mutable clipboardImage: Avalonia.Media.Imaging.Bitmap | null = null
    let clipboardPaths = ObservableCollection<string>()

    let grants = runtime.Extensions.Actions |> List.map (fun action -> ActionGrantViewModel(runtime, deviceId, action, report))
    let remoteActions = ObservableCollection<RemoteActionViewModel>()
    let pendingActions = ObservableCollection<FunctionAccessViewModel>()
    let mutable missing = Set.empty<string>
    let actionStatus = DisplayText((fun () -> this.Notify(nameof this.ActionStatus)), (fun () -> ""))
    let mutable quality = 0
    let mutable listen = false
    let mutable loadedSession = None
    let refreshActions =
        AsyncRelayCommand(fun () ->
            task {
                loadedSession <- node.TryGetSession deviceId
                pendingActions.Clear()
                missing <- Set.empty
                let previous = Seq.toList remoteActions
                remoteActions.Clear()
                actionStatus.Show(fun () -> (Locale.Text("Загрузка…", "Loading…")))
                try
                    if runtime.Access.Supported deviceId then
                        let! available = runtime.Access.ListAsync deviceId
                        missing <- available |> List.map _.Key |> Set.ofList
                        for item in available do
                            if item.Key.StartsWith("action:",StringComparison.Ordinal) || item.Key.StartsWith("history:",StringComparison.Ordinal) then
                                let ask () = this.RequestFeature(item.Key)
                                pendingActions.Add(FunctionAccessViewModel(item.Label,ask))
                    this.Notify(nameof this.AskRelay)
                    this.Notify(nameof this.AskVisibility)
                    this.Notify(nameof this.CanUpload)
                    this.Notify(nameof this.AskBrowse)
                    let! actions =
                        match loadedSession |> Option.bind _.PeerInfo with
                        | Some info when not (List.contains "extensions/1" info.Capabilities) -> Task.FromResult []
                        | _ -> runtime.Extensions.ListAsync deviceId
                    for action in actions do
                        match previous |> List.tryFind (fun vm -> vm.HasLayout && vm.Descriptor = action) with
                        | Some vm -> remoteActions.Add vm
                        | None -> remoteActions.Add(RemoteActionViewModel(runtime.Automations, deviceId, action, actions))
                    if actions.IsEmpty && pendingActions.Count = 0 then
                        actionStatus.Show(fun () -> (Locale.Text("На этом устройстве пока нет доступных приложений или команд.", "No apps or actions are available on this device yet.")))
                    else this.ActionStatus <- ""
                with ex -> actionStatus.Error ex.Message
            } :> Task)

    let peer () = node.Peers.TryFind deviceId
    let permissions () = peer () |> Option.map (fun p -> p.Permissions) |> Option.defaultValue Permission.None

    let setPermission (flag: Permission) (on: bool) =
        if on && runtime.RemoteDesktop |> Option.exists _.UnderControl then
            report (Locale.Text("Завершите удалённое управление, чтобы выдать новые права.", "End remote control before granting new permissions."))
            this.Refresh(false)
        else
            node.Peers.Update(deviceId, fun p ->
                let flags = if on then p.Permissions ||| flag else p.Permissions &&& ~~~flag
                { p with Permissions = Permission.normalize flags }) |> ignore

    let attempt (action: unit -> Task) : Task =
        task {
            try
                do! action ()
            with ex ->
                report (Locale.Text($"Ошибка: {LocalText.error ex.Message}", $"Error: {LocalText.error ex.Message}"))
        }

    let ensure key =
        task {
            if runtime.Access.Supported deviceId then
                if missing.Contains key then report (Locale.Text("Запрошено разрешение. Ожидаем ответа устройства…", "Permission requested. Waiting for the device…"))
                do! runtime.Access.EnsureAsync(deviceId,key)
                missing <- missing.Remove key
                this.Notify(nameof this.AskBrowse)
                this.Notify(nameof this.CanUpload)
        }

    /// What is on screen: rebuilt only when ids or delivery states change.
    let mutable rendered: (Guid * DeliveryState) list = []

    let refreshChat () =
        chat |> Option.iter (fun chat ->
            let history = chat.History deviceId
            let current = history |> List.map (fun m -> m.Id, m.State)
            if current <> rendered then
                rendered <- current
                messages.Clear()
                for m in history do
                    messages.Add(ChatItemViewModel(m, fun id ->
                        attempt (fun () -> task {
                            do! ensure "messages"
                            chat.Retry(deviceId,id)
                        }) |> ignore)))

    let joinPath (parent: string) (name: string) = if parent = "" then name else parent + "/" + name

    let loadDirectory (path: string) : Task =
        task {
            match selectedRoot with
            | None -> ()
            | Some root ->
                navigationRevision <- navigationRevision + 1
                let revision = navigationRevision
                this.RemoteBusy <- true
                try
                    try
                        let! listing = (files ()).ListAsync(deviceId, root.Id, path)
                        if revision = navigationRevision then
                            entries.Clear()
                            for e in listing.Entries do
                                entries.Add(
                                    RemoteEntryViewModel(
                                        e,
                                        (fun name -> this.OpenRemote(joinPath path name)),
                                        (fun name -> this.DownloadRemote(joinPath path name))
                                    )
                                )
                            this.RemotePath <- path
                            let count = listing.Entries.Length
                            if listing.Truncated then remoteMessage.Show(fun () -> (Locale.Text($"Показаны первые {count} элементов", $"Showing the first {count} items")))
                            elif listing.Entries.IsEmpty then remoteMessage.Show(fun () -> (Locale.Text("Папка пуста", "This folder is empty")))
                            else this.RemoteMessage <- ""
                    with ex ->
                        if revision = navigationRevision then
                            entries.Clear()
                            remoteMessage.Error ex.Message
                finally
                    if revision = navigationRevision then this.RemoteBusy <- false
        }

    let loadRoots () : Task =
        task {
            this.RemoteBusy <- true
            try
                try
                    let! initial = (files ()).GetRootsAsync deviceId
                    let! list =
                        task {
                            if initial.IsEmpty && runtime.Access.Supported deviceId then
                                do! ensure "browse"
                                return! (files ()).GetRootsAsync deviceId
                            else return initial
                        }
                    let previous = selectedRoot |> Option.map (fun root -> root.Id)
                    this.SelectedRoot <- null
                    roots.Clear()
                    for r in list do
                        roots.Add r
                    this.Notify(nameof this.AskBrowse)
                    entries.Clear()
                    if list.IsEmpty then remoteMessage.Show(fun () -> (Locale.Text("Устройство ничего не раздаёт", "This device is not sharing any folders.")))
                    else this.RemoteMessage <- ""
                    this.SelectedRoot <-
                        list |> List.tryFind (fun root -> Some root.Id = previous)
                        |> Option.orElseWith (fun () -> List.tryHead list)
                        |> Option.map box |> Option.toObj
                with
                | :? RpcException as ex when ex.Status = RpcStatus.Forbidden ->
                    remoteMessage.Show(fun () -> (Locale.Text("Устройство не разрешило этому устройству просматривать свои папки", "The remote device did not grant access to its folders.")))
                | ex -> remoteMessage.Error ex.Message
            finally
                this.RemoteBusy <- false
        }

    let send () : Task =
        let original = draft
        let text = original.Trim()
        attempt (fun () -> task {
            match chat with
            | Some chat when text.Length > 0 ->
                do! ensure "messages"
                chat.Send(deviceId, text) |> ignore
                if draft = original then this.Draft <- ""
                refreshChat ()
            | _ -> ()
        })

    let sendPaths (paths: string list) : Task =
        attempt (fun () ->
            task {
                if not paths.IsEmpty then
                    do! ensure "files"
                    let! _ = (files ()).SendAsync(deviceId, paths)
                    report (
                        if node.Status deviceId = Online then (Locale.Text("Отправка началась — см. «Передачи»", "Sending files. See Transfers for progress."))
                        else (Locale.Text("Устройство не в сети: файлы уйдут, когда оно подключится", "The device is offline. Files will be sent when it reconnects."))
                    )
            })

    let pickAndSend (folder: bool) : Task =
        task {
            match ui () with
            | null -> ()
            | services ->
                if folder then
                    match! services.PickFolderAsync((Locale.Text("Папка для отправки", "Choose a folder to send")), false) with
                    | Some path -> do! sendPaths [ path ]
                    | None -> ()
                else
                    let! paths = services.PickFilesAsync (Locale.Text("Файлы для отправки", "Choose files to send"))
                    do! sendPaths paths
        }

    let upload () : Task =
        attempt (fun () ->
            task {
                match ui (), selectedRoot with
                | NonNull services, Some root ->
                    let target = remotePath
                    let! paths = services.PickFilesAsync (Locale.Text($"Загрузить в «{root.Name}»", $"Upload to “{root.Name}”"))
                    if not paths.IsEmpty then
                        do! ensure "write"
                        let! fresh = (files ()).GetRootsAsync deviceId
                        if not (fresh |> List.exists (fun r -> r.Id = root.Id && r.Writable)) then
                            invalidOp (Locale.Text("Владелец не разрешил запись в эту папку.", "The owner did not grant write access to this folder."))
                        let! _ = (files ()).UploadAsync(deviceId, root.Id, target, paths)
                        report (Locale.Text("Загрузка началась — см. «Передачи»", "Upload started. See Transfers for progress."))
                | _ -> ()
            })

    let refreshClipboardPaths () =
        clipboardPaths.Clear()
        for part in snapshot do
            match part.Kind with
            | ClipboardKind.File -> clipboardPaths.Add($"{part.Path} · {Format.bytes (int64 part.Bytes.Length)}")
            | ClipboardKind.Folder -> clipboardPaths.Add(part.Path + "/")
            | _ -> ()

    let setClipboard parts summary preview =
        let nextImage =
            parts |> List.tryFind (fun part -> part.Kind = ClipboardKind.Png)
            |> Option.map (fun part -> ClipboardImages.loadPng part.Bytes) |> Option.toObj
        let previous = clipboardImage
        clipboardImage <- nextImage
        snapshot <- parts
        clipboardSummary <- summary
        clipboardPreview <- preview
        refreshClipboardPaths ()
        this.Notify(nameof this.HasClipboardSnapshot)
        this.Notify(nameof this.ClipboardSummary)
        this.Notify(nameof this.ClipboardPreview)
        this.Notify(nameof this.ClipboardImage)
        this.Notify(nameof this.HasClipboardImage)
        previous |> Option.ofObj |> Option.iter (fun bitmap -> bitmap.Dispose())

    let readClipboardCommand =
        AsyncRelayCommand(fun () ->
            attempt (fun () ->
                task {
                    match clipboard with
                    | None -> ()
                    | Some service ->
                        setClipboard [] (fun () -> (Locale.Text("Чтение…", "Reading…"))) ""
                        try
                            if missing.Contains "clipboard" then setClipboard [] (fun () -> (Locale.Text("Запрошен доступ к буферу обмена…", "Requesting clipboard access…"))) ""
                            do! ensure "clipboard"
                            let! parts = service.ReadRemoteAsync deviceId
                            let formats () =
                                parts |> List.map (fun part ->
                                    match part.Kind with
                                    | ClipboardKind.Text -> (Locale.Text("текст", "text"))
                                    | ClipboardKind.Html -> "HTML"
                                    | ClipboardKind.RichText -> "RTF"
                                    | ClipboardKind.Png -> (Locale.Text("изображение", "image"))
                                    | _ -> (Locale.Text("файлы и папки", "files and folders"))) |> List.distinct |> String.concat ", "
                            let preview =
                                parts |> List.tryFind (fun part -> part.Kind = ClipboardKind.Text)
                                |> Option.map (fun part ->
                                    let text = ClipboardSnapshot.Utf8.GetString part.Bytes
                                    if text.Length > 4000 then text.Substring(0, 4000) + "…" else text)
                                |> Option.defaultValue ""
                            let size = parts |> List.sumBy (fun part -> int64 part.Bytes.Length)
                            setClipboard parts (fun () -> if parts.IsEmpty then (Locale.Text("Буфер обмена пуст", "The clipboard is empty")) else $"{formats ()} · {Format.bytes size}") preview
                        with ex ->
                            let message = ex.Message
                            setClipboard [] (fun () -> LocalText.error message) ""
                }))

    let copyClipboardCommand =
        AsyncRelayCommand(fun () ->
            attempt (fun () ->
                task {
                    match clipboard with
                    | Some service when not snapshot.IsEmpty ->
                        do! service.CopyLocalAsync snapshot
                        report (Locale.Text("Содержимое скопировано в ваш буфер обмена", "Copied to your clipboard"))
                    | _ -> ()
                }))

    let sendCommand = AsyncRelayCommand(Func<Task>(send))
    let askRelay = AsyncRelayCommand(fun () -> this.RequestFeature "relay")
    let askVisibility = AsyncRelayCommand(fun () -> this.RequestFeature "visible")
    let askBrowse = AsyncRelayCommand(fun () ->
        attempt (fun () -> task {
            do! ensure "browse"
            do! loadRoots ()
        }))
    let sendFilesCommand = AsyncRelayCommand(fun () -> pickAndSend false)
    let sendFolderCommand = AsyncRelayCommand(fun () -> pickAndSend true)
    let loadRootsCommand = AsyncRelayCommand(fun () -> loadRoots ())
    let refreshDirectoryCommand = AsyncRelayCommand(fun () -> loadDirectory remotePath)
    let upCommand =
        AsyncRelayCommand(fun () ->
            match remotePath.LastIndexOf '/' with
            | -1 when remotePath = "" -> Task.CompletedTask
            | -1 -> loadDirectory ""
            | i -> loadDirectory (remotePath.Substring(0, i)))
    let downloadFolderCommand = RelayCommand(fun () -> this.DownloadRemote remotePath)
    let uploadCommand = AsyncRelayCommand(fun () -> upload ())
    let clearChatCommand = RelayCommand(fun () ->
        chat |> Option.iter (fun c -> c.ClearHistory deviceId)
        refreshChat ())

    do refreshChat ()

    member _.DeviceId = deviceId
    member _.Name = peer () |> Option.map (fun p -> p.Name) |> Option.defaultValue deviceId
    member _.ShortId = Format.shortId deviceId
    member _.DeviceOs = peer () |> Option.map _.Platform |> Option.defaultValue ""
    member _.Platform =
        peer () |> Option.map (fun p -> if p.TechnicalName = p.Name then p.Platform else $"{p.Platform} · {p.TechnicalName}")
        |> Option.defaultValue ""

    member _.StatusText =
        match node.Status deviceId with
        | Online when node.TryGetSession deviceId |> Option.exists (fun s -> s.IsRelayed) -> (Locale.Text("в сети через другое устройство", "online via relay"))
        | Online -> (Locale.Text("в сети", "online"))
        | Connecting -> (Locale.Text("подключение…", "connecting…"))
        | Offline -> (Locale.Text("не в сети", "offline"))
        | Revoked -> (Locale.Text("удалило сопряжение", "unpaired"))

    member _.HasChat = chat.IsSome
    member _.HasActionGrants = not grants.IsEmpty
    member _.HasExchange = chat.IsSome || clipboard.IsSome || transfers.IsSome || runtime.SharedFolders.IsSome
    member _.ActionGrants = grants
    member _.RemoteActions = remoteActions
    member _.RefreshActionsCommand = refreshActions
    member _.ActionStatus
        with get () = actionStatus.Value
        and set v = actionStatus.Value <- v
    member _.HasClipboard = clipboard.IsSome
    member _.RemoteDesktop = runtime.RemoteDesktop
    member _.CanViewScreen = runtime.RemoteDesktop |> Option.exists (fun service -> service.CanView deviceId)
    member _.CanShareScreen = runtime.RemoteDesktop |> Option.exists _.CanShare
    member _.CanHostControl = runtime.RemoteDesktop |> Option.exists _.CanHostControl
    member _.IsPhoneHost = peer () |> Option.exists (fun p -> p.Platform = "Android")
    member this.ControlLabel = if this.IsPhoneHost then (Locale.Text("Запросить управление Android", "Request Android control")) else (Locale.Text("Запросить управление ПК", "Request PC control"))
    member _.HasControlSettings = runtime.RemoteDesktop |> Option.exists (fun s -> not (isNull s.OpenControlSettings))
    member _.SupportsFullHD = runtime.RemoteDesktop |> Option.exists (fun s -> s.CanFullHD deviceId)
    member _.PendingActions = pendingActions
    member _.AskRelay = missing.Contains "relay" && runtime.Plugins.IsActive "relay"
    member _.AskVisibility = missing.Contains "visible" && runtime.Plugins.IsActive "relay"
    member _.AskBrowse = missing.Contains "browse" && roots.Count > 0
    member _.AskRelayCommand = askRelay
    member _.AskVisibilityCommand = askVisibility
    member _.AskBrowseCommand = askBrowse
    member private _.RequestFeature(key: string) : Task =
        task {
            actionStatus.Show(fun () -> (Locale.Text("Ожидаем решения владельца…", "Waiting for the owner to approve…")))
            try
                do! ensure key
                if not refreshActions.IsRunning then do! refreshActions.ExecuteAsync null
                actionStatus.Show(fun () -> (Locale.Text("Доступ получен", "Access granted")))
            with ex -> actionStatus.Error ex.Message
        }
    member _.CanListen = runtime.RemoteDesktop |> Option.exists (fun s -> s.CanListen deviceId)
    member _.CanHostAudio = runtime.RemoteDesktop |> Option.exists _.CanHostAudio
    member _.Listen
        with get () = listen
        and set v = this.SetProperty(&listen,v) |> ignore
    member _.Quality
        with get () = quality
        and set v = if v >= 0 && v <= 3 then this.SetProperty(&quality,v) |> ignore
    member _.AllowAudio
        with get () = Permission.has Permission.RemoteAudio (permissions ())
        and set v = setPermission Permission.RemoteAudio v
    member _.AlwaysView
        with get () = Permission.has Permission.AlwaysView (permissions ())
        and set v = setPermission Permission.AlwaysView v
    member _.AlwaysControl
        with get () = Permission.has Permission.AlwaysControl (permissions ())
        and set v = setPermission Permission.AlwaysControl v
    member _.AlwaysAudio
        with get () = Permission.has Permission.AlwaysAudio (permissions ())
        and set v = setPermission Permission.AlwaysAudio v
    member _.CanControl = runtime.RemoteDesktop |> Option.exists (fun service -> service.CanControl deviceId)
    member _.AllowControl
        with get () = Permission.has Permission.RemoteControl (permissions ())
        and set v = setPermission Permission.RemoteControl v
    member _.AllowScreen
        with get () = Permission.has Permission.RemoteView (permissions ())
        and set v = setPermission Permission.RemoteView v
    member _.HasFiles = transfers.IsSome
    member _.HasSharedFolders = runtime.SharedFolders.IsSome
    member _.HasRelay = runtime.Plugins.IsActive "relay"

    member _.IsOnline = node.Status deviceId = Online

    // ---- what this device may do here
    member _.AllowMessages
        with get () = Permission.has Permission.Messages (permissions ())
        and set v = setPermission Permission.Messages v

    member _.AllowClipboard
        with get () = Permission.has Permission.ReadClipboard (permissions ())
        and set v = setPermission Permission.ReadClipboard v

    member _.ReadClipboardCommand = readClipboardCommand
    member _.CopyClipboardCommand = copyClipboardCommand
    member _.ClipboardSummary = clipboardSummary ()
    member _.ClipboardPreview = clipboardPreview
    member _.ClipboardImage = clipboardImage
    member _.HasClipboardImage = not (isNull clipboardImage)
    member _.ClipboardPaths = clipboardPaths
    member _.HasClipboardSnapshot = not snapshot.IsEmpty

    member _.AllowReceiveFiles
        with get () = Permission.has Permission.ReceiveFiles (permissions ())
        and set v = setPermission Permission.ReceiveFiles v

    member _.AllowBrowse
        with get () = Permission.has Permission.BrowseFiles (permissions ())
        and set v = setPermission Permission.BrowseFiles v

    member _.AllowWrite
        with get () = Permission.has Permission.WriteFiles (permissions ())
        and set v = setPermission Permission.WriteFiles v

    member _.AllowRelay
        with get () = Permission.has Permission.Relay (permissions ())
        and set v = setPermission Permission.Relay v

    member _.ShareViaRelay
        with get () = Permission.has Permission.ShareViaRelay (permissions ())
        and set v = setPermission Permission.ShareViaRelay v

    // ---- chat
    member _.Messages = messages

    member _.Draft
        with get () = draft
        and set v = this.SetProperty(&draft, v) |> ignore

    member _.SendCommand = sendCommand
    member _.ClearChatCommand = clearChatCommand

    // ---- files
    member _.SendFilesCommand = sendFilesCommand
    member _.SendFolderCommand = sendFolderCommand

    /// Files dropped onto the page.
    member _.SendDropped(paths: string list) = if transfers.IsSome then sendPaths paths else Task.CompletedTask

    member _.DropHint
        with get () = dropHint
        and set v = this.SetProperty(&dropHint, v) |> ignore

    // ---- the other device's shared folders
    member _.Roots = roots
    member _.Entries = entries

    member _.SelectedRoot
        with get (): objnull = (match selectedRoot with Some r -> box r | None -> null)
        and set (v: objnull) =
            let next =
                match v with
                | :? SharedRoot as r -> Some r
                | _ -> None
            if next <> selectedRoot then
                navigationRevision <- navigationRevision + 1
                selectedRoot <- next
                entries.Clear()
                this.RemotePath <- ""
                this.Notify(nameof this.SelectedRoot)
                this.Notify(nameof this.CanUpload)
                this.Notify(nameof this.HasRoot)
                if next.IsSome then loadDirectory "" |> ignore

    member _.RemotePath
        with get () = remotePath
        and set v =
            this.SetProperty(&remotePath, v) |> ignore
            this.Notify(nameof this.RemotePathText)

    member _.RemotePathText =
        match selectedRoot with
        | Some r -> if remotePath = "" then r.Name else $"{r.Name}/{remotePath}"
        | None -> ""

    member _.RemoteMessage
        with get () = remoteMessage.Value
        and set v = remoteMessage.Value <- v

    member _.RemoteBusy
        with get () = remoteBusy
        and set v = this.SetProperty(&remoteBusy, v) |> ignore

    member _.CanUpload = selectedRoot |> Option.exists (fun r -> r.Writable || missing.Contains "write")
    member _.HasRoot = selectedRoot.IsSome
    member _.LoadRootsCommand = loadRootsCommand
    member _.RefreshDirectoryCommand = refreshDirectoryCommand
    member _.UpCommand = upCommand
    member _.DownloadFolderCommand = downloadFolderCommand
    member _.UploadCommand = uploadCommand

    member internal _.OpenRemote(path: string) = loadDirectory path |> ignore

    member internal _.DownloadRemote(path: string) =
        match selectedRoot with
        | Some root ->
            attempt (fun () ->
                task {
                    let! _ = (files ()).DownloadAsync(deviceId, root.Id, [ path ])
                    report (Locale.Text($"Скачивание в {runtime.ReceiveDirectory} — см. «Передачи»", $"Downloading to {runtime.ReceiveDirectory}. See Transfers for progress."))
                })
            |> ignore
        | None -> ()

    member internal _.RefreshLanguage() =
        for item in messages do
            item.Notify(nameof item.TimeText)
            item.Notify(nameof item.StateText)
        for file in entries do
            file.Notify(nameof file.SizeText)
            file.Notify(nameof file.ModifiedText)
        for action in remoteActions do action.RefreshLanguage()
        for grant in grants do grant.Notify(nameof grant.Label)
        for pending in pendingActions do pending.Notify(nameof pending.Label)
        refreshClipboardPaths ()
        this.Notify(nameof this.ClipboardSummary)
        this.Notify(nameof this.ActionStatus)
        this.Notify(nameof this.RemoteMessage)
        this.Notify(nameof this.ControlLabel)
        this.Notify(nameof this.StatusText)

    member _.HasFileSection = this.HasFiles || this.HasSharedFolders
    member _.HasUnread = chat |> Option.exists (fun c -> c.Unread deviceId > 0)

    /// A compact layout only displays one tool. Preserve unread messages until
    /// the chat is actually shown, including while another app covers this page.
    member _.Refresh(chatVisible: bool) =
        if chatVisible then
            refreshChat ()
            chat |> Option.iter (fun c -> c.MarkRead deviceId)
        this.Notify(nameof this.HasUnread)
        this.Notify(nameof this.StatusText)
        this.Notify(nameof this.IsOnline)
        this.Notify(nameof this.Name)
        this.Notify(nameof this.Platform)
        this.Notify(nameof this.DeviceOs)
        match node.TryGetSession deviceId with
        | Some session when this.IsOnline && not refreshActions.IsRunning &&
                            not (loadedSession |> Option.exists (fun previous -> obj.ReferenceEquals(session, previous))) ->
            refreshActions.Execute null
        | _ -> ()
        for grant in grants do grant.Refresh()
        for remote in remoteActions do remote.Refresh()
        this.Notify(nameof this.AllowMessages)
        this.Notify(nameof this.AllowClipboard)
        this.Notify(nameof this.CanListen)
        this.Notify(nameof this.AllowAudio)
        this.Notify(nameof this.AlwaysView)
        this.Notify(nameof this.AlwaysAudio)
        this.Notify(nameof this.AlwaysControl)
        this.Notify(nameof this.AllowScreen)
        this.Notify(nameof this.AllowControl)
        this.Notify(nameof this.CanControl)
        this.Notify(nameof this.SupportsFullHD)
        this.Notify(nameof this.ControlLabel)
        this.Notify(nameof this.CanViewScreen)
        this.Notify(nameof this.AllowReceiveFiles)
        this.Notify(nameof this.AllowBrowse)
        this.Notify(nameof this.AllowWrite)
        this.Notify(nameof this.AllowRelay)
        this.Notify(nameof this.ShareViaRelay)
