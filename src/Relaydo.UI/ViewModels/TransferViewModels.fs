namespace Relaydo.ViewModels

open Relaydo
open System
open System.Collections.ObjectModel
open System.IO
open System.Threading.Tasks
open CommunityToolkit.Mvvm.Input
open Relaydo.Core

/// One row of the transfer list. Updated in place so the progress bar moves smoothly.
type TransferItemViewModel(id: Guid, cancel: Guid -> Task, reveal: string -> unit) as this =
    inherit ViewModelBase()

    let mutable info: TransferInfo option = None
    let mutable peerName = ""
    let mutable lastBytes = 0L
    let mutable lastTime = DateTimeOffset.Now
    let mutable speed = 0L

    let cancelCommand = AsyncRelayCommand(fun () -> cancel id)
    let openCommand =
        RelayCommand(fun () ->
            match info with
            | Some { Location = Some dir } -> reveal dir
            | _ -> ())

    member _.Id = id

    member _.Update(next: TransferInfo, name: string) =
        let now = DateTimeOffset.Now
        let elapsed = (now - lastTime).TotalSeconds
        if next.State = Running && elapsed >= 1.0 then
            let rate = float (next.DoneBytes - lastBytes) / elapsed
            speed <- max 0L (int64 rate)
            lastBytes <- next.DoneBytes
            lastTime <- now
        elif next.State <> Running then
            speed <- 0L
            lastBytes <- next.DoneBytes
        info <- Some next
        peerName <- name
        for p in
            [ nameof this.Title
              nameof this.Subtitle
              nameof this.Progress
              nameof this.ProgressText
              nameof this.StateText
              nameof this.CanCancel
              nameof this.CanOpen ] do
            this.Notify p

    member _.Title = info |> Option.map Format.transferTitle |> Option.defaultValue ""

    member _.Subtitle =
        match info with
        | Some i ->
            let arrow = if i.Direction = Sending then $"→ {peerName}" else $"← {peerName}"
            let files = Format.fileCount i.FileCount
            $"{arrow} · {files} · {Format.bytes i.TotalBytes}"
        | None -> ""

    member _.Progress =
        match info with
        | Some i when i.TotalBytes > 0L -> 100.0 * float i.DoneBytes / float i.TotalBytes
        | Some { State = Completed } -> 100.0
        | _ -> 0.0

    member _.ProgressText =
        match info with
        | Some i ->
            let progress = Format.bytes i.DoneBytes + Locale.Text(" из ", " of ") + Format.bytes i.TotalBytes
            if speed > 0L then progress + $" · {Format.bytes speed}" + Locale.Text("/с", "/s") else progress
        | None -> ""

    member _.StateText =
        match info with
        | Some i ->
            match i.State with
            | Waiting when i.DoneBytes > 0L -> (Locale.Text("прервано, продолжится при подключении", "paused, will resume when connected"))
            | Waiting -> (Locale.Text("ждёт устройство", "waiting for device"))
            | Running -> (Locale.Text("идёт", "in progress"))
            | Completed -> (Locale.Text("готово", "complete"))
            | Failed reason -> (Locale.Text($"ошибка: {LocalText.error reason}", $"error: {LocalText.error reason}"))
            | Cancelled -> (Locale.Text("отменено", "canceled"))
        | None -> ""

    member _.CanCancel =
        match info with
        | Some { State = Waiting }
        | Some { State = Running } -> true
        | _ -> false

    member _.CanOpen =
        match info with
        | Some { Direction = Receiving; State = Completed; Location = Some _ } -> true
        | _ -> false

    member _.CancelCommand = cancelCommand
    member _.OpenCommand = openCommand

