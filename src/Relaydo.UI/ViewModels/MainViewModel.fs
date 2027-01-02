namespace Relaydo.ViewModels

open Relaydo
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

    member _.Id = id
    member _.Name = LocalText.pluginName metadata
    member _.Description = LocalText.pluginDescription metadata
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
        if metadata.Required then (Locale.Text("Обязательный", "Required"))
        elif plugin.EnabledOnRestart && not missing.IsEmpty then
            let names =
                host.Plugins
                |> List.choose (fun p -> if List.contains p.Metadata.Id missing then Some (LocalText.pluginName p.Metadata) else None)
                |> String.concat ", "
            if plugin.IsActive then (Locale.Text($"Будет выключен при перезапуске. Требуется: {names}", $"Will be disabled on restart. Requires {names}."))
            else (Locale.Text($"Требуется: {names}", $"Requires {names}"))
        elif plugin.IsActive <> plugin.EnabledOnRestart then
            if plugin.EnabledOnRestart then (Locale.Text("Будет включён при перезапуске", "Will be enabled on restart")) else (Locale.Text("Будет выключен при перезапуске", "Will be disabled on restart"))
        elif plugin.IsActive then (Locale.Text("Включён", "Enabled"))
        else (Locale.Text("Выключен", "Disabled"))

    member _.Refresh() =
        this.Notify(nameof this.Name)
        this.Notify(nameof this.Description)
        this.Notify(nameof this.Enabled)
        this.Notify(nameof this.Status)

type RelayPairingRequestViewModel(request: RelayPairingRequest, reply: Guid -> bool -> unit) =
    inherit ViewModelBase()
    let accept = RelayCommand(fun () -> reply request.Id true)
    let decline = RelayCommand(fun () -> reply request.Id false)

    member _.Id = request.Id
    member _.Name = request.DeviceName
    member _.Detail = (Locale.Text($"{Format.shortId request.DeviceId} · через {request.ViaName}", $"{Format.shortId request.DeviceId} · via {request.ViaName}"))
    member _.AcceptCommand = accept
    member _.DeclineCommand = decline

