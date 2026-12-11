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

    let clipboard () =
        top.Clipboard |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Системный буфер обмена недоступен")

    interface ITextClipboard with
        member _.ReadTextAsync() =
            Dispatcher.UIThread.InvokeAsync<string option>(Func<Task<string option>>(fun () ->
                task {
                    let! text = (clipboard ()).TryGetTextAsync()
                    return Option.ofObj text
                }))

        member _.WriteTextAsync(text) =
            Dispatcher.UIThread.InvokeAsync(Func<Task>(fun () -> (clipboard ()).SetTextAsync(text)))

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
            vm.AttachClipboard current
        | _ -> ()

    let droppedPaths (e: DragEventArgs) =
        match e.DataTransfer.TryGetFiles() with
        | null -> []
        | items -> items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    do
        // Drag and drop files onto a device page sends them.
        match this.FindControl<Grid>("DevicePage") with
        | null -> ()
        | page ->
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

    override _.OnDataContextChanged(e) =
        base.OnDataContextChanged e
        connect ()
