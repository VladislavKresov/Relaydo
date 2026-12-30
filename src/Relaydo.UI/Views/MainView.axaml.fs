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
type internal TopLevelServices(top: TopLevel, notifications: WindowNotificationManager, documents: DockPanel) =
    let report message = notifications.Show(Notification("Relaydo", message, NotificationType.Error))
    static let localPaths (items: IStorageItem seq) =
        items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    interface IUiServices with
        member _.PickFilesAsync(title) =
            task {
                let! files = top.StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title = title, AllowMultiple = true))
                if OperatingSystem.IsAndroid() then
                    return! MobileDocuments.pick (files |> Seq.cast<IStorageItem> |> List.ofSeq) false report
                else return localPaths (files |> Seq.cast<IStorageItem>)
            }

        member _.PickFolderAsync(title, share) =
            task {
                let! folders = top.StorageProvider.OpenFolderPickerAsync(FolderPickerOpenOptions(Title = title, AllowMultiple = false))
                if OperatingSystem.IsAndroid() then
                    let! paths = MobileDocuments.pick (folders |> Seq.cast<IStorageItem> |> List.ofSeq) share report
                    return List.tryHead paths
                else return localPaths (folders |> Seq.cast<IStorageItem>) |> List.tryHead
            }

        member _.Reveal(path) =
            if Directory.Exists path then
                if OperatingSystem.IsAndroid() then
                    try MobileDocuments.browse top documents path with ex -> report ex.Message
                else top.Launcher.LaunchDirectoryInfoAsync(DirectoryInfo path) |> ignore

        member _.Notify(title, message) =
            notifications.Show(Notification(title, message, NotificationType.Information, TimeSpan.FromSeconds 6.0))

