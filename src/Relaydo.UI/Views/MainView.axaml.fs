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
open Relaydo
open Relaydo.Platform
open Relaydo.ViewModels

/// Pickers, launcher and notifications of the window the view lives in.
type internal TopLevelServices(top: TopLevel, notifications: WindowNotificationManager, documents: DockPanel) =
    let report message = notifications.Show(Notification("Relaydo", message, NotificationType.Error))
    static let localPaths (items: IStorageItem seq) =
        items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    interface IUiServices with
        member _.IsActive =
            match top with
            | :? Window as window -> window.IsActive
            | _ -> BackgroundMode.Visible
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
    let mutable openedSubscription: IDisposable option = None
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
                |> Option.defaultWith (fun () -> invalidOp (Locale.Text("Системный буфер обмена недоступен","The system clipboard is unavailable")))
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

    let button name = this.FindControl<Button>(name) |> nonNull
    let label name = this.FindControl<TextBlock>(name) |> nonNull
    let border name = this.FindControl<Border>(name) |> nonNull
    let image name = this.FindControl<Image>(name) |> nonNull
    let pages = this.FindControl<TabControl>("Pages") |> nonNull
    let tab index = nonNull pages.Items[index] :?> TabItem
    let header = this.FindControl<Grid>("Header") |> nonNull
    let mobile = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
    let mutable narrow = mobile
    let mutable typing = false
    let mutable localeSubscription: IDisposable option = None
    let stack name = this.FindControl<StackPanel>(name) |> nonNull
    let subnav = this.FindControl<Grid>("Subnav") |> nonNull
    let mutable showBuiltIn = false
    let navigation =
        [ for i in [0;2;5;4;6] do
              yield i, button $"Nav{i}"
              yield i, button $"Foot{i}" ]

    // Keep the existing page indices stable for the view models. Detail pages
    // and optional plugins never insert or reorder the primary destinations.
    let section index =
        match index with
        | 1 -> 0
        | 3 -> 2
        | _ -> index

    let workspace = this.FindControl<Grid>("Workspace") |> nonNull
    let devicePage = this.FindControl<Grid>("DevicePage") |> nonNull
    let chat = this.FindControl<DockPanel>("ChatPane") |> nonNull
    let toolPages =
        [ for key, name in ["Actions","DeviceTools"; "Files","FileTools"; "Clipboard","ClipTools"; "Access","AccessTools"] ->
              key, (this.FindControl<ScrollViewer>(name) |> nonNull) ]
    let mutable activeTool = "Actions"
    let mutable split = false

    let arrangeDevice () =
        let width = devicePage.Bounds.Width
        devicePage.Classes.Set("compactTools", width < 610.)
        match device () with
        | None -> ()
        | Some peer ->
            let wide = peer.HasChat && width >= 760.
            if split <> wide then
                split <- wide
                workspace.ColumnDefinitions <- ColumnDefinitions(if wide then "*,1.1*" else "*")
                Grid.SetColumn(chat, if wide then 1 else 0)
            (button "ToolChat").IsVisible <- peer.HasChat && not wide
            (button "ToolClipboard").IsVisible <- peer.HasClipboard
            (button "ToolFiles").IsVisible <- peer.HasFileSection
            if not (button ("Tool" + activeTool)).IsVisible then activeTool <- "Actions"
            for key, page in toolPages do page.IsVisible <- (key = activeTool)
            for key in ["Actions"; "Chat"; "Clipboard"; "Files"; "Access"] do
                (button ("Tool" + key)).Classes.Set("selected", (activeTool = key))
            chat.IsVisible <- peer.HasChat && (wide || activeTool = "Chat")
            let visible = chat.IsVisible && pages.SelectedIndex = 1 && shellView.IsVisible && shellView.IsEnabled
            viewModel () |> Option.iter (fun vm -> vm.SetChatVisible visible)

    let updateHeader () =
        let index = pages.SelectedIndex
        if index >= 0 && index < pages.Items.Count then
            let root = section index
            (image "SmallLogo").IsVisible <- narrow && index = 0
            (button "Back").IsVisible <- (index = 1)
            (button "Add").IsVisible <- (index = 0)
            (button "ReloadApps").IsVisible <- (index = 5)
            (label "Title").Text <-
                match index with
                | 0 when narrow -> "Relaydo"
                | 2 | 3 -> Locale.Text("Файлы","Files")
                | _ -> string (tab index).Header
            for i, link in navigation do link.Classes.Set("selected", (i = root))
            let vm = viewModel ()
            let files = root = 2 && (vm |> Option.exists (fun v -> v.HasSharedFolders && v.HasTransfers))
            let catalog = (stack "PackageTools").Children.Count > 0
            let plugins = index = 4 && catalog
            subnav.IsVisible <- files || plugins
            (border "FileGroup").IsVisible <- files
            (border "PluginGroup").IsVisible <- plugins
            for key, target in ["Activity",2; "Shares",3] do
                (button key).Classes.Set("selected", (index = target))
            (button "Catalog").Classes.Set("selected", not showBuiltIn)
            (button "BuiltIn").Classes.Set("selected", showBuiltIn)
            (stack "BuiltinTools").IsVisible <- showBuiltIn || not catalog
            (stack "PackageTools").IsVisible <- not showBuiltIn && catalog
            arrangeDevice ()

    let background = this.FindControl<ToggleSwitch>("KeepConnected") |> nonNull
    let mutable backgroundSubscription: IDisposable option = None
    let syncBackground () = background.IsChecked <- Nullable BackgroundMode.Enabled
    let themeButtons = ["system","ModeSystem"; "light","ModeLight"; "dark","ModeDark"]
    let refreshTheme () =
        for value, name in themeButtons do
            (button name).Classes.Set("selected",Locale.Theme = value)

    let resize width =
        narrow <- width < 840.
        shellView.Classes.Set("phone",narrow)
        shellView.Classes.Set("widePhone", narrow && width >= 600.)
        shellView.Classes.Set("mini",width < 360.)
        (border "Rail").IsVisible <- not narrow
        (border "BottomBar").IsVisible <- narrow && not typing
        (button "StarPhone").IsVisible <- narrow
        let small = width < 540.
        header.Margin <- if narrow then Thickness(14.,13.,14.,14.) else Thickness(30.,22.,30.,16.)
        subnav.Margin <- if narrow then Thickness(14.,0.,14.,12.) else Thickness(30.,0.,30.,16.)
        pages.Margin <- if narrow then Thickness(14.,0.,14.,10.) else Thickness(30.,0.,30.,18.)
        (label "Title").FontSize <- if narrow then 22. else 28.
        (label "IdentityName").FontSize <- if small then 21. else 25.
        for key in ["QuickLabel";"ReconnectLabel";"AddLabel"] do (label key).IsVisible <- not small
        // A mobile activity may be arranged at 1 px before its first real layout.
        let space = max 0. (if narrow then width - 28. else width - 280.)
        let mesh = image "Mesh"
        let artWidth = min 440. (space * 0.54)
        mesh.Width <- artWidth
        mesh.Height <- max 1. (artWidth * 190. / 440.)
        mesh.Opacity <- if space < 370. then 0.55 else 1.
        let identity = this.FindControl<StackPanel>("Identity") |> nonNull
        identity.Margin <-
            if small then Thickness(16.,15.,max 12. (min (space - 220.) (artWidth * 0.72)),15.)
            else Thickness(23.,20.,min (space - 345.) (artWidth * 0.76),20.)
        updateHeader ()

    let pairLayer = border "PairLayer"
    let pairTabs = this.FindControl<TabControl>("PairTabs") |> nonNull
    let mutable onPaired: IDisposable option = None
    let showPair index =
        viewModel () |> Option.iter (fun vm ->
            if not pairLayer.IsVisible then
                vm.StatusMessage <- "")
        pairTabs.SelectedIndex <- index
        pairLayer.IsVisible <- true
        shellView.IsEnabled <- false
        (button "PairClose").Focus() |> ignore

    let hidePair () =
        pairLayer.IsVisible <- false
        shellView.IsEnabled <- true
        viewModel () |> Option.iter (fun vm -> if vm.IsOfferOpen then vm.CancelOfferCommand.Execute null)
        (button "Add").Focus() |> ignore

    let search = this.FindControl<TextBox>("PluginSearch") |> nonNull
    let filterPlugins () =
        viewModel () |> Option.iter (fun vm ->
            let query = (search.Text |> Option.ofObj |> Option.defaultValue "").Trim()
            let matches (text: string) = text.Contains(query, StringComparison.OrdinalIgnoreCase)
            let results = vm.PluginItems |> Seq.filter (fun p -> matches p.Name || matches p.Description || matches p.Id) |> Seq.toArray
            (this.FindControl<ItemsControl>("BuiltinList") |> nonNull).ItemsSource <- results
            (label "PluginEmpty").IsVisible <- results.Length = 0)

    let refreshNames () =
        viewModel () |> Option.iter (fun vm ->
            (label "SystemName").IsVisible <- vm.DeviceName <> vm.TechnicalName && vm.TechnicalName <> "")

    let refreshLanguage () =
        updateHeader ()
        filterPlugins ()
        refreshNames ()

    let droppedPaths (e: DragEventArgs) =
        match e.DataTransfer.TryGetFiles() with
        | null -> []
        | items -> items |> Seq.choose (fun i -> i.TryGetLocalPath() |> Option.ofObj) |> List.ofSeq

    do
        let navigate index =
            match index, viewModel () with
            | 2, Some vm when not vm.HasTransfers -> pages.SelectedIndex <- 3
            | _ -> pages.SelectedIndex <- index
        let home () = (this.FindControl<ScrollViewer>("HomeScroll") |> nonNull).ScrollToHome()
        for index, link in navigation do
            link.Click.Add(fun _ ->
                navigate index
                if index = 0 then home ())
        (button "FindApps").Click.Add(fun _ -> navigate 0; home ())
        (button "ManageApps").Click.Add(fun _ -> navigate 4)
        for key, index in ["Activity",2; "Shares",3] do
            (button key).Click.Add(fun _ -> navigate index)
        for name, builtIn in ["Catalog",false; "BuiltIn",true] do
            (button name).Click.Add(fun _ ->
                showBuiltIn <- builtIn
                (this.FindControl<ScrollViewer>("PluginScroll") |> nonNull).ScrollToHome()
                updateHeader ())
        for key in ["Actions";"Chat";"Clipboard";"Files";"Access"] do
            (button ("Tool" + key)).Click.Add(fun _ ->
                activeTool <- key
                arrangeDevice ())
        shellView.PropertyChanged.Add(fun change ->
            if change.Property = Visual.IsVisibleProperty || change.Property = InputElement.IsEnabledProperty then arrangeDevice ())
        background.Click.Add(fun _ -> BackgroundMode.Request(background.IsChecked.GetValueOrDefault()))
        match Relaydo.Core.AppRuntime.Current with
        | NonNull runtime when OperatingSystem.IsAndroid() ->
            (this.FindControl<StackPanel>("PhoneTools") |> nonNull).Children.Add(AndroidUpdatePage.create runtime)
            (border "PhoneToolsSection").IsVisible <- true
        | _ -> ()
        for i in 0 .. pages.Items.Count - 1 do
            (tab i).PropertyChanged.Add(fun e ->
                if e.Property = Primitives.HeaderedContentControl.HeaderProperty && pages.SelectedIndex = i then updateHeader ())
        pages.SelectionChanged.Add(fun e -> if obj.ReferenceEquals(e.Source, pages) then updateHeader ())
        (button "ChooseRecipient").Click.Add(fun _ ->
            navigate 0
            (this.FindControl<ScrollViewer>("HomeScroll") |> nonNull).ScrollToHome()
            if viewModel () |> Option.exists (fun vm -> not vm.HasPaired) then showPair 0)
        (button "Back").Click.Add(fun _ -> pages.SelectedIndex <- 0)
        (button "Dismiss").Click.Add(fun _ -> viewModel () |> Option.iter (fun vm -> vm.StatusMessage <- ""))
        (button "Add").Click.Add(fun _ -> showPair 0)
        (button "QuickCode").Click.Add(fun _ ->
            showPair 0
            viewModel () |> Option.iter (fun vm -> if not vm.IsOfferOpen then vm.ShowCodeCommand.Execute null))
        (button "EnterCode").Click.Add(fun _ -> showPair 1)
        (button "PasteLink").Click.Add(fun _ -> showPair 2)
        (button "PairClose").Click.Add(fun _ -> hidePair ())
        let selectTheme value =
            Locale.SetTheme value
            refreshTheme ()
        for value, name in themeButtons do
            (button name).Click.Add(fun _ -> selectTheme value)
        this.ActualThemeVariantChanged.Add(fun _ -> refreshTheme ())
        let languages = [|"system";"ru";"en"|]
        let picker = this.FindControl<ComboBox>("LanguagePicker") |> nonNull
        picker.SelectedIndex <- Array.findIndex ((=) Locale.LanguageMode) languages
        picker.SelectionChanged.Add(fun _ ->
            if picker.SelectedIndex >= 0 then Locale.SetLanguage languages[picker.SelectedIndex])
        search.TextChanged.Add(fun _ -> filterPlugins ())
        this.DataContextChanged.Add(fun _ -> refreshLanguage ())
        this.SizeChanged.Add(fun change -> resize change.NewSize.Width)
        refreshTheme ()
        resize (if mobile then 390. else 1140.)

        let editor = border "NameEditor"
        let name = this.FindControl<TextBox>("NewDeviceName") |> nonNull
        let save value =
            viewModel () |> Option.iter (fun vm ->
                if vm.RenameDevice value then
                    editor.IsVisible <- false
                    refreshNames ())
        (button "RenameDevice").Click.Add(fun _ ->
            editor.IsVisible <- not editor.IsVisible
            if editor.IsVisible then
                viewModel () |> Option.iter (fun vm -> name.Text <- vm.DeviceName)
                name.Focus() |> ignore
                name.SelectAll())
        (button "SaveDeviceName").Click.Add(fun _ -> save (name.Text |> Option.ofObj |> Option.defaultValue ""))
        (button "ResetDeviceName").Click.Add(fun _ -> save "")
        (button "CancelRename").Click.Add(fun _ -> editor.IsVisible <- false)
        for key in ["Star";"StarPhone"] do
            (button key).Click.Add(fun _ ->
                match TopLevel.GetTopLevel this with
                | NonNull top -> top.Launcher.LaunchUriAsync(Uri "https://github.com/VladislavKresov/Relaydo") |> ignore
                | _ -> ())
        clipboardCleanup.Tick.Add(fun _ -> clipboardAdapter |> Option.iter (fun adapter -> adapter.PruneAsync() |> ignore))

        this.AddHandler(Button.ClickEvent, EventHandler<Interactivity.RoutedEventArgs>(fun _ args ->
            match args.Source, device () with
            | (:? Button as target), _ when target.Classes.Contains "openHost" ->
                activeTool <- "Actions"
                arrangeDevice ()
            | (:? Button as target), _ when target.Classes.Contains "choosePeer" ->
                // Leave Click unhandled so Avalonia executes ChooseCommand and fills the address.
                showPair 1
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
                    let host =
                        if pages.SelectedIndex = 5 then viewModel () |> Option.bind (fun vm -> vm.Apps.TryGetHost action)
                        else peer |> Option.map _.Name
                    match host with
                    | Some title ->
                        let app = if button.Classes.Contains "openPrivate" then action.PrivateCopy() else action
                        panel.Child <- ExtensionPage.create title app closeExtension
                        panel.IsVisible <- true
                        shellView.IsVisible <- false
                    | None -> viewModel () |> Option.iter (fun vm -> vm.Apps.Sync(true))
                    args.Handled <- true
                | _ -> ()
            | _ -> ()))
        this.KeyDown.Add(fun e ->
            if e.Key = Key.Escape && pairLayer.IsVisible then
                hidePair ()
                e.Handled <- true
            elif e.Key = Key.Escape && panel.IsVisible then
                if not (RemoteDesktopPage.tryBack panel.Child) then closeExtension ()
                e.Handled <- true)

        // Drag and drop files onto a device page sends them.
        match this.FindControl<Grid>("DevicePage") with
        | null -> ()
        | page ->
            page.DataContextChanged.Add(fun _ ->
                if panel.IsVisible && pages.SelectedIndex <> 5 then closeExtension ()
                activeTool <- "Actions"
                for _, tool in toolPages do tool.ScrollToHome()
                arrangeDevice ())
            page.SizeChanged.Add(fun _ -> arrangeDevice ())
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
        refreshLanguage ()
        syncBackground ()
        backgroundSubscription <- Some(BackgroundMode.Changed.Subscribe syncBackground)
        match Relaydo.Core.AppRuntime.Current with
        | null -> ()
        | runtime ->
            openedSubscription <- Some(runtime.Notifications.Opened.Subscribe(fun (kind, deviceId) ->
                Dispatcher.UIThread.Post(fun () ->
                    // Keep active plug-ins and permission dialogs intact.
                    if shellView.IsVisible && shellView.IsEnabled then
                        match kind, viewModel () with
                        | Core.NotificationKind.Message, Some vm when runtime.Peers.TryFind(deviceId).IsSome ->
                            vm.OpenDevice deviceId
                            activeTool <- "Chat"
                            arrangeDevice ()
                        | Core.NotificationKind.Pairing, Some vm ->
                            vm.SelectedTab <- 0
                            (this.FindControl<ScrollViewer>("HomeScroll") |> nonNull).ScrollToHome()
                        | _ -> ())))
        localeSubscription <- Some(Locale.Changed.Subscribe refreshLanguage)
        onPaired <- viewModel () |> Option.map (fun vm ->
            vm.PairedDevices.CollectionChanged.Subscribe(fun change ->
                if pairLayer.IsVisible && change.Action = Collections.Specialized.NotifyCollectionChangedAction.Add then
                    hidePair ()))
        connect ()
        if OperatingSystem.IsAndroid() then
            let top = TopLevel.GetTopLevel this |> nonNull
            let documents = this.FindControl<DockPanel>("DocumentPanel") |> nonNull
            match top.InputPane with
            | null -> ()
            | pane ->
                let adjust (rect: Rect) =
                    let inset = if rect.Height <= 0. then 0. else min rect.Height (max 0. (top.ClientSize.Height - rect.Y))
                    typing <- inset > 0.
                    (border "BottomBar").IsVisible <- narrow && not typing
                    this.Margin <- Thickness(0., 0., 0., inset)
                keyboardSubscription <- Some(pane.StateChanged.Subscribe(fun args -> adjust args.EndRect))
                adjust pane.OccludedRect
            backSubscription <- Some(top.BackRequested.Subscribe(fun args ->
                match viewModel () with
                | _ when panel.IsVisible ->
                    if not (RemoteDesktopPage.tryBack panel.Child) then closeExtension ()
                    args.Handled <- true
                | _ when documents.IsVisible ->
                    documents.IsVisible <- false
                    args.Handled <- true
                | _ when pairLayer.IsVisible ->
                    hidePair ()
                    args.Handled <- true
                | Some vm when vm.SelectedTab > 0 ->
                    vm.SelectedTab <- 0
                    args.Handled <- true
                | _ -> ()))

    override _.OnDetachedFromVisualTree(e) =
        clipboardCleanup.Stop()
        clipboardAdapter <- None
        openedSubscription |> Option.iter _.Dispose()
        openedSubscription <- None
        backgroundSubscription |> Option.iter _.Dispose()
        backgroundSubscription <- None
        keyboardSubscription |> Option.iter (fun subscription -> subscription.Dispose())
        keyboardSubscription <- None
        backSubscription |> Option.iter (fun subscription -> subscription.Dispose())
        backSubscription <- None
        localeSubscription |> Option.iter _.Dispose()
        localeSubscription <- None
        onPaired |> Option.iter _.Dispose()
        onPaired <- None
        base.OnDetachedFromVisualTree e

    override _.OnDataContextChanged(e) =
        base.OnDataContextChanged e
        connect ()