/// All transfers, both directions.
type TransfersViewModel(runtime: AppRuntime, transfers: TransferService, ui: unit -> IUiServices | null) =
    inherit ViewModelBase()

    let items = ObservableCollection<TransferItemViewModel>()

    let reveal (path: string) =
        match ui () with
        | null -> ()
        | services -> services.Reveal path

    let cancel (id: Guid) = transfers.CancelAsync id

    let clearCommand = RelayCommand(fun () -> transfers.ClearFinished())
    let openInboxCommand =
        RelayCommand(fun () ->
            let dir = runtime.ReceiveDirectory
            Directory.CreateDirectory dir |> ignore
            reveal dir)

    member this.Refresh() =
        let list = transfers.Transfers
        let name (peerId: string) =
            runtime.Peers.TryFind peerId |> Option.map (fun p -> p.Name) |> Option.defaultValue (Format.shortId peerId)
        // Same order as the service; rows are reused by id.
        let existing = items |> Seq.map (fun i -> i.Id, i) |> dict
        let rows =
            list
            |> List.map (fun t ->
                let row =
                    match existing.TryGetValue t.Id with
                    | true, r -> r
                    | _ -> TransferItemViewModel(t.Id, cancel, reveal)
                row.Update(t, name t.PeerId)
                row)
        let sameOrder = rows.Length = items.Count && Seq.forall2 (fun (a: TransferItemViewModel) b -> obj.ReferenceEquals(a, b)) rows items
        if not sameOrder then
            items.Clear()
            for r in rows do
                items.Add r
        this.Notify(nameof this.IsEmpty)
        this.Notify(nameof this.ActiveCount)

    member _.Items = items
    member _.IsEmpty = items.Count = 0
    member _.ActiveCount = items |> Seq.filter (fun i -> i.CanCancel) |> Seq.length
    member _.ReceiveDirectory = runtime.ReceiveDirectory
    member _.ClearCommand = clearCommand
    member _.OpenInboxCommand = openInboxCommand

type SharedFolderPeerViewModel(peer: PeerRecord, selected: string -> bool, setSelected: string -> bool -> unit) as this =
    inherit ViewModelBase()

    member _.Name = $"{peer.Name} ({Format.shortId peer.DeviceId})"
    member _.Selected
        with get () = selected peer.DeviceId
        and set value = setSelected peer.DeviceId value

    member _.Refresh() = this.Notify(nameof this.Selected)

/// A folder this device shares.
type SharedFolderItemViewModel(folder: SharedFolder, store: SharedFolderStore, reveal: string -> unit, report: string -> unit) as this =
    inherit ViewModelBase()

    let mutable current = folder
    let mutable lastSelected =
        match folder.Access with
        | FolderAccess.SelectedDevices ids -> ids
        | _ -> Set.empty
    let mutable peerKeys = []
    let mutable audience: PeerRecord list = []
    let devices = ObservableCollection<SharedFolderPeerViewModel>()
    let removeCommand = RelayCommand(fun () ->
        store.Remove folder.Id
        if OperatingSystem.IsAndroid() then
            match AppRuntime.Current with
            | NonNull runtime ->
                let root = Path.Combine(runtime.Platform.AppDataDirectory, "shared-imports")
                match Directory.GetParent folder.Path with
                | NonNull parent when Path.GetDirectoryName(parent.FullName) = root && fst (Guid.TryParseExact(parent.Name, "N")) ->
                    try parent.Delete(true) with ex -> report (LocalText.error ex.Message)
                | _ -> ()
            | _ -> ())
    let openCommand = RelayCommand(fun () -> reveal folder.Path)

    let apply change =
        try change ()
        with ex -> report (LocalText.error ex.Message)
        store.TryFind folder.Id |> Option.iter this.Update

    member _.Name = current.Name
    member _.Path = current.Path
    member _.Exists = Directory.Exists current.Path
    member _.Id = folder.Id

    member _.Writable
        with get () = current.Writable
        and set v = if v <> current.Writable then apply (fun () -> store.SetWritable(folder.Id, v))

    member _.AccessMode
        with get () =
            match current.Access with
            | FolderAccess.SelectedDevices _ -> 0
            | FolderAccess.AllPaired -> 1
            | FolderAccess.DevicePermissions -> 2
        and set value =
            if value >= 0 && value <= 2 && value <> this.AccessMode then
                let access =
                    match value with
                    | 0 -> FolderAccess.SelectedDevices lastSelected
                    | 1 -> FolderAccess.AllPaired
                    | _ -> FolderAccess.DevicePermissions
                apply (fun () -> store.SetAccess(folder.Id, access))

    member _.SelectDevices = this.AccessMode = 0
    member _.AudienceText =
        let visible = audience |> List.filter (fun peer -> FolderAccess.canRead peer current)
        match current.Access, visible with
        | _, [] -> (Locale.Text("Доступ никому не открыт", "No devices have access"))
        | FolderAccess.AllPaired, _ -> (Locale.Text("Доступ всем сопряжённым устройствам", "All paired devices have access"))
        | _, peers ->
            let names = peers |> List.map (fun peer -> $"{peer.Name} ({Format.shortId peer.DeviceId})") |> String.concat ", "
            (Locale.Text($"Доступ открыт: {names}", $"Shared with {names}"))
    member _.Devices = devices
    member _.RemoveCommand = removeCommand
    member _.OpenCommand = openCommand

    member _.Update(next: SharedFolder) =
        if current <> next then
            current <- next
            match next.Access with
            | FolderAccess.SelectedDevices ids -> lastSelected <- ids
            | _ -> ()
            this.Notify(nameof this.Writable)
            this.Notify(nameof this.AccessMode)
            this.Notify(nameof this.SelectDevices)
            this.Notify(nameof this.AudienceText)
            for device in devices do device.Refresh()

    member _.UpdateDevices(peers: PeerRecord list) =
        if audience <> peers then
            let before = this.AudienceText
            audience <- peers
            if before <> this.AudienceText then this.Notify(nameof this.AudienceText)
        let keys = peers |> List.map (fun p -> p.DeviceId, p.Name)
        if peerKeys <> keys then
            peerKeys <- keys
            devices.Clear()
            for peer in peers do
                let selected id = lastSelected.Contains id
                let setSelected id value =
                    if this.SelectDevices && value <> selected id then
                        let ids = if value then lastSelected.Add id else lastSelected.Remove id
                        apply (fun () -> store.SetAccess(folder.Id, FolderAccess.SelectedDevices ids))
                devices.Add(SharedFolderPeerViewModel(peer, selected, setSelected))

