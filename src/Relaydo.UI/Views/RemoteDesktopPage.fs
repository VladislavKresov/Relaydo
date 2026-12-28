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
           codec.Info.Width > 1280 || codec.Info.Height > 800 ||
           codec.Info.Width <= 0 || codec.Info.Height <= 0 then
            invalidOp "Получен некорректный кадр"
        use input = new MemoryStream(bytes, false)
        new Bitmap(input)

    let create (service: RemoteDesktopService) (peer: DeviceViewModel) (close: unit -> unit) =
        let page = Grid(RowDefinitions = RowDefinitions("Auto,*,Auto"), RowSpacing = 10.)
        let header = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 10.)
        let titles = StackPanel(VerticalAlignment = VerticalAlignment.Center, Spacing = 2.)
        titles.Children.Add(TextBlock(Text = peer.Name, FontSize = 18., FontWeight = FontWeight.SemiBold,
                                      TextTrimming = TextTrimming.CharacterEllipsis))
        titles.Children.Add(TextBlock(Text = "Remote Desktop · Только просмотр", FontSize = 12.,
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
        let message = TextBlock(Text = "Подтвердите показ экрана на ПК", TextWrapping = TextWrapping.Wrap,
                                TextAlignment = TextAlignment.Center, Foreground = Brushes.White, FontSize = 17.)
        notice.Children.Add progress
        notice.Children.Add message
        canvas.Children.Add pan
        canvas.Children.Add notice
        Grid.SetRow(canvas, 1)
        page.Children.Add canvas

        let footer = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 6.)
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
        Grid.SetColumn(zoom, 1)
        footer.Children.Add status
        footer.Children.Add zoom
        Grid.SetRow(footer, 2)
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
        let display bytes reliable =
            task {
                let! next = Task.Run(fun () -> decode bytes)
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
                        let transport = if reliable then "TCP" else "UDP"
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
                        do! service.WatchAsync(peer.DeviceId, display, stop.Token)
                    with
                    | :? OperationCanceledException -> ()
                    | :? TimeoutException -> reason <- "ПК не ответил вовремя"
                    | ex -> reason <- ex.Message
                    clear ()
                    if attached then
                        leave.Content <- "Назад"
                        pan.IsVisible <- false
                        notice.IsVisible <- true
                        message.Text <- reason
                        progress.IsVisible <- false
                        zoom.IsVisible <- false
                        status.Text <- "Нет активного сеанса"
                } |> ignore)
        page.DetachedFromVisualTree.Add(fun _ ->
            attached <- false
            stop.Cancel()
            clear ())
        page
