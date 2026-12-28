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
           codec.Info.Width > 1280 || codec.Info.Height > 1280 || codec.Info.Width * codec.Info.Height > 1280*800 ||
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
        let page = Grid(RowDefinitions = RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 8.)
        let header = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 10.)
        let titles = StackPanel(VerticalAlignment = VerticalAlignment.Center, Spacing = 2.)
        let deviceTitle = TextBlock(Text = peer.Name, FontSize = 18., FontWeight = FontWeight.SemiBold,
                                    TextTrimming = TextTrimming.CharacterEllipsis)
        titles.Children.Add deviceTitle
        let titleUpdates = peer.PropertyChanged.Subscribe(fun e ->
            if e.PropertyName = nameof peer.Name then deviceTitle.Text <- peer.Name)
        let subtitle =
            if not control then "Remote Desktop · Только просмотр"
            elif OperatingSystem.IsAndroid() then "Касание · удержание для ПКМ · два пальца для прокрутки"
            else "Управление · Esc для выхода"
        titles.Children.Add(TextBlock(Text = subtitle, FontSize = 12.,
                                      Opacity = 0.75, TextWrapping = TextWrapping.Wrap))
        let leave = Button(Content = "Отмена", MinHeight = 42.)
        leave.Click.Add(fun _ -> close ())
        Grid.SetColumn(leave, 1)
        header.Children.Add titles
        header.Children.Add leave
        page.Children.Add header

        let canvas = Grid(Background = SolidColorBrush(Color.Parse "#0D1424"))
        let image = Image(Stretch = Stretch.Uniform)
        let pan = ScrollViewer(Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                               VerticalScrollBarVisibility = ScrollBarVisibility.Disabled)
        let notice = StackPanel(Spacing = 14., Margin = Thickness 22., VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 380.)
        let progress = ProgressBar(IsIndeterminate = true, Width = 128., Height = 4.)
        let message = TextBlock(Text = (if control then "Подтвердите управление на ПК" else "Подтвердите показ экрана на устройстве"), TextWrapping = TextWrapping.Wrap,
                                TextAlignment = TextAlignment.Center, Foreground = Brushes.White, FontSize = 17.)
        notice.Children.Add progress
        notice.Children.Add message
        canvas.Children.Add pan
        canvas.Children.Add notice
        Grid.SetRow(canvas, 1)
        page.Children.Add canvas

        let tools = StackPanel(Spacing = 6., IsVisible = false)
        Grid.SetRow(tools,2)
        page.Children.Add tools
        let footer = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6.)
        let keyboard = Button(Content = "⌨", IsVisible = false)
        keyboard.Click.Add(fun _ -> tools.IsVisible <- not tools.IsVisible)
        Grid.SetColumn(keyboard,1)
        footer.Children.Add keyboard
        let status = TextBlock(Text = peer.StatusText, VerticalAlignment = VerticalAlignment.Center,
                               FontSize = 13., TextWrapping = TextWrapping.Wrap)
        let zoom = Button(Content = "1:1", IsEnabled = false, MinWidth = 66., HorizontalContentAlignment = HorizontalAlignment.Center)
        let mutable actual = false
        let mutable bitmap: Bitmap option = None
        let size () =
            match bitmap with
            | Some frame when actual ->
                image.Width <- float frame.PixelSize.Width
                image.Height <- float frame.PixelSize.Height
            | _ ->
                image.Width <- Double.NaN
                image.Height <- Double.NaN
        zoom.Click.Add(fun _ ->
            actual <- not actual
            let mode = if actual then ScrollBarVisibility.Auto else ScrollBarVisibility.Disabled
            pan.HorizontalScrollBarVisibility <- mode
            pan.VerticalScrollBarVisibility <- mode
            zoom.Content <- if actual then "Вписать" else "1:1"
            size ())
        Grid.SetColumn(zoom, 2)
        footer.Children.Add status
        footer.Children.Add zoom
        Grid.SetRow(footer, 3)
        page.Children.Add footer

        let clear () =
            image.Source <- null
            bitmap |> Option.iter _.Dispose()
            bitmap <- None
        let stop = new CancellationTokenSource()
        let mutable attached = false
        let mutable started = false
        let mutable frames = 0
        let clock = Stopwatch()
        let ready controller =
            if attached && not stop.IsCancellationRequested then
                DesktopGestures.attach image pan tools controller
                keyboard.IsVisible <- true
        let display (frame: DesktopFrame) =
            task {
                let! next = Task.Run(fun () -> frameBitmap frame)
                if not attached || stop.IsCancellationRequested then next.Dispose()
                else
                    let previous = bitmap
                    bitmap <- Some next
                    image.Source <- next
                    size ()
                    previous |> Option.iter _.Dispose()
                    notice.IsVisible <- false
                    leave.Content <- "Завершить"
                    zoom.IsEnabled <- true
                    if not clock.IsRunning then clock.Start()
                    frames <- frames + 1
                    if frames = 1 || clock.ElapsedMilliseconds >= 1000L then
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
                        do! service.ConnectAsync(peer.DeviceId, control, ready, display, stop.Token)
                    with
                    | :? OperationCanceledException -> ()
                    | :? TimeoutException -> reason <- "Устройство не ответило вовремя"
                    | ex -> reason <- ex.Message
                    clear ()
                    if attached then
                        keyboard.IsVisible <- false
                        tools.IsVisible <- false
                        leave.Content <- "Назад"
                        pan.IsVisible <- false
                        notice.IsVisible <- true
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
