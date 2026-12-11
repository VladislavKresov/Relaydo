namespace Relaydo.ViewModels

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
    let mutable speed = ""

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
            speed <- if rate > 0.0 then $"{Format.bytes (int64 rate)}/с" else ""
            lastBytes <- next.DoneBytes
            lastTime <- now
        elif next.State <> Running then
            speed <- ""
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

    member _.Title = info |> Option.map (fun i -> i.Title) |> Option.defaultValue ""

    member _.Subtitle =
        match info with
        | Some i ->
            let arrow = if i.Direction = Sending then $"→ {peerName}" else $"← {peerName}"
            let files = if i.FileCount = 1 then "1 файл" else $"{i.FileCount} файлов"
            $"{arrow} · {files} · {Format.bytes i.TotalBytes}"
        | None -> ""

    member _.Progress =
        match info with
        | Some i when i.TotalBytes > 0L -> 100.0 * float i.DoneBytes / float i.TotalBytes
        | Some { State = Completed } -> 100.0
        | _ -> 0.0

    member _.ProgressText =
        match info with
        | Some i -> $"{Format.bytes i.DoneBytes} из {Format.bytes i.TotalBytes}" + (if speed = "" then "" else $" · {speed}")
        | None -> ""

    member _.StateText =
        match info with
        | Some i ->
            match i.State with
            | Waiting when i.DoneBytes > 0L -> "прервано, продолжится при подключении"
            | Waiting -> "ждёт устройство"
            | Running -> "идёт"
            | Completed -> "готово"
            | Failed reason -> $"ошибка: {reason}"
            | Cancelled -> "отменено"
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

/// A folder this device shares.
type SharedFolderItemViewModel(folder: SharedFolder, store: SharedFolderStore, reveal: string -> unit) =
    inherit ViewModelBase()
    let removeCommand = RelayCommand(fun () -> store.Remove folder.Id)
    let openCommand = RelayCommand(fun () -> reveal folder.Path)

    member _.Name = folder.Name
    member _.Path = folder.Path
    member _.Exists = Directory.Exists folder.Path

    member _.Writable
        with get () = folder.Writable
        and set v = if v <> folder.Writable then store.SetWritable(folder.Id, v)

    member _.RemoveCommand = removeCommand
    member _.OpenCommand = openCommand

/// Settings of files on this device: shared folders and the receive folder.
type SharedFoldersViewModel(runtime: AppRuntime, store: SharedFolderStore, ui: unit -> IUiServices | null, report: string -> unit) as this =
    inherit ViewModelBase()

    let items = ObservableCollection<SharedFolderItemViewModel>()

    let reveal (path: string) =
        match ui () with
        | null -> ()
        | services -> services.Reveal path

    let reload () =
        items.Clear()
        for f in store.All do
            items.Add(SharedFolderItemViewModel(f, store, reveal))
        this.Notify(nameof this.IsEmpty)

    let add () : Task =
        task {
            match ui () with
            | null -> ()
            | services ->
                match! services.PickFolderAsync "Папка, которую увидят ваши устройства" with
                | Some path ->
                    try
                        let f = store.Add path
                        report $"Папка «{f.Name}» открыта для устройств с правом просмотра"
                    with ex ->
                        report ex.Message
                | None -> ()
        }

    let changeReceive () : Task =
        task {
            match ui () with
            | null -> ()
            | services ->
                match! services.PickFolderAsync "Куда сохранять полученные файлы" with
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

    member _.Items = items
    member _.IsEmpty = items.Count = 0
    member _.ReceiveDirectory = runtime.ReceiveDirectory
    member _.AddCommand = addCommand
    member _.ChangeReceiveCommand = changeReceiveCommand
    member _.ResetReceiveCommand = resetReceiveCommand