/// Main screen: devices and pairing, the page of one device (chat, files), transfers, shared folders.
type MainViewModel(runtime: AppRuntime option) as this =
    inherit ViewModelBase()

    let paired = ObservableCollection<PeerItemViewModel>()
    let relayRequests = ObservableCollection<RelayPairingRequestViewModel>()
    let appsTabIndex = 5
    let apps = ApplicationsViewModel(runtime, fun id -> this.OpenDevice id)
    let log = runtime |> Option.map (fun r -> r.CreateLogger "Relaydo.UI")

    let statusMessage = DisplayText((fun () -> this.Notify(nameof this.StatusMessage)), (fun () -> ""))
    let mutable networkText = (Locale.Text("Запуск…", "Starting…"))
    let mutable offer: PairingOffer option = None
    let mutable offerQr: Bitmap | null = null
    let mutable offerRemaining = ""
    let mutable pairAddress = ""
    let mutable pairCode = ""
    let mutable pairLink = ""
    let mutable busy = false
    let selfTestStatus = DisplayText((fun () -> this.Notify(nameof this.SelfTestStatus)), (fun () -> (Locale.Text("Не запускалась", "Not run yet"))))
    let mutable refreshQueued = 0
    let mutable ui: IUiServices | null = null
    let mutable selectedTab = 0
    let mutable chatVisible = false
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

    let setStatus format = statusMessage.Show(format)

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
                        setStatus (fun () -> (Locale.Text($"Ошибка: {LocalText.error message}", $"Error: {LocalText.error message}")))
                        log |> Option.iter (fun l -> l.LogWarning(ex, "UI action failed"))
                finally
                    this.Busy <- false
        }

    let remoteControlActive () =
        runtime |> Option.bind _.RemoteDesktop |> Option.exists _.UnderControl

    let replyToRelayPairing id accept =
        match node with
        | _ when accept && remoteControlActive () ->
            setStatus (fun () -> Locale.Text("Сначала завершите удалённое управление.", "End remote control first."))
        | Some n when n.ReplyToRelayPairing(id, accept) ->
            setStatus (fun () -> if accept then Locale.Text("Запрос принят. Устанавливаем соединение…", "Request accepted. Connecting…") else Locale.Text("Запрос отклонён", "Request declined"))
        | _ -> setStatus (fun () -> Locale.Text("Запрос уже закрыт или истёк", "The request has closed or expired."))

    let pendingPairs = Collections.Generic.HashSet<string>()
    let requestRelayPairing (device: RelayedDevice) : Task =
        task {
            match node with
            | None -> ()
            | Some _ when remoteControlActive () ->
                setStatus (fun () -> Locale.Text("Сначала завершите удалённое управление.", "End remote control first."))
            | Some n when n.Peers.TryFind device.DeviceId |> Option.exists (fun peer -> not peer.RevokedByPeer) -> ()
            | Some n when pendingPairs.Add device.DeviceId ->
                setStatus (fun () -> Locale.Text($"Ждём подтверждения от «{device.Name}» до 60 секунд.", $"Waiting up to 60 seconds for “{device.Name}” to accept."))
                try
                    try
                        let! peer = n.RequestRelayPairingAsync device
                        setStatus (fun () -> Locale.Text($"Устройство «{peer.Name}» добавлено через «{device.ViaName}»", $"Added “{peer.Name}” via “{device.ViaName}”"))
                    with ex ->
                        statusMessage.Error ex.Message
                        log |> Option.iter (fun l -> l.LogWarning(ex, "Pairing requested through a relay failed"))
                finally
                    pendingPairs.Remove device.DeviceId |> ignore
            | _ -> ()
        }

    let directory =
        DeviceDirectory(runtime, (fun d -> this.Choose d), requestRelayPairing, fun () ->
            this.Notify(nameof this.NearbyDevices)
            this.Notify(nameof this.HasNearby)
            this.Notify(nameof this.AvailableDevices)
            this.Notify(nameof this.HasAvailableDevices))

    let syncPages force =
        directory.Sync(selectedTab = 0 && BackgroundMode.Visible, force)
        if selectedTab = appsTabIndex && BackgroundMode.Visible then apps.Sync(force)

    let refresh () =
        match node with
        | None -> ()
        | Some n ->
            this.NetworkText <-
                if n.ListenPort > 0 then (Locale.Text($"Слушает порт {n.ListenPort}", $"Listening on port {n.ListenPort}")) else (Locale.Text("Сеть не запущена", "Network not running"))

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
                item.DeviceOs <- r.Platform
                item.Name <- r.Name
                item.Platform <- if r.Name = r.TechnicalName then r.Platform else $"{r.Platform} · {r.TechnicalName}"
                item.Status <- n.Status r.DeviceId
                item.Unread <- runtime |> Option.bind (fun rt -> rt.Chat) |> Option.map (fun chat -> chat.Unread r.DeviceId) |> Option.defaultValue 0
                item.Detail <-
                    match n.TryGetSession r.DeviceId with
                    | Some s ->
                        let connection =
                            match s.RelayDeviceId with
                            | Some id ->
                                let name = n.Peers.TryFind id |> Option.map _.Name |> Option.defaultValue (Format.shortId id)
                                Locale.Text($"Через «{name}»", $"Via “{name}”")
                            | None ->
                                let ep = match s.RemoteEndPoint with null -> "" | ep -> string ep
                                let direction = if s.Direction = Outbound then "→" else "←"
                                $"{direction} {ep}"
                        connection + (if s.IsDegraded then (Locale.Text(" · UDP недоступен", " · UDP unavailable")) else "")
                    | None ->
                        match r.LastSeen with
                        | Some t -> (Locale.Text($"был {Format.ago t}", $"last seen {Format.ago t}"))
                        | None -> (Locale.Text("ещё не подключалось", "never connected"))

            syncPages false
            this.Notify(nameof this.PairedCount)
            this.Notify(nameof this.IsListening)
            this.Notify(nameof this.HasPaired)
            this.Notify(nameof this.HasTrustedPeer)

            let requests = n.RelayPairingRequests
            for row in List.ofSeq relayRequests do
                if not (requests |> List.exists (fun request -> request.Id = row.Id)) then
                    relayRequests.Remove row |> ignore
            for request in requests do
                if not (relayRequests |> Seq.exists (fun row -> row.Id = request.Id)) then
                    relayRequests.Add(RelayPairingRequestViewModel(request, replyToRelayPairing))
                    match ui with
                    | null -> ()
                    | services -> services.Notify((Locale.Text("Запрос на спаривание", "Pairing request")), (Locale.Text($"«{request.DeviceName}» · Устройства → Входящие запросы", $"“{request.DeviceName}” · Devices → Incoming requests")))
            this.Notify(nameof this.HasRelayRequests)

            // The open device page and the transfer list.
            match selectedDevice with
            | null -> ()
            | d when records |> List.exists (fun r -> r.DeviceId = d.DeviceId) ->
                if selectedTab = 1 then d.Refresh(chatVisible && BackgroundMode.Visible)
                this.Notify(nameof this.DeviceTabHeader)
            | _ ->
                this.SelectedDevice <- null
                if selectedTab = 1 then this.SelectedTab <- 0
            transfersVm |> Option.iter (fun t -> t.Refresh())
            this.Notify(nameof this.TransfersHeader)
            this.Notify(nameof this.HasActiveTransfers)

    let queueRefresh () =
        if BackgroundMode.Visible && Interlocked.Exchange(&refreshQueued, 1) = 0 then
            Dispatcher.UIThread.Post(fun () ->
                Volatile.Write(&refreshQueued, 0)
                if BackgroundMode.Visible then refresh ())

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
                    setStatus (fun () -> (Locale.Text($"Спаривание с {ep}…", $"Pairing with {ep}…")))
                    let! record = n.PairWithCodeAsync(ep, pairCode)
                    setStatus (fun () -> (Locale.Text($"Спарено с «{record.Name}». Проверьте, что на нём показан код устройства {Format.shortId record.DeviceId}", $"Paired with “{record.Name}”. Verify that it displays device code {Format.shortId record.DeviceId}.")))
                    this.PairCode <- ""
                    this.PairAddress <- ""
                | _, None -> setStatus (fun () -> (Locale.Text("Введите адрес устройства: IP или IP:порт", "Enter the device IP address, optionally followed by :port.")))
                | None, _ -> ()
            })

    let pairByLink () : Task =
        guarded (fun () ->
            task {
                match node with
                | Some n ->
                    setStatus (fun () -> (Locale.Text("Спаривание по ссылке…", "Pairing via link…")))
                    let! record = n.PairWithLinkAsync pairLink
                    setStatus (fun () -> (Locale.Text($"Спарено с «{record.Name}»", $"Paired with “{record.Name}”")))
                    this.PairLink <- ""
                | None -> ()
            })

    let runSelfTest () : Task =
        task {
            match runtime with
            | None -> selfTestStatus.Show(fun () -> (Locale.Text("Недоступно в дизайнере", "Unavailable in the designer")))
            | Some rt ->
                selfTestStatus.Show(fun () -> (Locale.Text("Выполняется…", "Running…")))
                try
                    let netLog = NetSyncLogger(rt.CreateLogger "NetSync")
                    let! r = NetSyncDiagnostics.runLoopbackAsync rt.Identity netLog CancellationToken.None
                    selfTestStatus.Show(fun () ->
                        let ms = Format.milliseconds
                        $"OK · {ms r.Total} (TCP {ms r.TcpRoundTrip}, UDP {ms r.UdpRoundTrip})"
                        + (if r.Degraded then (Locale.Text(" · UDP недоступен", " · UDP unavailable")) else ""))
                with ex ->
                    let message = ex.Message
                    selfTestStatus.Show(fun () -> (Locale.Text($"Ошибка: {LocalText.error message}", $"Error: {LocalText.error message}")))
        }

    let showCodeCommand = RelayCommand(showCode)
    let cancelOfferCommand = RelayCommand(cancelOffer)
    let pairByCodeCommand = AsyncRelayCommand(Func<Task>(pairByCode))
    let pairByLinkCommand = AsyncRelayCommand(Func<Task>(pairByLink))
    let reconnectCommand = RelayCommand(fun () ->
        node |> Option.iter (fun n -> n.ReconnectNow())
        syncPages true)
    let selfTestCommand = AsyncRelayCommand(Func<Task>(runSelfTest))

    let notify (title: string) (message: string) =
        onUi (fun () ->
            match ui with
            | null -> ()
            | services -> services.Notify(title, message))

    let peerName (rt: AppRuntime) (peerId: string) =
        rt.Peers.TryFind peerId |> Option.map (fun p -> p.Name) |> Option.defaultValue (Format.shortId peerId)

    let refreshLanguage () =
        refresh ()
        for item in paired do
            item.Notify(nameof item.StatusText)
            item.Notify(nameof item.PingText)
        directory.RefreshLanguage()
        for item in relayRequests do item.Notify(nameof item.Detail)
        for item in pluginItems do item.Refresh()
        apps.RefreshLanguage()
        match this.SharedFolders with
        | null -> ()
        | folders ->
            for folder in folders.Items do folder.Notify(nameof folder.AudienceText)
        match selectedDevice with
        | null -> ()
        | device -> device.RefreshLanguage()
        for label in [ nameof this.DeviceTabHeader
                       nameof this.StatusMessage
                       nameof this.SelfTestStatus
                       nameof this.KeyStoreName
                       nameof this.ExtensionSummary ] do
            this.Notify label

    do
        match runtime with
        | Some rt ->
            Locale.Changed.Add(fun () -> onUi refreshLanguage)
            let n = rt.Node
            n.StateChanged.Add(fun () -> queueRefresh ())
            rt.Chat |> Option.iter (fun chat ->
                chat.Changed.Add(fun _ -> queueRefresh ())
                chat.MessageReceived.Add(fun m ->
                    onUi (fun () ->
                        let viewing =
                            BackgroundMode.Visible && chatVisible && selectedTab = 1
                            && match selectedDevice with
                               | null -> false
                               | d -> d.DeviceId = m.PeerId
                        if not viewing && (ui |> Option.ofObj |> Option.exists _.IsActive) then
                            let text = if m.Text.Length > 120 then m.Text.Substring(0, 120) + "…" else m.Text
                            notify (peerName rt m.PeerId) text)))
            rt.Transfers |> Option.iter (fun files ->
                files.Changed.Add(fun () -> queueRefresh ())
                files.Finished.Add(fun t ->
                    let who = peerName rt t.PeerId
                    match t.Direction, t.State with
                    | Receiving, Completed -> notify (Locale.Text($"Получено от {who}", $"Received from {who}")) $"{Format.transferTitle t} → {rt.ReceiveDirectory}"
                    | Sending, Completed -> notify (Locale.Text($"Отправлено: {who}", $"Sent to {who}")) (Format.transferTitle t)
                    | _, Failed reason -> notify (Locale.Text($"Передача не удалась ({who})", $"Transfer failed ({who})")) $"{Format.transferTitle t}: {LocalText.error reason}"
                    | _ -> ()))
            n.PairingCompleted.Add(fun record ->
                onUi (fun () -> setStatus (fun () -> (Locale.Text($"Спарено с «{record.Name}» (код устройства {Format.shortId record.DeviceId})", $"Paired with “{record.Name}” (device code {Format.shortId record.DeviceId})")))))
            let uiTimer = DispatcherTimer(Interval = TimeSpan.FromSeconds 1.)
            let relayTimer = DispatcherTimer(Interval = TimeSpan.FromSeconds 30.)
            uiTimer.Tick.Add(fun _ -> refresh ())
            relayTimer.Tick.Add(fun _ -> syncPages true)
            let syncTimers () =
                // Network, message and file events already schedule a refresh.
                // Keep a fast clock only for visible live controls and countdowns.
                let seconds = if offer.IsSome || selectedTab = 1 || selectedTab = 2 then 1. else 15.
                let interval = TimeSpan.FromSeconds seconds
                if uiTimer.Interval <> interval then uiTimer.Interval <- interval
                uiTimer.IsEnabled <- BackgroundMode.Visible
                relayTimer.IsEnabled <- BackgroundMode.Visible && selectedTab = 0 && rt.Plugins.IsActive "relay"
            this.PropertyChanged.Add(fun change ->
                if change.PropertyName = nameof this.SelectedTab || change.PropertyName = nameof this.IsOfferOpen then syncTimers ())
            BackgroundMode.VisibilityChanged.Add(fun visible ->
                syncTimers ()
                syncPages visible
                if visible then refresh ())
            syncTimers ()
            rt.StartNodeAsync().ContinueWith(fun (t: Task) ->
                onUi (fun () ->
                    if t.IsFaulted then
                        this.NetworkText <- (Locale.Text("Сеть не запущена", "Network not running"))
                        let reason = match t.Exception with null -> "" | e -> e.GetBaseException().Message
                        setStatus (fun () -> (Locale.Text($"Ошибка запуска сети: {LocalText.error reason}", $"Could not start the network. {LocalText.error reason}")))
                    refresh ()))
            |> ignore
        | None -> ()

    /// Design-time constructor (Avalonia previewer).
    new() = MainViewModel(None)

    // ---- this device
    member _.DeviceName = runtime |> Option.map (fun r -> r.DeviceName) |> Option.defaultValue (Locale.Text("Мой компьютер", "My computer"))
    member _.TechnicalName = runtime |> Option.map (fun r -> r.Platform.DefaultDeviceName) |> Option.defaultValue ""
    member _.RenameDevice(value) =
        try
            runtime |> Option.iter (fun r -> r.RenameDevice value)
            this.Notify(nameof this.DeviceName)
            setStatus (fun () -> (Locale.Text("Имя устройства обновлено", "Device name updated")))
            true
        with ex ->
            statusMessage.Error ex.Message
            false
    member _.DeviceId = runtime |> Option.map (fun r -> r.Identity.DeviceId) |> Option.defaultValue "SHA256:00:11:22:33:…"
    member this.ShortId = Format.shortId this.DeviceId
    member _.PlatformName = runtime |> Option.map (fun r -> r.Platform.PlatformName) |> Option.defaultValue "Design"

    member _.KeyStoreName =
        match runtime with
        | Some r when r.Platform.KeyStore.IsProtected -> r.Platform.KeyStore.Name
        | Some r -> (Locale.Text($"{r.Platform.KeyStore.Name} — без защиты ОС", $"{r.Platform.KeyStore.Name} — no OS protection"))
        | None -> "—"

    member _.DataDirectory = runtime |> Option.map (fun r -> r.Platform.AppDataDirectory) |> Option.defaultValue "—"
    member _.NetSyncVersion = NetSyncDiagnostics.version
    member _.AppVersion = typeof<MainViewModel>.Assembly.GetName().Version |> string

    member _.NetworkText
        with get () = networkText
        and set v = this.SetProperty(&networkText, v) |> ignore

    member _.StatusMessage
        with get () = statusMessage.Value
        and set v = statusMessage.Value <- v

    member _.Busy
        with get () = busy
        and set v = this.SetProperty(&busy, v) |> ignore

    // ---- devices
    member _.IsListening = node |> Option.exists (fun n -> n.ListenPort > 0)
    member _.PairedCount = paired.Count
    member _.PairedDevices = paired
    member _.NearbyDevices = directory.Nearby
    member _.HasPaired = paired.Count > 0
    member _.HasTrustedPeer = paired |> Seq.exists (fun p -> p.Status <> Revoked)
    member _.HasNearby = not directory.Nearby.IsEmpty
    member _.AvailableDevices = directory.Available
    member _.HasAvailableDevices = not directory.Available.IsEmpty

    member internal _.Ping(deviceId: string) : Task =
        task {
            match node, paired |> Seq.tryFind (fun i -> i.DeviceId = deviceId) with
            | Some n, Some item ->
                try
                    let! rtt = n.PingAsync deviceId
                    item.SetPing rtt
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
                    setStatus (fun () -> (Locale.Text($"Сопряжение с «{name}» удалено", $"Unpaired from “{name}”")))
                | None -> ()
            })

    member internal _.Choose(device: DiscoveredDevice) =
        this.PairAddress <- string device.EndPoint
        setStatus (fun () -> (Locale.Text($"Введите код, который показывает «{device.Name}»", $"Enter the code shown on “{device.Name}”")))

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

    member _.HasFileSection = this.HasTransfers || this.HasSharedFolders

    member internal _.SetChatVisible(visible) =
        if chatVisible <> visible then
            chatVisible <- visible
            if visible && selectedTab = 1 && BackgroundMode.Visible then queueRefresh ()

    /// Device tab index stays fixed when optional tabs are hidden.
    member _.SelectedTab
        with get () = selectedTab
        and set v =
            if this.SetProperty(&selectedTab, v) then
                if v = 1 then
                    match selectedDevice with
                    | null -> ()
                    | d -> d.Refresh(chatVisible && BackgroundMode.Visible)
                syncPages true

    member _.SelectedDevice
        with get () = selectedDevice
        and set v =
            chatVisible <- false
            this.SetProperty(&selectedDevice, v) |> ignore
            this.Notify(nameof this.HasSelectedDevice)
            this.Notify(nameof this.DeviceTabHeader)

    member _.HasSelectedDevice = not (isNull selectedDevice)

    member _.DeviceTabHeader =
        match selectedDevice with
        | null -> (Locale.Text("Устройство", "Device"))
        | d -> d.Name

    member _.Transfers: TransfersViewModel | null = transfersVm |> Option.toObj

    member _.TransfersHeader =
        match transfersVm with
        | Some t when t.ActiveCount > 0 -> (Locale.Text($"Передачи ({t.ActiveCount})", $"Transfers ({t.ActiveCount})"))
        | _ -> (Locale.Text("Передачи", "Transfers"))

    member _.HasActiveTransfers = transfersVm |> Option.exists (fun t -> t.ActiveCount > 0)
    member _.HasTransfers = transfersVm.IsSome
    member _.HasSharedFolders = runtime |> Option.exists (fun r -> r.SharedFolders.IsSome)
    member _.Apps = apps
    member _.PluginItems = pluginItems
    member _.ExtensionSummary =
        match runtime with
        | Some rt when OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() && not (OperatingSystem.IsAndroid()) ->
            let directory = System.IO.Path.Combine(rt.Platform.AppDataDirectory, "extensions")
            let count = rt.Extensions.Actions.Length
            (Locale.Text($"Внешние действия · {count}\nМанифесты API v1 — {directory}\nРазрешения выдаются на странице устройства.", $"External actions · {count}\nAPI v1 manifests — {directory}\nManage permissions on the device page."))
        | _ -> (Locale.Text("Открывайте приложения подключённых устройств в разделе «Приложения».", "Open apps from connected devices in Apps."))
    member _.RelayRequests = relayRequests
    member _.HasRelayRequests = relayRequests.Count > 0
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
        with get () = selfTestStatus.Value
        and set v = selfTestStatus.Value <- v

    member _.RunSelfTestCommand = selfTestCommand