type MainView() as this =
    inherit UserControl()

    let mutable keyboardSubscription: IDisposable option = None
    let mutable backSubscription: IDisposable option = None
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
                    let created = TopLevelServices(top, manager, this.FindControl<DockPanel>("DocumentPanel") |> nonNull)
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

    let panel = this.FindControl<Border>("ExtensionPanel") |> nonNull
    let shellView = this.FindControl<DockPanel>("Shell") |> nonNull
    let closeExtension () =
        panel.Child <- null
        panel.IsVisible <- false
        shellView.IsVisible <- true

    let setupPhone (page: Grid) (tools: ScrollViewer) =
        let pages = this.FindControl<TabControl>("Pages") |> nonNull
        let header = this.FindControl<Grid>("PhoneHeader") |> nonNull
        let title = this.FindControl<TextBlock>("PhoneTitle") |> nonNull
        let logo = this.FindControl<Border>("PhoneLogo") |> nonNull
        let back = this.FindControl<Button>("PhoneBack") |> nonNull
        let menu = this.FindControl<Button>("PhoneMenu") |> nonNull
        let home = this.FindControl<Border>("ThisDevice") |> nonNull
        let reconnect = this.FindControl<Button>("Reconnect") |> nonNull
        reconnect.Content <- "Обновить"
        home.SetValue(Primitives.TemplatedControl.ForegroundProperty, Media.Brushes.White) |> ignore
        let shell = this.FindControl<DockPanel>("Shell") |> nonNull
        shell.Classes.Add "phone"
        shell.Background <- Media.SolidColorBrush(Media.Color.Parse "#0D5475B8")
        header.IsVisible <- true
        pages.Classes.Add "phone"
        match Relaydo.Core.AppRuntime.Current with
        | NonNull runtime -> pages.Items.Add(AndroidUpdatePage.create runtime) |> ignore
        | _ -> ()
        let navigation = this.FindControl<WrapPanel>("PhoneNavigation") |> nonNull
        let navigate index =
            navigation.IsVisible <- false
            pages.SelectedIndex <- index
        back.Click.Add(fun _ -> navigate 0)
        menu.Click.Add(fun _ ->
            navigation.Children.Clear()
            if not navigation.IsVisible then
                for index in 0 .. pages.Items.Count - 1 do
                    let tab = nonNull pages.Items[index] :?> TabItem
                    if tab.IsVisible && index <> pages.SelectedIndex then
                        let item = Button(Content = tab.Header)
                        item.Click.Add(fun _ -> navigate index)
                        navigation.Children.Add item
            navigation.IsVisible <- not navigation.IsVisible)

        // Reuse the same action forms, permissions and chat as the desktop.
        let cards = this.FindControl<StackPanel>("ToolCards") |> nonNull
        let actions = this.FindControl<Border>("ActionCard") |> nonNull
        let clipboard = this.FindControl<Border>("ClipboardCard") |> nonNull
        let chat = this.FindControl<DockPanel>("ChatPane") |> nonNull
        cards.Children.Remove actions |> ignore
        cards.Children.Remove clipboard |> ignore
        page.Children.Remove chat |> ignore
        page.Children.Remove tools |> ignore
        let tabs = TabControl(Padding = Thickness 0.)
        let actionTab = TabItem(Header = "Команды", Content = ScrollViewer(Content = actions))
        let chatTab = TabItem(Header = "Чат", Content = chat)
        tabs.Items.Add actionTab |> ignore
        tabs.Items.Add chatTab |> ignore
        let clipboardTab = TabItem(Header = "Буфер", Content = ScrollViewer(Content = clipboard))
        tabs.Items.Add clipboardTab |> ignore
        tabs.Items.Add(TabItem(Header = "Ещё", Content = tools)) |> ignore
        page.ColumnDefinitions <- ColumnDefinitions("*")
        page.Children.Insert(0, tabs)
        let updateHeader () =
            let index = pages.SelectedIndex
            if index >= 0 then
                logo.IsVisible <- (index = 0)
                back.IsVisible <- index <> 0
                title.Text <- if index = 0 then "Relaydo" else string ((nonNull pages.Items[index] :?> TabItem).Header)
        pages.SelectionChanged.Add(fun e -> if obj.ReferenceEquals(e.Source, pages) then updateHeader ())
        (nonNull pages.Items[1] :?> TabItem).PropertyChanged.Add(fun e ->
            if e.Property = Primitives.HeaderedContentControl.HeaderProperty && pages.SelectedIndex = 1 then updateHeader ())
        page.DataContextChanged.Add(fun _ ->
            match page.DataContext with
            | :? DeviceViewModel as selected ->
                chatTab.IsVisible <- selected.HasChat
                clipboardTab.IsVisible <- selected.HasClipboard
                tabs.SelectedIndex <- 0
                title.Text <- selected.Name
            | _ -> ())
        updateHeader ()

    let droppedPaths (e: DragEventArgs) =
        match e.DataTransfer.TryGetFiles() with
        | null -> []
        | items -> items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    do
        let button name = this.FindControl<Button>(name) |> nonNull
        let editor = this.FindControl<StackPanel>("NameEditor") |> nonNull
        let name = this.FindControl<TextBox>("NewDeviceName") |> nonNull
        let rename = button "RenameDevice"
        let toggle visible =
            editor.IsVisible <- visible
            rename.Content <- if visible then "Отмена" else "Изменить имя"
        let save value =
            viewModel () |> Option.iter (fun vm -> if vm.RenameDevice value then toggle false)
        rename.Click.Add(fun _ ->
            toggle (not editor.IsVisible)
            if editor.IsVisible then
                viewModel () |> Option.iter (fun vm -> name.Text <- vm.DeviceName)
                name.Focus() |> ignore
                name.SelectAll())
        (button "SaveDeviceName").Click.Add(fun _ -> save (name.Text |> Option.ofObj |> Option.defaultValue ""))
        (button "ResetDeviceName").Click.Add(fun _ -> save "")
        (button "Star").Click.Add(fun _ ->
            match TopLevel.GetTopLevel this with
            | NonNull top -> top.Launcher.LaunchUriAsync(Uri "https://github.com/VladislavKresov/Relaydo") |> ignore
            | _ -> ())
        clipboardCleanup.Tick.Add(fun _ -> clipboardAdapter |> Option.iter (fun adapter -> adapter.PruneAsync() |> ignore))

        this.AddHandler(Button.ClickEvent, EventHandler<Interactivity.RoutedEventArgs>(fun _ args ->
            match args.Source, device () with
            | (:? Button as button), Some peer when button.Classes.Contains "askAccess" ->
                panel.Child <- AccessPage.create peer closeExtension
                panel.IsVisible <- true
                shellView.IsVisible <- false
                args.Handled <- true
            | (:? Button as button), Some peer when button.Classes.Contains "controlSettings" ->
                peer.RemoteDesktop |> Option.iter (fun s -> s.OpenControlSettings |> Option.ofObj |> Option.iter _.Invoke())
                args.Handled <- true
            | (:? Button as button), Some peer when button.Classes.Contains "viewScreen" ->
                peer.RemoteDesktop |> Option.iter (fun service ->
                    panel.Child <- RemoteDesktopPage.create service peer (button.Classes.Contains "controlScreen") closeExtension
                    panel.IsVisible <- true
                    shellView.IsVisible <- false)
                args.Handled <- true
            | (:? Button as button), peer when button.Classes.Contains "openApp" || button.Classes.Contains "openPrivate" ->
                match button.DataContext with
                | :? RemoteActionViewModel as action when action.HasLayout ->
                    let title = if action.IsHost then "Этот компьютер" else peer |> Option.map _.Name |> Option.defaultValue ""
                    let app = if button.Classes.Contains "openPrivate" then action.PrivateCopy() else action
                    panel.Child <- ExtensionPage.create title app closeExtension
                    panel.IsVisible <- true
                    shellView.IsVisible <- false
                    args.Handled <- true
                | _ -> ()
            | _ -> ()))
        this.KeyDown.Add(fun e ->
            if e.Key = Key.Escape && panel.IsVisible then
                closeExtension ()
                e.Handled <- true)

        // Drag and drop files onto a device page sends them.
        match this.FindControl<Grid>("DevicePage") with
        | null -> ()
        | page ->
            let tools = this.FindControl<ScrollViewer>("DeviceTools") |> nonNull
            let mutable stacked = false
            page.DataContextChanged.Add(fun _ ->
                if panel.IsVisible then closeExtension ()
                match page.DataContext with
                | :? DeviceViewModel as selected when selected.IsOnline -> selected.RefreshActionsCommand.Execute null
                | _ -> ())
            if OperatingSystem.IsAndroid() then setupPhone page tools
            page.SizeChanged.Add(fun change ->
                let compact = not (OperatingSystem.IsAndroid()) && change.NewSize.Width < 680.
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
        if OperatingSystem.IsAndroid() then
            let top = TopLevel.GetTopLevel this |> nonNull
            let navigation = this.FindControl<WrapPanel>("PhoneNavigation") |> nonNull
            let documents = this.FindControl<DockPanel>("DocumentPanel") |> nonNull
            match top.InputPane with
            | null -> ()
            | pane ->
                let adjust (rect: Rect) =
                    let inset = if rect.Height <= 0. then 0. else min rect.Height (max 0. (top.ClientSize.Height - rect.Y))
                    this.Margin <- Thickness(0., 0., 0., inset)
                keyboardSubscription <- Some(pane.StateChanged.Subscribe(fun args -> adjust args.EndRect))
                adjust pane.OccludedRect
            backSubscription <- Some(top.BackRequested.Subscribe(fun args ->
                match viewModel () with
                | _ when panel.IsVisible ->
                    closeExtension ()
                    args.Handled <- true
                | _ when documents.IsVisible ->
                    documents.IsVisible <- false
                    args.Handled <- true
                | _ when navigation.IsVisible ->
                    navigation.IsVisible <- false
                    args.Handled <- true
                | Some vm when vm.SelectedTab > 0 ->
                    vm.SelectedTab <- 0
                    args.Handled <- true
                | _ -> ()))

    override _.OnDetachedFromVisualTree(e) =
        clipboardCleanup.Stop()
        clipboardAdapter <- None
        keyboardSubscription |> Option.iter (fun subscription -> subscription.Dispose())
        keyboardSubscription <- None
        backSubscription |> Option.iter (fun subscription -> subscription.Dispose())
        backSubscription <- None
        base.OnDetachedFromVisualTree e

    override _.OnDataContextChanged(e) =
        base.OnDataContextChanged e
        connect ()
