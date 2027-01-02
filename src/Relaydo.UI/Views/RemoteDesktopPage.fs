namespace Relaydo.Views

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.Layout
open Avalonia.Input
open Avalonia.Media
open Avalonia.Media.Imaging
open Relaydo
open Relaydo.Core
open Relaydo.ViewModels
open SkiaSharp

module internal RemoteDesktopPage =
    let private tr ru en = Locale.Text(ru, en)
    let private label (control: Control) (caption: string) =
        AutomationProperties.SetName(control, caption)
        ToolTip.SetTip(control, caption)

    type private Viewer() =
        inherit Grid()
        member val Back: unit -> bool = (fun () -> false) with get, set

    let tryBack (content: Control | null) =
        match content with
        | :? Viewer as viewer -> viewer.Back()
        | _ -> false

    // Keep an explicit restore action so both detach and a failed stream
    // restore the window or system bars even after the visual tree is gone.
    let private enterFullScreen (page: Grid) leave =
        match TopLevel.GetTopLevel page with
        | :? Window as window ->
            let previous = window.WindowState
            window.WindowState <- WindowState.FullScreen
            let changed = window.PropertyChanged.Subscribe(fun e ->
                if e.Property = Window.WindowStateProperty && window.WindowState <> WindowState.FullScreen then leave ())
            fun () ->
                changed.Dispose()
                if window.WindowState = WindowState.FullScreen then window.WindowState <- previous
        | NonNull top ->
            match top.InsetsManager with
            | NonNull bars ->
                let previous = bars.IsSystemBarVisible
                bars.IsSystemBarVisible <- Nullable false
                fun () -> bars.IsSystemBarVisible <- previous
            | _ -> ignore
        | _ -> ignore

    let private iconButton (path: string) caption =
        let icon = PathIcon(Width = 20., Height = 18., Data = StreamGeometry.Parse path)
        let button = Button(Content = icon, MinHeight = 42., MinWidth = 42., Padding = Thickness(8.,5.))
        label button caption
        button

    let private decode (bytes: byte[]) =
        // Inspect the encoded dimensions before allocating the full bitmap.
        use data = SKData.CreateCopy bytes
        use codec = SKCodec.Create data
        if isNull codec || codec.EncodedFormat <> SKEncodedImageFormat.Jpeg ||
           codec.Info.Width > 1920 || codec.Info.Height > 1920 || codec.Info.Width * codec.Info.Height > 1920*1080 ||
           codec.Info.Width <= 0 || codec.Info.Height <= 0 then
            invalidOp (tr "Получен некорректный кадр" "Invalid video frame")
        use input = new MemoryStream(bytes, false)
        new Bitmap(input)

    let private frameBitmap (frame: DesktopFrame) =
        if not frame.Video then decode frame.Bytes
        else
            let pinned = Runtime.InteropServices.GCHandle.Alloc(frame.Bytes, Runtime.InteropServices.GCHandleType.Pinned)
            try
                new Bitmap(Platform.PixelFormat.Bgra8888, Platform.AlphaFormat.Opaque,
                           pinned.AddrOfPinnedObject(), PixelSize(frame.Width,frame.Height), Vector(96.,96.), frame.Width*4)
            finally pinned.Free()

    let create (service: RemoteDesktopService) (peer: DeviceViewModel) control (close: unit -> unit) =
        let options = DesktopOptions(enum<DesktopQuality> peer.Quality, peer.CanListen && peer.Listen)
        let margin = Thickness(14.,10.)
        let page = Viewer(RowDefinitions = RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 8., Margin = margin)
        let header = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto,Auto,Auto"), RowDefinitions = RowDefinitions("Auto,Auto"),
                          ColumnSpacing = 8.)
        let titles = StackPanel(VerticalAlignment = VerticalAlignment.Center, Spacing = 2.)
        let deviceTitle = TextBlock(Text = peer.Name, FontSize = 18., FontWeight = FontWeight.SemiBold,
                                    TextTrimming = TextTrimming.CharacterEllipsis)
        titles.Children.Add deviceTitle
        let titleUpdates = peer.PropertyChanged.Subscribe(fun e ->
            if e.PropertyName = nameof peer.Name then deviceTitle.Text <- peer.Name)
        let phone = peer.IsPhoneHost
        let subtitle =
            if not control then tr "Только просмотр" "View only"
            elif OperatingSystem.IsAndroid() then tr "Два пальца для масштаба и перемещения" "Pinch to zoom or pan"
            else tr "Ctrl + колесо для масштаба" "Ctrl + wheel to zoom"
        let hint = TextBlock(Text = subtitle, FontSize = 12., TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                             TextTrimming = TextTrimming.CharacterEllipsis)
        hint.Classes.Add "muted"
        titles.Children.Add hint
        let media = StackPanel(Orientation = Orientation.Horizontal, Spacing = 7., VerticalAlignment = VerticalAlignment.Center)
        let modes = [| tr "Авто" "Auto"; "Full HD"; "HD"; tr "Экономия" "Data saver" |]
        let quality = ComboBox(ItemsSource = modes, SelectedIndex = peer.Quality, MinHeight = 40., Width = 136.,
                               IsVisible = service.Adaptive peer.DeviceId)
        quality.SelectionChanged.Add(fun _ ->
            if quality.SelectedIndex >= 0 then
                peer.Quality <- quality.SelectedIndex
                options.Quality <- enum<DesktopQuality> peer.Quality)
        label quality (tr "Качество изображения" "Video quality")
        let soundOn = tr "Звук вкл." "Audio on"
        let sound = Button(Content = soundOn, IsVisible = options.Audio, MinHeight = 40.)
        sound.Click.Add(fun _ ->
            options.Muted <- not options.Muted
            sound.Content <- if options.Muted then tr "Без звука" "Muted" else soundOn)
        ToolTip.SetTip(sound, tr "Включить или выключить звук" "Mute or unmute audio")
        media.Children.Add quality
        media.Children.Add sound
        media.IsVisible <- false
        let fullScreen = iconButton "M2 2H10V4H4V10H2ZM14 2H22V10H20V4H14ZM2 14H4V20H10V22H2ZM20 14H22V22H14V20H20Z"
                                    (tr "Во весь экран · Ctrl + Alt + F11" "Full screen · Ctrl + Alt + F11")
        fullScreen.IsVisible <- false
        Grid.SetColumn(fullScreen,2)
        header.Children.Add fullScreen
        let leave = Button(Content = tr "Отмена" "Cancel", MinHeight = 42.)
        leave.Classes.Add "danger"
        leave.Click.Add(fun _ -> close ())
        Grid.SetColumn(leave, 3)
        header.Children.Add titles
        header.Children.Add media
        header.Children.Add leave
        page.Children.Add header

        let canvas = Grid(Background = SolidColorBrush(Color.Parse "#0D1016"))
        let viewport = DesktopViewport()
        let pan = Canvas(ClipToBounds = true)
        let image = Image(Stretch = Stretch.Fill,IsHitTestVisible = false)
        let surface = Border(Background = Brushes.Transparent)
        pan.Children.Add image
        let notice = StackPanel(Spacing = 14., Margin = Thickness 18., VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 390.)
        let progress = ProgressBar(IsIndeterminate = true, Width = 148., Height = 4., HorizontalAlignment = HorizontalAlignment.Center)
        let waiting =
            if control then tr "Запрос управления отправлен" "Control requested"
            else tr "Запрос просмотра отправлен" "Viewing requested"
        let message = TextBlock(Text = waiting, TextWrapping = TextWrapping.Wrap,
                                TextAlignment = TextAlignment.Center, Foreground = Brushes.White, FontSize = 17., FontWeight = FontWeight.Medium)
        notice.Children.Add message
        notice.Children.Add progress
        canvas.Children.Add pan
        canvas.Children.Add surface
        canvas.Children.Add notice
        Grid.SetRow(canvas, 1)
        page.Children.Add canvas

        let tools = StackPanel(Spacing = 4., MaxWidth = 780., IsVisible = false)
        let drawer = ScrollViewer(Content = tools, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled)
        Grid.SetRow(drawer,2)
        page.Children.Add drawer
        let footer = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), RowDefinitions = RowDefinitions("Auto,Auto"), ColumnSpacing = 6.)
        let actions = StackPanel(Orientation = Orientation.Horizontal, Spacing = 5., VerticalAlignment = VerticalAlignment.Center)
        let button (caption: string) =
            let b = Button(Content = caption, MinHeight = 40., MinWidth = 40., Padding = Thickness(9.,5.),
                           HorizontalContentAlignment = HorizontalAlignment.Center)
            actions.Children.Add b
            b
        let keyboardButton () =
            let b = iconButton "M1 3H23V21H1ZM3 5V19H21V5ZM5 7H7V9H5ZM9 7H11V9H9ZM13 7H15V9H13ZM17 7H19V9H17ZM5 11H7V13H5ZM9 11H11V13H9ZM13 11H15V13H13ZM17 11H19V13H17ZM7 15H17V17H7Z"
                               (tr "Клавиатура и ввод текста" "Keyboard and text input")
            b.IsVisible <- false
            b.Click.Add(fun _ -> tools.IsVisible <- not tools.IsVisible)
            b
        let keyboard = keyboardButton ()
        actions.Children.Add keyboard
        let overlay = StackPanel(Orientation = Orientation.Horizontal, Spacing = 5., Margin = Thickness 6.,
                                 HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                                 Opacity = 0.65, IsVisible = false)
        let exit = iconButton "M8 2H10V10H2V8H8ZM14 2H16V8H22V10H14ZM2 14H10V22H8V16H2ZM14 14H22V16H16V22H14Z"
                              (tr "Выйти из полноэкранного режима · Ctrl + Alt + F11" "Exit full screen · Ctrl + Alt + F11")
        let overlayKeyboard = keyboardButton ()
        overlay.Children.Add overlayKeyboard
        overlay.Children.Add exit
        overlay.PointerEntered.Add(fun _ -> overlay.Opacity <- 1.)
        overlay.PointerExited.Add(fun _ -> overlay.Opacity <- 0.65)
        canvas.Children.Add overlay
        let status = TextBlock(Text = peer.StatusText, VerticalAlignment = VerticalAlignment.Center,
                               FontSize = 12., TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap)
        status.Classes.Add "muted"
        let minus = button "−"
        let zoom = button "100%"
        let plus = button "+"
        let actual = button "1:1"
        label minus (tr "Уменьшить" "Zoom out")
        label plus (tr "Увеличить" "Zoom in")
        ToolTip.SetTip(zoom, tr "Вписать экран" "Fit to window")
        label actual (tr "Исходный размер" "Actual size")
        actions.IsVisible <- false
        let arrange (size: Size) =
            let stacked = size.Width < 600.
            Grid.SetColumn(media, if stacked then 0 else 1)
            Grid.SetColumnSpan(media, if stacked then 4 else 1)
            Grid.SetRow(media, if stacked then 1 else 0)
            media.Margin <- if stacked then Thickness(0.,6.,0.,0.) else Thickness 0.
            hint.IsVisible <- size.Height > 350. || not stacked
            Grid.SetColumn(actions, if stacked then 0 else 1)
            Grid.SetColumnSpan(actions, if stacked then 2 else 1)
            Grid.SetRow(actions, if stacked then 1 else 0)
            actions.HorizontalAlignment <- if stacked then HorizontalAlignment.Center else HorizontalAlignment.Right
            Grid.SetColumnSpan(status, if stacked then 2 else 1)
            status.HorizontalAlignment <- if stacked then HorizontalAlignment.Center else HorizontalAlignment.Left
            status.Margin <- if stacked then Thickness(0.,0.,0.,5.) else Thickness 0.
            let fraction = if overlay.IsVisible then 0.62 else 0.48
            drawer.MaxHeight <- Math.Clamp(size.Height * fraction, 95., 340.)
        arrange (Size(360.,720.))
        page.SizeChanged.Add(fun e -> arrange e.NewSize)
        let mutable bitmap: Bitmap option = None
        let layout () =
            image.Width <- viewport.Width
            image.Height <- viewport.Height
            Canvas.SetLeft(image,viewport.Left)
            Canvas.SetTop(image,viewport.Top)
            zoom.Content <- string (int (Math.Round(viewport.Zoom*100.))) + "%"
            minus.IsEnabled <- viewport.Zoom > 1.
            plus.IsEnabled <- viewport.Zoom < 10.
        let resize () =
            match bitmap with
            | Some frame when pan.Bounds.Width > 0. && pan.Bounds.Height > 0. ->
                viewport.Resize(pan.Bounds.Width,pan.Bounds.Height,float frame.PixelSize.Width,float frame.PixelSize.Height)
                layout ()
            | _ -> ()
        pan.SizeChanged.Add(fun _ -> resize ())
        let change action =
            action ()
            layout ()
            if control then surface.Focus() |> ignore
        minus.Click.Add(fun _ -> change (fun () -> viewport.SetZoom(viewport.Zoom/1.5)))
        plus.Click.Add(fun _ -> change (fun () -> viewport.SetZoom(viewport.Zoom*1.5)))
        zoom.Click.Add(fun _ -> change (fun () -> viewport.SetZoom(1.)))
        actual.Click.Add(fun _ -> change viewport.ActualSize)
        footer.Children.Add status
        footer.Children.Add actions
        Grid.SetRow(footer, 3)
        page.Children.Add footer

        let mutable restore: unit -> unit = ignore
        let rec setFullScreen enabled =
            if enabled <> overlay.IsVisible then
                overlay.IsVisible <- enabled
                header.IsVisible <- not enabled
                footer.IsVisible <- not enabled
                page.Margin <- if enabled then Thickness 0. else margin
                page.RowSpacing <- if enabled then 0. else 8.
                if enabled then
                    restore <- enterFullScreen page (fun () -> setFullScreen false)
                else
                    restore ()
                    restore <- ignore
                arrange page.Bounds.Size
        fullScreen.Click.Add(fun _ ->
            setFullScreen true
            if not tools.IsVisible then surface.Focus() |> ignore)
        exit.Click.Add(fun _ ->
            setFullScreen false
            fullScreen.Focus() |> ignore)
        let release () =
            setFullScreen false
            leave.Focus() |> ignore
        page.Back <- fun () ->
            if tools.IsVisible then
                tools.IsVisible <- false
                true
            elif overlay.IsVisible then
                setFullScreen false
                true
            else false
        // Focused control forwards plain F11 and Escape to the remote host.
        // Only Ctrl+Alt+F11 bubbles up from the remote input handler.
        let mutable f11 = false
        page.KeyDown.Add(fun e ->
            if e.Key = Key.F11 && fullScreen.IsVisible && not e.Handled then
                if not f11 then
                    f11 <- true
                    setFullScreen (not overlay.IsVisible)
                e.Handled <- true)
        page.AddHandler(InputElement.KeyUpEvent, EventHandler<KeyEventArgs>(fun _ e ->
            if e.Key = Key.F11 then f11 <- false), Interactivity.RoutingStrategies.Tunnel)
        page.LostFocus.Add(fun _ -> f11 <- false)
        let mutable input: IDisposable option = None
        let mutable controller = None
        let clear () =
            input |> Option.iter _.Dispose()
            input <- None
            controller <- None
            setFullScreen false
            fullScreen.IsVisible <- false
            surface.IsVisible <- false
            actions.IsVisible <- false
            image.Source <- null
            bitmap |> Option.iter _.Dispose()
            bitmap <- None
        let stop = new CancellationTokenSource()
        let mutable attached = false
        let mutable started = false
        let mutable frames = 0
        let clock = Stopwatch()
        let ready c = controller <- Some c
        let display (frame: DesktopFrame) =
            task {
                let! next = if frame.Video then Task.FromResult(frameBitmap frame) else Task.Run(fun () -> frameBitmap frame)
                if not attached || stop.IsCancellationRequested then next.Dispose()
                else
                    let previous = bitmap
                    bitmap <- Some next
                    image.Source <- next
                    if previous |> Option.forall (fun old -> old.PixelSize <> next.PixelSize) then resize ()
                    if input.IsNone then
                        media.IsVisible <- quality.IsVisible || sound.IsVisible
                        actions.IsVisible <- true
                        fullScreen.IsVisible <- true
                        keyboard.IsVisible <- controller.IsSome
                        overlayKeyboard.IsVisible <- controller.IsSome
                        input <- Some (DesktopGestures.attach service surface viewport layout tools release hint phone (peer.DeviceOs = "Linux") controller)
                    previous |> Option.iter _.Dispose()
                    notice.IsVisible <- false
                    if previous.IsNone then leave.Content <- tr "Завершить" "End session"
                    if not clock.IsRunning then clock.Start()
                    frames <- frames + 1
                    if frames = 1 || clock.ElapsedMilliseconds >= 1000L then
                        if options.AudioFailed then
                            sound.Content <- tr "Нет звука" "No audio"
                            sound.IsEnabled <- false
                        let transport = if frame.Video then "H.264" elif frame.Reliable then "JPEG · TCP" else "JPEG · UDP"
                        let resolution = $"{next.PixelSize.Width} × {next.PixelSize.Height}"
                        if clock.ElapsedMilliseconds >= 1000L then
                            let fps = float frames / clock.Elapsed.TotalSeconds
                            let units = tr "к/с" "fps"
                            status.Text <- $"{resolution}  ·  {fps:F1} {units}  ·  {transport}"
                            frames <- 0
                            clock.Restart()
                        elif previous.IsNone then status.Text <- $"{resolution}  ·  {transport}"
            } :> Task
        page.AttachedToVisualTree.Add(fun _ ->
            if not started then
                started <- true
                attached <- true
                task {
                    let mutable reason = tr "Сеанс завершён" "Session ended"
                    try
                        do! service.ConnectAsync(peer.DeviceId, control, options, ready, display, stop.Token)
                    with
                    | :? OperationCanceledException -> ()
                    | :? TimeoutException -> reason <- tr "Устройство не ответило вовремя" "The device did not respond in time"
                    | ex -> reason <- LocalText.error ex.Message
                    clear ()
                    if attached then
                        keyboard.IsVisible <- false
                        tools.IsVisible <- false
                        media.IsVisible <- false
                        actions.IsVisible <- false
                        leave.Classes.Remove "danger" |> ignore
                        leave.Content <- tr "Назад" "Back"
                        pan.IsVisible <- false
                        notice.IsVisible <- true
                        message.Text <- reason
                        progress.IsVisible <- false
                        zoom.IsVisible <- false
                        status.Text <- tr "Нет активного сеанса" "No active session"
                } |> ignore)
        page.DetachedFromVisualTree.Add(fun _ ->
            titleUpdates.Dispose()
            attached <- false
            stop.Cancel()
            clear ())
        page :> Grid
