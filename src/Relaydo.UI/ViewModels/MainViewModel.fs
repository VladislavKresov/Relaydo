namespace Relaydo.ViewModels

open System
open System.Collections.ObjectModel
open System.Net
open System.Threading
open System.Threading.Tasks
open Avalonia.Media.Imaging
open Avalonia.Threading
open CommunityToolkit.Mvvm.Input
open Microsoft.Extensions.Logging
open Relaydo.Core

type PluginItemViewModel(host: PluginHost, id: string, refreshAll: unit -> unit) as this =
    inherit ViewModelBase()

    let status () = host.Plugins |> List.find (fun p -> p.Metadata.Id = id)
    let metadata = (status ()).Metadata

    member _.Name = metadata.Name
    member _.Description = metadata.Description
    member _.CanChange = not metadata.Required

    member _.Enabled
        with get () = (status ()).EnabledOnRestart
        and set value =
            if not metadata.Required && value <> (status ()).EnabledOnRestart then
                host.SetEnabled(id, value)
                refreshAll ()

    member _.Status =
        let plugin = status ()
        let missing = plugin.MissingDependencies
        if metadata.Required then "Обязательный"
        elif plugin.EnabledOnRestart && not missing.IsEmpty then
            let names =
                host.Plugins
                |> List.choose (fun p -> if List.contains p.Metadata.Id missing then Some p.Metadata.Name else None)
                |> String.concat ", "
            if plugin.IsActive then $"Будет выключен при перезапуске. Требуется: {names}"
            else $"Требуется: {names}"
        elif plugin.IsActive <> plugin.EnabledOnRestart then
            if plugin.EnabledOnRestart then "Будет включён при перезапуске" else "Будет выключен при перезапуске"
        elif plugin.IsActive then "Включён"
        else "Выключен"

    member _.Refresh() =
        this.Notify(nameof this.Enabled)
        this.Notify(nameof this.Status)

type RelayedDeviceViewModel(device: RelayedDevice, request: RelayedDevice -> Task) =
    let command = AsyncRelayCommand(fun () -> request device)

    member _.Device = device
    member _.Name = device.Name
    member _.Detail = $"{device.Platform} · {Format.shortId device.DeviceId} · через {device.ViaName}"
    member _.RequestCommand = command

type RelayPairingRequestViewModel(request: RelayPairingRequest, reply: Guid -> bool -> unit) =
    let accept = RelayCommand(fun () -> reply request.Id true)
    let decline = RelayCommand(fun () -> reply request.Id false)

    member _.Id = request.Id
    member _.Name = request.DeviceName
    member _.Detail = $"{Format.shortId request.DeviceId} · через {request.ViaName}"
    member _.AcceptCommand = accept
    member _.DeclineCommand = decline

