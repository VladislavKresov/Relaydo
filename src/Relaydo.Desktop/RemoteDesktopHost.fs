namespace Relaydo.Desktop

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Relaydo.Core
open Relaydo.Platform.Desktop.Windows
open Relaydo.ViewModels

module RemoteDesktopHost =
    let private show (share: ScreenShare) =
        let window =
            Window(Title = "Relaydo · Запрос просмотра", Width = 430., SizeToContent = SizeToContent.Height,
                   WindowStartupLocation = WindowStartupLocation.CenterScreen, CanResize = false,
                   CanMinimize = false, CanMaximize = false, Topmost = true)
        let code = Format.shortId share.DeviceId
        let route = if share.Relayed then "через посредника" else "напрямую"
        let body = StackPanel(Margin = Thickness 22., Spacing = 12.)
        let title = TextBlock(Text = (if share.Control then "Разрешить управление ПК?" else "Показать основной экран?"), FontSize = 21., FontWeight = FontWeight.SemiBold)
        let name = TextBlock(Text = share.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 17.)
        let info = TextBlock(Text = $"Код устройства  {code}   ·   {route}", Opacity = 0.8)
        let warning = TextBlock(Text = (if share.Control then "Устройство увидит экран и сможет управлять мышью и клавиатурой, открывать приложения и менять файлы. Подтверждайте только знакомое устройство."
                                        else "Будут видны все окна и уведомления на основном мониторе. Управление мышью и клавиатурой недоступно."),
                                TextWrapping = TextWrapping.Wrap)
        let actions = StackPanel(Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10.)
        let reject = Button(Content = "Отклонить", IsCancel = true, MinHeight = 40.)
        let accept = Button(Content = (if share.Control then "Разрешить управление" else "Показать экран"), MinHeight = 40.)
        accept.Classes.Add "accent"
        actions.Children.Add reject
        actions.Children.Add accept
        for control in [title :> Control; name; info; warning; actions] do body.Children.Add control
        window.Content <- body
        let mutable closed = false
        let close () =
            share.Stop()
            if not closed then window.Close()
        window.Closed.Add(fun _ ->
            closed <- true
            share.Stop())
        window.PropertyChanged.Add(fun change ->
            if change.Property = Window.WindowStateProperty && window.WindowState = WindowState.Minimized then close ()
            if change.Property = Window.IsVisibleProperty && not window.IsVisible then share.Stop())
        reject.Click.Add(fun _ -> close ())
        accept.Click.Add(fun _ ->
            if not share.Ended.IsCompleted && window.IsVisible then
                let strip = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 12., Margin = Thickness(14.,10.))
                let labels = StackPanel(Spacing = 3., VerticalAlignment = VerticalAlignment.Center)
                labels.Children.Add(TextBlock(Text = (if share.Control then "●  Удалённое управление" else "●  Идёт показ экрана"), FontSize = 15., FontWeight = FontWeight.Bold,
                                              Foreground = Brushes.White))
                labels.Children.Add(TextBlock(Text = $"{code}  ·  {share.Name}", FontSize = 12., Foreground = Brushes.White,
                                              TextTrimming = TextTrimming.CharacterEllipsis))
                let stop = Button(Content = "Остановить", MinHeight = 38., Background = Brushes.White, Foreground = Brushes.Black)
                stop.Click.Add(fun _ -> close ())
                strip.Children.Add labels
                Grid.SetColumn(stop, 1)
                strip.Children.Add stop
                window.Title <- "Relaydo · Показ экрана"
                window.Content <- Border(Background = SolidColorBrush(Color.Parse "#A02237"), Child = strip)
                window.Width <- 385.
                match window.Screens.Primary with
                | null -> ()
                | screen ->
                    let area = screen.WorkingArea
                    window.Position <- PixelPoint(area.Right - int (410. * screen.Scaling), area.Y + 16)
                let approved = if share.Control then share.ApproveControl(new DesktopInputSink()) else share.Approve()
                if not approved then close ())
        if not share.Ended.IsCompleted then
            window.Show()
            reject.Focus() |> ignore
            task {
                do! share.Ended
                Dispatcher.UIThread.Post(fun () -> if not closed then window.Close())
            } |> ignore

    let attach (service: RemoteDesktopService) =
        service.CaptureShortcuts <- Func<nativeint, Action<int,bool>, IDisposable>(fun hwnd send -> new ViewerShortcuts(hwnd,send))
        let prompt (share: ScreenShare) =
            Dispatcher.UIThread.Post(fun () ->
                try
                    match (Application.Current |> nonNull).ApplicationLifetime with
                    | :? IClassicDesktopStyleApplicationLifetime as lifetime when not (isNull lifetime.MainWindow) ->
                        show share
                    | _ -> share.Stop()
                with _ -> share.Stop())
        service.SetEncoder(Func<IDesktopEncoder>(WindowsVideo.Encoder))
        service.SetFullHD(Func<IDesktopEncoder>(WindowsVideo.FullHD),Func<byte[]>(PrimaryScreen.CaptureFullHD))
        service.SetDecoder(Func<int,int,IDesktopDecoder>(fun w h -> WindowsVideo.Decoder(w,h)))
        service.EnableControl(prompt, PrimaryScreen.Capture)
