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
    let private slots = Collections.Generic.HashSet<int>()

    let private windowFor title =
        Window(Title = "Relaydo · " + title, Width = 430., SizeToContent = SizeToContent.Height,
               WindowStartupLocation = WindowStartupLocation.CenterScreen, CanResize = false,
               CanMinimize = false, CanMaximize = false, Topmost = true)

    let private consent (window: Window) title name deviceId detail allowAlways confirm reject accept =
        let body = StackPanel(Margin = Thickness 22., Spacing = 12.)
        let always = CheckBox(Content = "Разрешать всегда без запроса Relaydo", IsVisible = allowAlways)
        let no = Button(Content = "Отклонить", IsCancel = true, MinHeight = 40.)
        let yes = Button(Content = confirm, MinHeight = 40.)
        yes.Classes.Add "accent"
        let buttons = StackPanel(Orientation = Orientation.Horizontal, Spacing = 10., HorizontalAlignment = HorizontalAlignment.Right)
        buttons.Children.Add no
        buttons.Children.Add yes
        body.Children.Add(TextBlock(Text = title, FontWeight = FontWeight.SemiBold, FontSize = 21.))
        body.Children.Add(TextBlock(Text = name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 17.))
        body.Children.Add(TextBlock(Text = "Код устройства  " + Format.shortId deviceId, Opacity = 0.8))
        body.Children.Add(TextBlock(Text = detail, TextWrapping = TextWrapping.Wrap))
        body.Children.Add always
        body.Children.Add buttons
        window.Content <- body
        no.Click.Add(fun _ -> reject ())
        yes.Click.Add(fun _ -> try accept (always.IsChecked.GetValueOrDefault()) with _ -> reject ())
        window.Show()
        no.Focus() |> ignore

    let ask (invite: AccessInvitation) =
        Dispatcher.UIThread.Post(fun () ->
            if not invite.Ended.IsCompleted then
                try
                    let window = windowFor "Запрос доступа"
                    window.Closed.Add(fun _ -> invite.Reject())
                    let detail = invite.Label + "\n\nПраво сохранится до отзыва в карточке устройства."
                    consent window "Запрос доступа" invite.Name invite.DeviceId detail invite.Desktop "Выдать право" invite.Reject invite.Approve
                    task {
                        do! invite.Ended
                        Dispatcher.UIThread.Post(fun () -> if window.IsVisible then window.Close())
                    } |> ignore
                with _ -> invite.Reject())

    let private show (service: RemoteDesktopService) (share: ScreenShare) =
        let window = windowFor "Показ экрана"
        let mutable pause = None
        let resume () =
            pause |> Option.iter (fun (p: IDisposable) -> p.Dispose())
            pause <- None
        let mutable slot = -1
        let close () =
            share.Stop()
            if window.IsVisible then window.Close()
        window.Closed.Add(fun _ ->
            resume ()
            slots.Remove slot |> ignore
            share.Stop())
        window.PropertyChanged.Add(fun change ->
            if change.Property = Window.WindowStateProperty && window.WindowState = WindowState.Minimized then close ()
            if change.Property = Window.IsVisibleProperty && not window.IsVisible then share.Stop())
        let beginShare always =
            if share.Ended.IsCompleted || (always && not (share.Remember())) then close ()
            else
                slot <- Seq.initInfinite id |> Seq.find slots.Add
                let strip = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 12., Margin = Thickness(14.,10.))
                let labels = StackPanel(Spacing = 3., VerticalAlignment = VerticalAlignment.Center)
                let mode = if share.Control then "Удалённое управление" else "Идёт показ экрана"
                let audio = if share.Audio then " + звук" else ""
                labels.Children.Add(TextBlock(Text = "●  " + mode + audio, FontSize = 14., FontWeight = FontWeight.Bold, Foreground = Brushes.White))
                labels.Children.Add(TextBlock(Text = Format.shortId share.DeviceId + "  ·  " + share.Name, FontSize = 12.,
                                              Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis))
                let stop = Button(Content = "Остановить", MinHeight = 38., Background = Brushes.White, Foreground = Brushes.Black)
                stop.Click.Add(fun _ -> close ())
                strip.Children.Add labels
                Grid.SetColumn(stop, 1)
                strip.Children.Add stop
                window.Content <- Border(Background = SolidColorBrush(Color.Parse "#A02237"), Child = strip)
                window.Width <- 385.
                if not window.IsVisible then
                    window.ShowActivated <- false
                    window.Show()
                match window.Screens.Primary with
                | null -> ()
                | screen ->
                    let area = screen.WorkingArea
                    let rows = max 1 (int (float area.Height / (80. * screen.Scaling)))
                    window.Position <- PixelPoint(area.Right - int (float (slot / rows + 1) * 400. * screen.Scaling),
                                                  area.Y + 8 + int (float (slot % rows) * 80. * screen.Scaling))
                let approved = if share.Control then share.ApproveControl(new DesktopInputSink()) else share.Approve()
                resume ()
                if not approved then close ()
        if not share.Ended.IsCompleted then
            try
                if share.AutoApproved then beginShare false
                else
                    pause <- Some(service.PauseInput())
                    let route = if share.Relayed then "Через посредника. " else "Прямое соединение. "
                    let audio = if share.Audio then " Также будет слышен системный звук." else ""
                    let warning =
                        if share.Control then "Будет виден весь экран. Пользователь сможет управлять мышью и клавиатурой, открывать приложения и менять файлы."
                        else "Будут видны окна и уведомления на основном мониторе. Управление недоступно."
                    let title = if share.Control then "Разрешить управление ПК?" else "Показать основной экран?"
                    let grant = if share.NeedsPermission then "\n\nРазрешение сохранится. Без отметки ниже каждый сеанс нужно подтверждать." else ""
                    consent window title share.Name share.DeviceId (route + warning + audio + grant) true "Разрешить" close beginShare
                task {
                    do! share.Ended
                    Dispatcher.UIThread.Post(fun () -> if window.IsVisible then window.Close())
                } |> ignore
            with _ ->
                resume ()
                close ()

    let attach (service: RemoteDesktopService) =
        service.CaptureShortcuts <- Func<nativeint, Action<int,bool>, IDisposable>(fun hwnd send -> new ViewerShortcuts(hwnd,send))
        let prompt (share: ScreenShare) =
            Dispatcher.UIThread.Post(fun () ->
                try
                    match (Application.Current |> nonNull).ApplicationLifetime with
                    | :? IClassicDesktopStyleApplicationLifetime as lifetime when not (isNull lifetime.MainWindow) ->
                        show service share
                    | _ -> share.Stop()
                with _ -> share.Stop())
        service.SetAudioCapture(fun () -> new WindowsAudio(true))
        service.SetAudioPlayer(fun () -> new WindowsAudio(false))
        service.SetEconomy(Func<IDesktopEncoder>(WindowsVideo.Economy), Func<byte[]>(PrimaryScreen.CaptureEconomy))
        service.SetEncoder(Func<IDesktopEncoder>(WindowsVideo.Encoder))
        service.SetFullHD(Func<IDesktopEncoder>(WindowsVideo.FullHD),Func<byte[]>(PrimaryScreen.CaptureFullHD))
        service.SetDecoder(Func<int,int,IDesktopDecoder>(fun w h -> WindowsVideo.Decoder(w,h)))
        service.EnableControl(prompt, PrimaryScreen.Capture)
        service.EnableInvitations(prompt)
