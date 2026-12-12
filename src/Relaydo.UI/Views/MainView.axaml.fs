namespace Relaydo.Views

open System
open System.IO
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Notifications
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Markup.Xaml
open Avalonia.Platform.Storage
open Avalonia.Threading
open Relaydo.Platform
open Relaydo.ViewModels

/// Pickers, launcher and notifications of the window the view lives in.
type internal TopLevelServices(top: TopLevel, notifications: WindowNotificationManager) =
    static let localPaths (items: IStorageItem seq) =
        items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    interface IUiServices with
        member _.PickFilesAsync(title) =
            task {
                let! files = top.StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title = title, AllowMultiple = true))
                return localPaths (files |> Seq.cast<IStorageItem>)
            }

        member _.PickFolderAsync(title) =
            task {
                let! folders = top.StorageProvider.OpenFolderPickerAsync(FolderPickerOpenOptions(Title = title, AllowMultiple = false))
                return localPaths (folders |> Seq.cast<IStorageItem>) |> List.tryHead
            }

        member _.Reveal(path) =
            if Directory.Exists path then
                top.Launcher.LaunchDirectoryInfoAsync(DirectoryInfo path) |> ignore

        member _.Notify(title, message) =
            notifications.Show(Notification(title, message, NotificationType.Information, TimeSpan.FromSeconds 6.0))

type MainView() as this =
    inherit UserControl()

    let mutable services: TopLevelServices option = None
    let clipboardCleanup = DispatcherTimer(Interval = TimeSpan.FromSeconds 30.)
    let mutable clipboardAdapter: ClipboardAdapter option = None

    do AvaloniaXamlLoader.Load(this)

    let viewModel () =
        match this.DataContext with
        | :? MainViewModel as vm -> Some vm
        | _ -> None

    let device () =
        viewModel ()
        |> Option.bind (fun vm ->
            match vm.SelectedDevice with
            | null -> None
            | d -> Some d)

    /// Gives the view model the window's services once both exist.
    let connect () =
        clipboardCleanup.Stop()
        clipboardAdapter <- None
        match viewModel (), TopLevel.GetTopLevel this with
        | Some vm, NonNull top ->
            let current =
                match services with
                | Some existing -> existing
                | None ->
                    let manager = WindowNotificationManager(top, Position = NotificationPosition.BottomRight, MaxItems = 3)
                    let created = TopLevelServices(top, manager)
                    services <- Some created
                    created
            vm.Ui <- current
            let systemClipboard () =
                top.Clipboard |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp "Системный буфер обмена недоступен")
            vm.ClipboardDirectory |> Option.iter (fun directory ->
                let adapter = ClipboardAdapter(
                    top, directory,
                    (fun () -> (systemClipboard ()).TryGetDataAsync()),
                    (fun data ->
                        task {
                            let target = systemClipboard ()
                            do! target.SetDataAsync(data)
                            if OperatingSystem.IsWindows() then do! target.FlushAsync()
                        }))
                vm.AttachClipboard adapter
                if OperatingSystem.IsWindows() then
                    clipboardAdapter <- Some adapter
                    clipboardCleanup.Start()
                    adapter.PruneAsync() |> ignore)
        | _ -> ()

    let droppedPaths (e: DragEventArgs) =
        match e.DataTransfer.TryGetFiles() with
        | null -> []
        | items -> items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    do
        clipboardCleanup.Tick.Add(fun _ -> clipboardAdapter |> Option.iter (fun adapter -> adapter.PruneAsync() |> ignore))

        // Drag and drop files onto a device page sends them.
        match this.FindControl<Grid>("DevicePage") with
        | null -> ()
        | page ->
            let tools = this.FindControl<ScrollViewer>("DeviceTools") |> nonNull
            let mutable stacked = false
            page.SizeChanged.Add(fun change ->
                let compact = change.NewSize.Width < 680.
                if compact <> stacked then
                    stacked <- compact
                    page.ColumnDefinitions <- ColumnDefinitions(if compact then "*" else "*,360")
                    page.RowDefinitions <- RowDefinitions(if compact then "2*,3*" else "*")
                    page.RowSpacing <- if compact then 8. else 0.
                    Grid.SetColumn(tools, if compact then 0 else 1)
                    Grid.SetRow(tools, if compact then 1 else 0))
            DragDrop.SetAllowDrop(page, true)
            DragDrop.AddDragOverHandler(
                page,
                EventHandler<DragEventArgs>(fun _ e ->
                    let hasFiles = (device () |> Option.exists (fun d -> d.HasFiles)) && e.DataTransfer.Contains DataFormat.File
                    e.DragEffects <- (if hasFiles then DragDropEffects.Copy else DragDropEffects.None)
                    device () |> Option.iter (fun d -> d.DropHint <- hasFiles))
            )
            DragDrop.AddDragLeaveHandler(page, EventHandler<DragEventArgs>(fun _ _ -> device () |> Option.iter (fun d -> d.DropHint <- false)))
            DragDrop.AddDropHandler(
                page,
                EventHandler<DragEventArgs>(fun _ e ->
                    match device () with
                    | Some d when d.HasFiles ->
                        d.DropHint <- false
                        let paths = droppedPaths e
                        if not paths.IsEmpty then d.SendDropped paths |> ignore
                    | _ -> ())
            )

        // The chat follows new messages.
        match this.FindControl<ScrollViewer>("ChatScroll") with
        | null -> ()
        | scroll -> scroll.ScrollChanged.Add(fun e -> if e.ExtentDelta.Y > 0.0 then scroll.ScrollToEnd())

        // Enter sends, Shift+Enter is a new line.
        match this.FindControl<TextBox>("DraftBox") with
        | null -> ()
        | box ->
            box.AddHandler(
                InputElement.KeyDownEvent,
                EventHandler<KeyEventArgs>(fun _ e ->
                    if e.Key = Key.Enter && e.KeyModifiers = KeyModifiers.None then
                        e.Handled <- true
                        device () |> Option.iter (fun d -> d.SendCommand.Execute null)
                    elif e.Key = Key.Enter && e.KeyModifiers = KeyModifiers.Shift then
                        e.Handled <- true
                        let caret = box.CaretIndex
                        let text = match box.Text with null -> "" | t -> t
                        box.Text <- text.Insert(caret, Environment.NewLine)
                        box.CaretIndex <- caret + Environment.NewLine.Length),
                Interactivity.RoutingStrategies.Tunnel
            )

    override _.OnAttachedToVisualTree(e) =
        base.OnAttachedToVisualTree e
        connect ()

    override _.OnDetachedFromVisualTree(e) =
        clipboardCleanup.Stop()
        clipboardAdapter <- None
        base.OnDetachedFromVisualTree e

    override _.OnDataContextChanged(e) =
        base.OnDataContextChanged e
        connect ()
