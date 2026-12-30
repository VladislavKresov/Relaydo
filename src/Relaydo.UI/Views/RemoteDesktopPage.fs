namespace Relaydo.Views

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Media.Imaging
open Relaydo.Core
open Relaydo.ViewModels
open SkiaSharp

module internal RemoteDesktopPage =
    let private decode (bytes: byte[]) =
        // Inspect the encoded dimensions before allocating the full bitmap.
        use data = SKData.CreateCopy bytes
        use codec = SKCodec.Create data
        if isNull codec || codec.EncodedFormat <> SKEncodedImageFormat.Jpeg ||
           codec.Info.Width > 1920 || codec.Info.Height > 1920 || codec.Info.Width * codec.Info.Height > 1920*1080 ||
           codec.Info.Width <= 0 || codec.Info.Height <= 0 then
            invalidOp "Получен некорректный кадр"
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
        let page = Grid(RowDefinitions = RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 8.)
        let header = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 10.)
        let titles = StackPanel(VerticalAlignment = VerticalAlignment.Center, Spacing = 2.)
        let deviceTitle = TextBlock(Text = peer.Name, FontSize = 18., FontWeight = FontWeight.SemiBold,
                                    TextTrimming = TextTrimming.CharacterEllipsis)
        titles.Children.Add deviceTitle
        let titleUpdates = peer.PropertyChanged.Subscribe(fun e ->
            if e.PropertyName = nameof peer.Name then deviceTitle.Text <- peer.Name)
        let phone = peer.IsPhoneHost
        let subtitle =
            if not control then "Remote Desktop · Только просмотр"
            elif OperatingSystem.IsAndroid() then "Два пальца · масштаб и перемещение"
            else "Ctrl + колесо · масштаб   /   Ctrl + Alt + F12 · вернуть клавиатуру"
        let hint = TextBlock(Text = subtitle, FontSize = 12., Opacity = 0.75, TextWrapping = TextWrapping.Wrap)
        titles.Children.Add hint
        let media = StackPanel(Orientation = Orientation.Horizontal, Spacing = 6.)
        let modes = [| "Авто"; "Full HD"; "HD"; "Экономия" |]
        let quality = Button(Content = modes[peer.Quality], MinHeight = 32., IsVisible = service.Adaptive peer.DeviceId)
        quality.Click.Add(fun _ ->
            peer.Quality <- (peer.Quality + 1) % modes.Length
            options.Quality <- enum<DesktopQuality> peer.Quality
            quality.Content <- modes[peer.Quality])
        ToolTip.SetTip(quality,"Сменить качество изображения")
        let sound = Button(Content = "Звук вкл.", IsVisible = options.Audio, MinHeight = 32.)
        sound.Click.Add(fun _ ->
            options.Muted <- not options.Muted
            sound.Content <- if options.Muted then "Без звука" else "Звук вкл.")
        media.Children.Add quality
        media.Children.Add sound
        media.IsVisible <- false
        titles.Children.Add media
        let leave = Button(Content = "Отмена", MinHeight = 42.)
        leave.Click.Add(fun _ -> close ())
        Grid.SetColumn(leave, 1)
        header.Children.Add titles
        header.Children.Add leave
        page.Children.Add header

        let canvas = Grid(Background = SolidColorBrush(Color.Parse "#0D1424"))
        let viewport = DesktopViewport()
        let pan = Canvas(ClipToBounds = true)
        let image = Image(Stretch = Stretch.Fill,IsHitTestVisible = false)
        let surface = Border(Background = Brushes.Transparent)
        pan.Children.Add image
        let notice = StackPanel(Spacing = 14., Margin = Thickness 22., VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 380.)
        let progress = ProgressBar(IsIndeterminate = true, Width = 128., Height = 4.)
        let message = TextBlock(Text = (if control then "Подтвердите управление на устройстве" else "Подтвердите показ экрана на устройстве"), TextWrapping = TextWrapping.Wrap,
                                TextAlignment = TextAlignment.Center, Foreground = Brushes.White, FontSize = 17.)
        notice.Children.Add progress
        notice.Children.Add message
        let request = Button(Content = "Запросить доступ…", HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false)
        request.Classes.Add "askAccess"
        notice.Children.Add request
        canvas.Children.Add pan
        canvas.Children.Add surface
        canvas.Children.Add notice
        Grid.SetRow(canvas, 1)
        page.Children.Add canvas

        let tools = StackPanel(Spacing = 6., IsVisible = false)
        Grid.SetRow(tools,2)
        page.Children.Add tools
        let footer = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 6.)
        let actions = StackPanel(Orientation = Orientation.Horizontal, Spacing = 4.,VerticalAlignment = VerticalAlignment.Center)
        let button (label: string) =
            let b = Button(Content = label, MinHeight = 36., MinWidth = 34., Padding = Thickness(8.,4.),
                           HorizontalContentAlignment = HorizontalAlignment.Center)
            actions.Children.Add b
            b
        let keyboard = button "⌨"
        keyboard.IsVisible <- false
        ToolTip.SetTip(keyboard,"Системные клавиши и ввод текста")
        keyboard.Click.Add(fun _ -> tools.IsVisible <- not tools.IsVisible)
        let status = TextBlock(Text = peer.StatusText, VerticalAlignment = VerticalAlignment.Center,
                               FontSize = 12., TextWrapping = TextWrapping.Wrap)
        let minus = button "−"
        let zoom = button "100%"
        let plus = button "+"
        let actual = button "1:1"
        ToolTip.SetTip(zoom,"Вписать экран")
        ToolTip.SetTip(actual,"Исходный размер")
        actions.IsVisible <- false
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
        Grid.SetColumn(actions,1)
        footer.Children.Add status
        footer.Children.Add actions
        Grid.SetRow(footer, 3)
        page.Children.Add footer

        let mutable input: IDisposable option = None
        let mutable controller = None
        let clear () =
            input |> Option.iter _.Dispose()
            input <- None
            controller <- None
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
                        keyboard.IsVisible <- controller.IsSome
                        input <- Some (DesktopGestures.attach service surface viewport layout tools leave hint phone controller)
                    previous |> Option.iter _.Dispose()
                    notice.IsVisible <- false
                    leave.Content <- "Завершить"
                    if not clock.IsRunning then clock.Start()
                    frames <- frames + 1
                    if frames = 1 || clock.ElapsedMilliseconds >= 1000L then
                        if options.AudioFailed then
                            sound.Content <- "Звук недоступен"
                            sound.IsEnabled <- false
                        let transport = if frame.Video then "H.264 · GPU" elif frame.Reliable then "JPEG · TCP" else "JPEG · UDP"
                        let resolution = $"{next.PixelSize.Width} × {next.PixelSize.Height}"
                        if clock.ElapsedMilliseconds >= 1000L then
                            let fps = float frames / clock.Elapsed.TotalSeconds
                            status.Text <- $"{resolution}  ·  {fps:F1} к/с  ·  {transport}"
                            frames <- 0
                            clock.Restart()
                        elif previous.IsNone then status.Text <- $"{resolution}  ·  {transport}"
            } :> Task
        page.AttachedToVisualTree.Add(fun _ ->
            if not started then
                started <- true
                attached <- true
                task {
                    let mutable reason = "Просмотр завершён"
                    try
                        do! service.ConnectAsync(peer.DeviceId, control, options, ready, display, stop.Token)
                    with
                    | :? OperationCanceledException -> ()
                    | :? TimeoutException -> reason <- "Устройство не ответило вовремя"
                    | ex -> reason <- ex.Message
                    clear ()
                    if attached then
                        keyboard.IsVisible <- false
                        tools.IsVisible <- false
                        media.IsVisible <- false
                        actions.IsVisible <- false
                        leave.Content <- "Назад"
                        pan.IsVisible <- false
                        notice.IsVisible <- true
                        request.IsVisible <- peer.CanAsk && frames = 0 && not clock.IsRunning
                        message.Text <- reason
                        progress.IsVisible <- false
                        zoom.IsVisible <- false
                        status.Text <- "Нет активного сеанса"
                } |> ignore)
        page.DetachedFromVisualTree.Add(fun _ ->
            titleUpdates.Dispose()
            attached <- false
            stop.Cancel()
            clear ())
        page