/// Settings of files on this device: shared folders and the receive folder.
type SharedFoldersViewModel(runtime: AppRuntime, store: SharedFolderStore, ui: unit -> IUiServices | null, report: string -> unit) as this =
    inherit ViewModelBase()

    let items = ObservableCollection<SharedFolderItemViewModel>()

    let reveal (path: string) =
        match ui () with
        | null -> ()
        | services -> services.Reveal path

    let reload () =
        let folders = store.All
        let ids = folders |> List.map (fun folder -> folder.Id) |> Set.ofList
        for item in Seq.toArray items do
            if not (ids.Contains item.Id) then items.Remove item |> ignore
        let peers = runtime.Node.Peers.All |> List.filter (fun peer -> not peer.RevokedByPeer)
        for folder in folders do
            let item =
                match items |> Seq.tryFind (fun item -> item.Id = folder.Id) with
                | Some item -> item.Update folder; item
                | None ->
                    let item = SharedFolderItemViewModel(folder, store, reveal, report)
                    items.Add item
                    item
            item.UpdateDevices peers
        this.Notify(nameof this.IsEmpty)

    let add () : Task =
        task {
            match ui () with
            | null -> ()
            | services ->
                match! services.PickFolderAsync((Locale.Text("Папка, которую увидят ваши устройства", "Choose a folder to share with your devices")), true) with
                | Some path ->
                    try
                        let f = store.Add path
                        report (Locale.Text($"Выберите, кому открыть папку «{f.Name}»", $"Choose which devices can access “{f.Name}”"))
                    with ex ->
                        report (LocalText.error ex.Message)
                | None -> ()
        }

    let changeReceive () : Task =
        task {
            match ui () with
            | null -> ()
            | services ->
                match! services.PickFolderAsync((Locale.Text("Куда сохранять полученные файлы", "Choose where to save received files")), false) with
                | Some path ->
                    runtime.Settings.SetString(SettingKeys.ReceiveDirectory, path)
                    this.Notify(nameof this.ReceiveDirectory)
                | None -> ()
        }

    let addCommand = AsyncRelayCommand(fun () -> add ())
    let changeReceiveCommand = AsyncRelayCommand(fun () -> changeReceive ())
    let resetReceiveCommand =
        RelayCommand(fun () ->
            runtime.Settings.Remove SettingKeys.ReceiveDirectory
            this.Notify(nameof this.ReceiveDirectory))

    do
        reload ()
        store.Changed.Add(fun () -> Avalonia.Threading.Dispatcher.UIThread.Post(fun () -> reload ()))
        runtime.Node.Peers.Changed.Add(fun () -> Avalonia.Threading.Dispatcher.UIThread.Post(fun () -> reload ()))

    member _.Items = items
    member _.IsEmpty = items.Count = 0
    member _.ReceiveDirectory = runtime.ReceiveDirectory
    member _.AddCommand = addCommand
    member _.ChangeReceiveCommand = changeReceiveCommand
    member _.ResetReceiveCommand = resetReceiveCommand