/// Main screen: devices and pairing, the page of one device (chat, files), transfers, shared folders.
type MainViewModel(runtime: AppRuntime option) as this =
    inherit ViewModelBase()

    let localApps =
        [ match runtime with
          | Some rt ->
              let actions = rt.Extensions.Actions
              for action in actions do
                  if ExtensionLayout.tryRead action |> Option.bind _.Chat |> Option.isSome then
                      yield RemoteActionViewModel(rt.Automations, rt.Node.DeviceId, action, actions)
          | None -> () ]
    let paired = ObservableCollection<PeerItemViewModel>()
    let nearby = ObservableCollection<NearbyItemViewModel>()
    let relayed = ObservableCollection<RelayedDeviceViewModel>()
    let relayRequests = ObservableCollection<RelayPairingRequestViewModel>()
    let mutable relayStatus = ""
    let relayTabIndex = 5
    let log = runtime |> Option.map (fun r -> r.CreateLogger "Relaydo.UI")

    let mutable statusMessage = ""
    let mutable networkText = "Запуск…"
    let mutable offer: PairingOffer option = None
    let mutable offerQr: Bitmap | null = null
    let mutable offerRemaining = ""
    let mutable pairAddress = ""
    let mutable pairCode = ""
    let mutable pairLink = ""
    let mutable busy = false
    let mutable selfTestStatus = "Не запускалась"
    let mutable refreshQueued = 0
    let mutable ui: IUiServices | null = null
    let mutable selectedTab = 0
    let mutable selectedDevice: DeviceViewModel | null = null

    let node = runtime |> Option.map (fun r -> r.Node)

    let transfersVm =
        runtime |> Option.bind (fun r -> r.Transfers |> Option.map (fun files -> TransfersViewModel(r, files, (fun () -> ui))))

    let pluginItems = ResizeArray<PluginItemViewModel>()

    do
        runtime |> Option.iter (fun r ->
            for status in r.Plugins.Plugins do
                let refresh () = for item in pluginItems do item.Refresh()
                pluginItems.Add(PluginItemViewModel(r.Plugins, status.Metadata.Id, refresh)))

    let setStatus (text: string) = this.StatusMessage <- text

    let onUi (action: unit -> unit) =
        if Dispatcher.UIThread.CheckAccess() then action () else Dispatcher.UIThread.Post(fun () -> action ())

    /// Runs a UI action that talks to the network: one at a time, errors shown in the status line.
    let guarded (action: unit -> Task) : Task =
        task {
            if not busy then
                this.Busy <- true
                try
                    try
                        do! action ()
                    with ex ->
                        let message =
                            match ex with
                            | :? PairingFailedException as p -> p.Message
                            | :? PeerUnavailableException as p -> p.Message
                            | :? RpcException as r -> r.Message
                            | _ -> ex.Message
                        setStatus $"Ошибка: {message}"
                        log |> Option.iter (fun l -> l.LogWarning(ex, "UI action failed"))
                finally
                    this.Busy <- false
        }

    let replyToRelayPairing id accept =
        match node with
        | Some n when n.ReplyToRelayPairing(id, accept) ->
            setStatus (if accept then "Запрос принят. Устанавливаем соединение…" else "Запрос отклонён")
        | _ -> setStatus "Запрос уже закрыт или истёк"

    let requestRelayPairing (device: RelayedDevice) : Task =
        task {
            match node with
            | None -> ()
            | Some n ->
                this.RelayStatus <- $"Запрос для «{device.Name}» отправляется. Ожидаем подтверждения до 60 секунд."
                try
                    let! peer = n.RequestRelayPairingAsync device
                    this.RelayStatus <- $"Спарено с «{peer.Name}» через «{device.ViaName}»"
                with ex ->
                    this.RelayStatus <- ex.Message
                    log |> Option.iter (fun l -> l.LogWarning(ex, "Pairing requested through a relay failed"))
        }

    let refreshRelayDevices () : Task =
        task {
            match node with
            | None -> ()
            | Some n ->
                let! devices = n.ListRelayedDevicesAsync()
                for existing in List.ofSeq relayed do
                    if not (devices |> List.contains existing.Device) then relayed.Remove existing |> ignore
                for device in devices do
                    if not (relayed |> Seq.exists (fun row -> row.Device = device)) then
                        relayed.Add(RelayedDeviceViewModel(device, requestRelayPairing))
                this.Notify(nameof this.HasRelayedDevices)
        }

    let refreshRelayCommand = AsyncRelayCommand(Func<Task>(refreshRelayDevices))

    let refresh () =
        match node with
        | None -> ()
        | Some n ->
            this.NetworkText <-
                if n.ListenPort > 0 then $"Слушает порт {n.ListenPort}" else "Сеть не запущена"

            // Pairing offer
            let current = n.CurrentOffer
            match current, offer with
            | Some c, Some o when c.Link = o.Link -> ()
            | Some c, _ ->
                offer <- Some c
                this.OfferQr <- (try (Format.qr c.Link: Bitmap | null) with _ -> null)
            | None, Some _ ->
                offer <- None
                this.OfferQr <- null
            | None, None -> ()
            this.OfferRemaining <- (match offer with Some o -> Format.remaining o.ExpiresAt | None -> "")
            this.Notify(nameof this.IsOfferOpen)
            this.Notify(nameof this.OfferCode)
            this.Notify(nameof this.OfferLink)

            // Paired devices: update in place so per-item state (ping) survives.
            let records = n.Peers.All
            for item in List.ofSeq paired do
                if not (records |> List.exists (fun r -> r.DeviceId = item.DeviceId)) then paired.Remove item |> ignore
            for r in records do
                let item =
                    match paired |> Seq.tryFind (fun i -> i.DeviceId = r.DeviceId) with
                    | Some i -> i
                    | None ->
                        let i = PeerItemViewModel(r.DeviceId, this.Ping, this.Remove, this.OpenDevice)
                        paired.Add i
                        i
                item.Name <- r.Name
                item.Platform <- if r.Name = r.TechnicalName then r.Platform else $"{r.Platform} · {r.TechnicalName}"
                item.Status <- n.Status r.DeviceId
                item.Unread <- runtime |> Option.bind (fun rt -> rt.Chat) |> Option.map (fun chat -> chat.Unread r.DeviceId) |> Option.defaultValue 0
                item.Detail <-
                    match n.TryGetSession r.DeviceId with
                    | Some s ->
                        let ep = match s.RemoteEndPoint with null -> "" | ep -> string ep
                        let via = if s.Direction = Outbound then "→" else "←"
                        $"{via} {ep}" + (if s.IsDegraded then " · UDP недоступен" else "")
                    | None ->
                        match r.LastSeen with
                        | Some t -> $"был {Format.ago t}"
                        | None -> "ещё не подключалось"

            // Nearby, not paired
            let pairedIds = records |> List.map (fun r -> r.DeviceId) |> Set.ofList
            nearby.Clear()
            for d in n.Discovered do
                if not (pairedIds.Contains d.DeviceId) then
                    nearby.Add(NearbyItemViewModel(d, this.Choose))
            this.Notify(nameof this.HasNearby)
            this.Notify(nameof this.HasPaired)

            let requests = n.RelayPairingRequests
            for row in List.ofSeq relayRequests do
                if not (requests |> List.exists (fun request -> request.Id = row.Id)) then
                    relayRequests.Remove row |> ignore
            for request in requests do
                if not (relayRequests |> Seq.exists (fun row -> row.Id = request.Id)) then
                    relayRequests.Add(RelayPairingRequestViewModel(request, replyToRelayPairing))
                    match ui with
                    | null -> ()
                    | services -> services.Notify("Запрос на спаривание", $"«{request.DeviceName}» · вкладка «Через соседей»")
            this.Notify(nameof this.RelayTabHeader)
            this.Notify(nameof this.HasRelayRequests)

            // The open device page and the transfer list.
            match selectedDevice with
            | null -> ()
            | d when records |> List.exists (fun r -> r.DeviceId = d.DeviceId) ->
                if selectedTab = 1 then d.Refresh()
                this.Notify(nameof this.DeviceTabHeader)
            | _ ->
                this.SelectedDevice <- null
                if selectedTab = 1 then this.SelectedTab <- 0
            transfersVm |> Option.iter (fun t -> t.Refresh())
            this.Notify(nameof this.TransfersHeader)

    let queueRefresh () =
        if Interlocked.Exchange(&refreshQueued, 1) = 0 then
            Dispatcher.UIThread.Post(fun () ->
                Volatile.Write(&refreshQueued, 0)
                refresh ())

    let showCode () =
        match node with
        | Some n ->
            n.OpenPairingOffer() |> ignore
            refresh ()
        | None -> ()

    let cancelOffer () =
        node |> Option.iter (fun n -> n.ClosePairingOffer())
        refresh ()

    let parseEndPoint (text: string) =
        let text = text.Trim()
        match IPEndPoint.TryParse text with
        | true, NonNull ep when ep.Port <> 0 -> Some ep
        | _ ->
            match IPAddress.TryParse text with
            | true, NonNull address -> Some(IPEndPoint(address, 47800))
            | _ -> None

    let pairByCode () : Task =
        guarded (fun () ->
            task {
                match node, parseEndPoint pairAddress with
                | Some n, Some ep ->
                    setStatus $"Спаривание с {ep}…"
                    let! record = n.PairWithCodeAsync(ep, pairCode)
                    setStatus $"Спарено с «{record.Name}». Проверьте, что на нём показан код устройства {Format.shortId record.DeviceId}"
                    this.PairCode <- ""
                    this.PairAddress <- ""
                | _, None -> setStatus "Введите адрес устройства: IP или IP:порт"
                | None, _ -> ()
            })

    let pairByLink () : Task =
        guarded (fun () ->
            task {
                match node with
                | Some n ->
                    setStatus "Спаривание по ссылке…"
                    let! record = n.PairWithLinkAsync pairLink
                    setStatus $"Спарено с «{record.Name}»"
                    this.PairLink <- ""
                | None -> ()
            })

    let runSelfTest () : Task =
        task {
            match runtime with
            | None -> this.SelfTestStatus <- "Недоступно в дизайнере"
            | Some rt ->
                this.SelfTestStatus <- "Выполняется…"
                try
                    let netLog = NetSyncLogger(rt.CreateLogger "NetSync")
                    let! r = NetSyncDiagnostics.runLoopbackAsync rt.Identity netLog CancellationToken.None
                    let ms (t: TimeSpan) = t.TotalMilliseconds.ToString("0.0")
                    this.SelfTestStatus <-
                        $"OK: {ms r.Total} мс (TCP {ms r.TcpRoundTrip} мс, UDP {ms r.UdpRoundTrip} мс)"
                        + (if r.Degraded then "; UDP недоступен" else "")
                with ex ->
                    this.SelfTestStatus <- $"Ошибка: {ex.Message}"
        }

    let showCodeCommand = RelayCommand(showCode)
    let cancelOfferCommand = RelayCommand(cancelOffer)
    let pairByCodeCommand = AsyncRelayCommand(Func<Task>(pairByCode))
    let pairByLinkCommand = AsyncRelayCommand(Func<Task>(pairByLink))
    let reconnectCommand = RelayCommand(fun () -> node |> Option.iter (fun n -> n.ReconnectNow()))
    let selfTestCommand = AsyncRelayCommand(Func<Task>(runSelfTest))

    let notify (title: string) (message: string) =
        onUi (fun () ->
            match ui with
            | null -> ()
            | services -> services.Notify(title, message))

    let peerName (rt: AppRuntime) (peerId: string) =
        rt.Peers.TryFind peerId |> Option.map (fun p -> p.Name) |> Option.defaultValue (Format.shortId peerId)

    do
        match runtime with
        | Some rt ->
            let n = rt.Node
            n.StateChanged.Add(fun () -> queueRefresh ())
            rt.Chat |> Option.iter (fun chat ->
                chat.Changed.Add(fun _ -> queueRefresh ())
                chat.MessageReceived.Add(fun m ->
                    onUi (fun () ->
                        let viewing =
                            selectedTab = 1
                            && match selectedDevice with
                               | null -> false
                               | d -> d.DeviceId = m.PeerId
                        if not viewing then
                            let text = if m.Text.Length > 120 then m.Text.Substring(0, 120) + "…" else m.Text
                            notify (peerName rt m.PeerId) text)))
            rt.Transfers |> Option.iter (fun files ->
                files.Changed.Add(fun () -> queueRefresh ())
                files.Finished.Add(fun t ->
                    let who = peerName rt t.PeerId
                    match t.Direction, t.State with
                    | Receiving, Completed -> notify $"Получено от {who}" $"{t.Title} → {rt.ReceiveDirectory}"
                    | Sending, Completed -> notify $"Отправлено: {who}" t.Title
                    | _, Failed reason -> notify $"Передача не удалась ({who})" $"{t.Title}: {reason}"
                    | _ -> ()))
            n.PairingCompleted.Add(fun record ->
                onUi (fun () -> setStatus $"Спарено с «{record.Name}» (код устройства {Format.shortId record.DeviceId})"))
            DispatcherTimer.Run((fun () -> refresh (); true), TimeSpan.FromSeconds 1.0) |> ignore
            if rt.Plugins.IsActive "relay" then
                DispatcherTimer.Run((fun () ->
                    if selectedTab = relayTabIndex && refreshRelayCommand.CanExecute null then
                        refreshRelayCommand.Execute null
                    true), TimeSpan.FromSeconds 8.0) |> ignore
            rt.StartNodeAsync().ContinueWith(fun (t: Task) ->
                onUi (fun () ->
                    if t.IsFaulted then
                        this.NetworkText <- "Сеть не запущена"
                        setStatus $"""Ошибка запуска сети: {(match t.Exception with null -> "" | e -> e.GetBaseException().Message)}"""
                    refresh ()))
            |> ignore
        | None -> ()

    /// Design-time constructor (Avalonia previewer).
    new() = MainViewModel(None)

    // ---- this device
    member _.DeviceName = runtime |> Option.map (fun r -> r.DeviceName) |> Option.defaultValue "Мой компьютер"
    member _.TechnicalName = runtime |> Option.map (fun r -> r.Platform.DefaultDeviceName) |> Option.defaultValue ""
    member _.RenameDevice(value) =
        try
            runtime |> Option.iter (fun r -> r.RenameDevice value)
            this.Notify(nameof this.DeviceName)
            setStatus "Имя устройства обновлено"
            true
        with ex ->
            setStatus ex.Message
            false
    member _.DeviceId = runtime |> Option.map (fun r -> r.Identity.DeviceId) |> Option.defaultValue "SHA256:00:11:22:33:…"
    member this.ShortId = Format.shortId this.DeviceId
    member _.PlatformName = runtime |> Option.map (fun r -> r.Platform.PlatformName) |> Option.defaultValue "Design"

    member _.KeyStoreName =
        match runtime with
        | Some r when r.Platform.KeyStore.IsProtected -> r.Platform.KeyStore.Name
        | Some r -> $"{r.Platform.KeyStore.Name} — без защиты ОС"
        | None -> "—"

    member _.DataDirectory = runtime |> Option.map (fun r -> r.Platform.AppDataDirectory) |> Option.defaultValue "—"
    member _.NetSyncVersion = NetSyncDiagnostics.version
    member _.AppVersion = typeof<MainViewModel>.Assembly.GetName().Version |> string

    member _.NetworkText
        with get () = networkText
        and set v = this.SetProperty(&networkText, v) |> ignore

    member _.StatusMessage
        with get () = statusMessage
        and set v = this.SetProperty(&statusMessage, v) |> ignore

    member _.Busy
        with get () = busy
        and set v = this.SetProperty(&busy, v) |> ignore

    // ---- devices
    member _.PairedDevices = paired
    member _.NearbyDevices = nearby
    member _.HasPaired = paired.Count > 0
    member _.HasNearby = nearby.Count > 0

    member internal _.Ping(deviceId: string) : Task =
        task {
            match node, paired |> Seq.tryFind (fun i -> i.DeviceId = deviceId) with
            | Some n, Some item ->
                try
                    let! rtt = n.PingAsync deviceId
                    item.PingText <- $"{rtt.TotalMilliseconds:F1} мс"
                with ex ->
                    item.PingText <- ex.Message
            | _ -> ()
        }

    member internal _.Remove(deviceId: string) : Task =
        guarded (fun () ->
            task {
                match node with
                | Some n ->
                    let name = n.Peers.TryFind deviceId |> Option.map (fun r -> r.Name) |> Option.defaultValue deviceId
                    do! n.UnpairAsync deviceId
                    setStatus $"Сопряжение с «{name}» удалено"
                | None -> ()
            })

    member internal _.Choose(device: DiscoveredDevice) =
        this.PairAddress <- string device.EndPoint
        setStatus $"Введите код, который показывает «{device.Name}»"

    /// Set by the view once it is attached to a window.
    member _.Ui
        with get () = ui
        and set v = ui <- v

    member internal _.ClipboardDirectory =
        // The Android head supplies a native ClipData adapter.
        if OperatingSystem.IsAndroid() then None
        else runtime |> Option.map (fun r -> System.IO.Path.Combine(r.Platform.AppDataDirectory, "clipboard-files"))

    member internal _.AttachClipboard(adapter: IClipboardAdapter) =
        runtime
        |> Option.bind (fun r -> r.Clipboard)
        |> Option.iter (fun clipboard -> clipboard.AttachClipboard(adapter))

    /// Device tab index stays fixed when optional tabs are hidden.
    member _.SelectedTab
        with get () = selectedTab
        and set v =
            if this.SetProperty(&selectedTab, v) then
                if v = 1 then
                    match selectedDevice with
                    | null -> ()
                    | d -> d.Refresh()
                elif v = relayTabIndex && refreshRelayCommand.CanExecute null then
                    refreshRelayCommand.Execute null

    member _.SelectedDevice
        with get () = selectedDevice
        and set v =
            this.SetProperty(&selectedDevice, v) |> ignore
            this.Notify(nameof this.HasSelectedDevice)
            this.Notify(nameof this.DeviceTabHeader)

    member _.HasSelectedDevice = not (isNull selectedDevice)

    member _.DeviceTabHeader =
        match selectedDevice with
        | null -> "Устройство"
        | d -> d.Name

    member _.Transfers: TransfersViewModel | null = transfersVm |> Option.toObj

    member _.TransfersHeader =
        match transfersVm with
        | Some t when t.ActiveCount > 0 -> $"Передачи ({t.ActiveCount})"
        | _ -> "Передачи"

    member _.HasTransfers = transfersVm.IsSome
    member _.HasSharedFolders = runtime |> Option.exists (fun r -> r.SharedFolders.IsSome)
    member _.LocalApps = localApps
    member _.HasLocalApps = not localApps.IsEmpty
    member _.PluginItems = pluginItems
    member _.ExtensionSummary =
        match runtime with
        | Some rt when OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() && not (OperatingSystem.IsAndroid()) ->
            let directory = System.IO.Path.Combine(rt.Platform.AppDataDirectory, "extensions")
            let count = rt.Extensions.Actions.Length
            $"Внешние действия · {count}\nМанифесты API v1 — {directory}\nРазрешения выдаются на странице устройства."
        | _ -> "На странице устройства можно запускать разрешённые действия."
    member _.HasRelay = runtime |> Option.exists (fun r -> r.Plugins.IsActive "relay")
    member _.RelayedDevices = relayed
    member _.HasRelayedDevices = relayed.Count > 0
    member _.RelayRequests = relayRequests
    member _.HasRelayRequests = relayRequests.Count > 0
    member _.RelayTabHeader = if relayRequests.Count = 0 then "Через соседей" else $"Через соседей ({relayRequests.Count})"
    member _.RefreshRelayCommand = refreshRelayCommand
    member _.RelayStatus
        with get () = relayStatus
        and set v = this.SetProperty(&relayStatus, v) |> ignore

    member val SharedFolders: SharedFoldersViewModel | null =
        runtime
        |> Option.bind (fun r -> r.SharedFolders |> Option.map (fun store ->
            SharedFoldersViewModel(r, store, (fun () -> ui), (fun text -> this.StatusMessage <- text))))
        |> Option.toObj

    member internal _.OpenDevice(deviceId: string) =
        match runtime with
        | Some rt ->
            match selectedDevice with
            | NonNull d when d.DeviceId = deviceId -> ()
            | _ -> this.SelectedDevice <- DeviceViewModel(rt, deviceId, (fun () -> ui), (fun text -> this.StatusMessage <- text))
            this.SelectedTab <- 1
        | None -> ()

    // ---- pairing
    member _.IsOfferOpen = offer.IsSome
    member _.OfferCode = offer |> Option.map (fun o -> Format.code o.Code) |> Option.defaultValue ""
    member _.OfferLink = offer |> Option.map (fun o -> o.Link) |> Option.defaultValue ""

    member _.OfferQr
        with get () = offerQr
        and set v = this.SetProperty(&offerQr, v) |> ignore

    member _.OfferRemaining
        with get () = offerRemaining
        and set v = this.SetProperty(&offerRemaining, v) |> ignore

    member _.PairAddress
        with get () = pairAddress
        and set v = this.SetProperty(&pairAddress, v) |> ignore

    member _.PairCode
        with get () = pairCode
        and set v = this.SetProperty(&pairCode, v) |> ignore

    member _.PairLink
        with get () = pairLink
        and set v = this.SetProperty(&pairLink, v) |> ignore

    member _.ShowCodeCommand = showCodeCommand
    member _.CancelOfferCommand = cancelOfferCommand
    member _.PairByCodeCommand = pairByCodeCommand
    member _.PairByLinkCommand = pairByLinkCommand
    member _.ReconnectCommand = reconnectCommand

    /// A relaydo://pair link opened from outside (QR scanned by the camera app, command line).
    member _.HandleLink(link: string) =
        this.PairLink <- link
        pairByLinkCommand.Execute null

    // ---- diagnostics
    member _.SelfTestStatus
        with get () = selfTestStatus
        and set v = this.SetProperty(&selfTestStatus, v) |> ignore

    member _.RunSelfTestCommand = selfTestCommand
