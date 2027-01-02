namespace Relaydo.Desktop

open System
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop.Windows
open Relaydo.Platform.Desktop.Linux
open Relaydo.ViewModels

module RemoteDesktopHost =
    open DesktopStyle
    type private Backend = Windows | X11 | Wayland

    let isWayland () =
        String.Equals(Environment.GetEnvironmentVariable "XDG_SESSION_TYPE", "wayland", StringComparison.OrdinalIgnoreCase)
        || not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable "WAYLAND_DISPLAY"))

    let private slots = Collections.Generic.HashSet<int>()

    let private windowFor title =
        let window =
            Window(Title = "Relaydo · " + title, Width = 456., SizeToContent = SizeToContent.Height,
                   WindowStartupLocation = WindowStartupLocation.CenterScreen, CanResize = false,
                   CanMinimize = false, CanMaximize = false, Topmost = true)
        match (Application.Current |> nonNull).ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as lifetime ->
            lifetime.MainWindow |> Option.ofObj |> Option.iter (fun main -> window.Icon <- main.Icon)
        | _ -> ()
        window

    let private consent (window: Window) title name deviceId detail allowAlways (yes: Button) reject accept =
        let body = StackPanel(Spacing = 16.)
        let heading = TextBlock(FontWeight = FontWeight.SemiBold, FontSize = 21., TextWrapping = TextWrapping.Wrap)
        let device = StackPanel(Spacing = 4.)
        let identity = TextBlock(Text = name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 16., FontWeight = FontWeight.SemiBold)
        let code = TextBlock()
        code.Classes.Add "muted"
        device.Children.Add identity
        device.Children.Add code
        let description = TextBlock(TextWrapping = TextWrapping.Wrap, LineHeight = 21.)
        let always = CheckBox(IsVisible = allowAlways)
        always.Content <- label "Всегда разрешать без запроса Relaydo" "Always allow without asking in Relaydo"
        translate heading (fun () ->
            heading.Text <- title ()
            window.Title <- "Relaydo · " + heading.Text
            code.Text <- Locale.Text("Код устройства  ","Device code  ") + Format.shortId deviceId
            description.Text <- detail ())
        let no = button "Отклонить" "Decline"
        no.IsCancel <- true
        no.MinHeight <- 40.
        yes.MinHeight <- 40.
        yes.Classes.Add "primary"
        let buttons = StackPanel(Orientation = Orientation.Horizontal, Spacing = 10., HorizontalAlignment = HorizontalAlignment.Right)
        buttons.Children.Add no
        buttons.Children.Add yes
        body.Children.Add heading
        body.Children.Add(card device)
        body.Children.Add description
        body.Children.Add always
        let prompt = StackPanel(Margin = Thickness 22., Spacing = 16.)
        prompt.Children.Add(ScrollViewer(Content = body, MaxHeight = 400.))
        prompt.Children.Add buttons
        window.Content <- prompt
        no.Click.Add(fun _ -> reject ())
        yes.Click.Add(fun _ -> try accept (always.IsChecked.GetValueOrDefault()) with _ -> reject ())
        window.Show()
        no.Focus() |> ignore

    let ask (invite: AccessInvitation) =
        Dispatcher.UIThread.Post(fun () ->
            if not invite.Ended.IsCompleted then
                try
                    let title () = Locale.Text("Запрос доступа","Access request")
                    let window = windowFor (title ())
                    window.Tag <- invite.Ended
                    window.Closed.Add(fun _ -> invite.Reject())
                    let detail () =
                        LocalText.permission invite.Label + "\n\n" +
                        Locale.Text("Разрешение сохранится до отзыва в карточке устройства.",
                                    "Access stays enabled until you revoke it in the device settings.")
                    consent window title invite.Name invite.DeviceId detail invite.Desktop (button "Разрешить" "Allow") invite.Reject invite.Approve
                    task {
                        do! invite.Ended
                        Dispatcher.UIThread.Post(fun () -> if window.IsVisible then window.Close())
                    } |> ignore
                with _ -> invite.Reject())

    let private openPortal (share: ScreenShare) =
        task {
            let! portal = WaylandDesktop.StartAsync(share.Control, share.Ended)
            try
                if portal.Closed.IsCompleted || share.Ended.IsCompleted then
                    (portal :> IDisposable).Dispose()
                    return false
                else
                    share.SetPrivateCapture(
                        Func<byte,byte[]>(function
                            | 1uy -> portal.CaptureFullHD()
                            | 3uy -> portal.CaptureEconomy()
                            | _ -> portal.Capture()),
                        Action(portal.CheckDesktop),
                        Func<byte,IDesktopEncoder>(function
                            | 1uy -> portal.FullHD()
                            | 3uy -> portal.Economy()
                            | _ -> portal.Encoder()))
                    task {
                        let! _ = Task.WhenAny(portal.Closed, share.Ended)
                        share.Stop()
                    } |> ignore
                    return if share.Control then share.ApproveControl(portal) else share.Approve()
            with ex ->
                (portal :> IDisposable).Dispose()
                return raise ex
        }

    // The system picker may not identify which viewer requested a screen.
    // Open only one at a time and skip requests that ended while waiting.
    let private picker = new Threading.SemaphoreSlim(1,1)

    let private selectScreen (share: ScreenShare) =
        task {
            do! picker.WaitAsync()
            try
                if share.Ended.IsCompleted then return false
                else return! openPortal share
            finally
                picker.Release() |> ignore
        }

    let private show backend (service: RemoteDesktopService) (share: ScreenShare) =
        let window = windowFor (Locale.Text("Показ экрана","Screen sharing"))
        window.Tag <- share.Decided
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
                let mode = TextBlock(FontSize = 14., FontWeight = FontWeight.Bold, Foreground = Brushes.White)
                labels.Children.Add mode
                labels.Children.Add(TextBlock(Text = Format.shortId share.DeviceId + "  ·  " + share.Name, FontSize = 12.,
                                              Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis))
                let stop = button "Остановить" "Stop"
                stop.MinHeight <- 38.
                stop.Background <- Brushes.White
                stop.Foreground <- Brushes.Black
                let mutable selecting = backend = Wayland
                let updateMode () =
                    let state =
                        if selecting then Locale.Text("Выберите экран в Ubuntu","Choose a screen in Ubuntu")
                        elif share.Control then Locale.Text("Удалённое управление","Remote control active")
                        else Locale.Text("Идёт показ экрана","Sharing your screen")
                    let audio = if share.Audio then Locale.Text(" + звук"," + audio") else ""
                    mode.Text <- "●  " + state + audio
                    window.Title <- "Relaydo · " + state
                translate mode updateMode
                stop.Click.Add(fun _ -> close ())
                strip.Children.Add labels
                Grid.SetColumn(stop, 1)
                strip.Children.Add stop
                window.Content <- Border(Background = SolidColorBrush(Color.Parse "#A62138"), Child = strip)
                window.Width <- 414.
                if not window.IsVisible then
                    window.ShowActivated <- false
                    window.Show()
                match window.Screens.Primary with
                | null -> ()
                | screen ->
                    let area = screen.WorkingArea
                    let rows = max 1 (int (float area.Height / (108. * screen.Scaling)))
                    window.Position <- PixelPoint(area.Right - int (float (slot / rows + 1) * 430. * screen.Scaling),
                                                  area.Y + 8 + int (float (slot % rows) * 108. * screen.Scaling))
                task {
                    try
                        if backend = Wayland then
                            // Keep the portal above Relaydo. A remote controller must not
                            // be able to answer system prompts for another viewer.
                            if pause.IsNone then pause <- Some(service.PauseInput())
                            window.Topmost <- false
                            let! accepted = selectScreen share
                            if not accepted || share.Ended.IsCompleted then close ()
                            else
                                window.Topmost <- true
                                selecting <- false
                                updateMode ()
                        else
                            let approved =
                                if not share.Control then share.Approve()
                                elif backend = X11 then share.ApproveControl(new X11InputSink())
                                else share.ApproveControl(new DesktopInputSink())
                            if not approved then close ()
                    with _ ->
                        close ()
                        match (Application.Current |> nonNull).ApplicationLifetime with
                        | :? IClassicDesktopStyleApplicationLifetime as lifetime ->
                            match lifetime.MainWindow |> Option.ofObj |> Option.map _.DataContext with
                            | Some (:? MainViewModel as vm) ->
                                vm.StatusMessage <-
                                    if backend = Wayland then
                                        Locale.Text("Показ экрана не начался. Проверьте разрешение в системном диалоге и доступность PipeWire.",
                                                    "Screen sharing did not start. Check the system prompt and PipeWire availability.")
                                    else Locale.Text("Не удалось начать показ экрана.", "Unable to start screen sharing.")
                            | _ -> ()
                        | _ -> ()
                    resume ()
                } |> ignore
        if not share.Ended.IsCompleted then
            try
                if share.AutoApproved then beginShare false
                else
                    pause <- Some(service.PauseInput())
                    let title () =
                        if share.Control then Locale.Text("Разрешить управление ПК?","Allow remote control of this PC?")
                        elif backend = Wayland then Locale.Text("Показать экран?", "Share your screen?")
                        else Locale.Text("Показать основной экран?","Share your main screen?")
                    let detail () =
                        let route =
                            if share.Relayed then Locale.Text("Через посредника. ","Relayed connection. ")
                            else Locale.Text("Прямое соединение. ","Direct connection. ")
                        let warning =
                            if share.Control then
                                Locale.Text("Пользователь увидит весь экран, сможет управлять мышью и клавиатурой, открывать приложения и менять файлы.",
                                            "This user can see the entire screen, use your mouse and keyboard, open apps and change files.")
                            elif backend = Wayland then
                                Locale.Text("Будут видны окна и уведомления на выбранном экране. Управление недоступно.",
                                            "Windows and notifications on the selected screen will be visible. Remote control is disabled.")
                            else
                                Locale.Text("Будут видны окна и уведомления на основном мониторе. Управление недоступно.",
                                            "Windows and notifications on the main monitor will be visible. Remote control is disabled.")
                        let audio =
                            if share.Audio then Locale.Text(" Также будет слышен системный звук."," System audio will also be shared.")
                            else ""
                        let grant =
                            if share.NeedsPermission then
                                Locale.Text("\n\nРазрешение сохранится. Без отметки ниже каждый сеанс нужно подтверждать.",
                                            "\n\nThis permission will be saved. Unless you check the box below, each session requires approval.")
                            else ""
                        let system =
                            if backend = Wayland then
                                Locale.Text("\n\nЗатем выберите экран в системном диалоге. Подтверждение Ubuntu требуется и при постоянном разрешении в Relaydo.",
                                            "\n\nChoose a screen in the system dialog. Ubuntu still requires confirmation if you always allow access in Relaydo.")
                            else ""
                        route + warning + audio + grant + system
                    consent window title share.Name share.DeviceId detail true (button "Разрешить" "Allow") close beginShare
                task {
                    do! share.Ended
                    Dispatcher.UIThread.Post(fun () -> if window.IsVisible then window.Close())
                } |> ignore
            with _ ->
                resume ()
                close ()

    let private prompt backend service (share: ScreenShare) =
        Dispatcher.UIThread.Post(fun () ->
            try
                match (Application.Current |> nonNull).ApplicationLifetime with
                | :? IClassicDesktopStyleApplicationLifetime as lifetime when not (isNull lifetime.MainWindow) ->
                    show backend service share
                | _ -> share.Stop()
            with _ -> share.Stop())

    let attach (service: RemoteDesktopService) =
        let prompt = prompt Windows service
        service.CaptureShortcuts <- Func<nativeint, Action<int,bool>, IDisposable>(fun hwnd send -> new ViewerShortcuts(hwnd,send))
        service.SetAudioCapture(fun () -> new WindowsAudio(true))
        service.SetAudioPlayer(fun () -> new WindowsAudio(false))
        service.SetEconomy(Func<IDesktopEncoder>(WindowsVideo.Economy), Func<byte[]>(PrimaryScreen.CaptureEconomy))
        service.SetCaptureGuard(Action(PrimaryScreen.CheckDesktop))
        service.SetEncoder(Func<IDesktopEncoder>(WindowsVideo.Encoder))
        service.SetFullHD(Func<IDesktopEncoder>(WindowsVideo.FullHD),Func<byte[]>(PrimaryScreen.CaptureFullHD))
        service.SetDecoder(Func<int,int,IDesktopDecoder>(fun w h -> WindowsVideo.Decoder(w,h)))
        service.EnableControl(prompt, PrimaryScreen.Capture)
        service.EnableInvitations(prompt)

    let attachLinux (service: RemoteDesktopService) =
        if LinuxVideo.CanDecode then
            service.SetDecoder(Func<int,int,IDesktopDecoder>(fun w h -> LinuxVideo.Decoder(w,h)))
        if LinuxAudio.CanPlay then service.SetAudioPlayer(fun () -> new LinuxAudio(false))
        let enable backend canControl capture =
            if LinuxAudio.CanCapture then service.SetAudioCapture(fun () -> new LinuxAudio(true))
            let invite = prompt backend service
            if canControl then service.EnableControl(invite, capture)
            else service.EnableSharing(invite, capture)
            service.EnableInvitations(invite)
        // Never fall back to reading the XWayland root window under Wayland.
        if isWayland () then
            if WaylandDesktop.IsAvailable then
                service.RequirePrivateCapture()
                enable Wayland WaylandDesktop.CanControl (fun () -> invalidOp "Экран не выбран")
        elif X11Screen.IsAvailable then
            service.SetEncoder(Func<IDesktopEncoder>(X11Screen.Encoder))
            service.SetFullHD(Func<IDesktopEncoder>(X11Screen.FullHD), Func<byte[]>(X11Screen.CaptureFullHD))
            service.SetEconomy(Func<IDesktopEncoder>(X11Screen.Economy), Func<byte[]>(X11Screen.CaptureEconomy))
            service.SetCaptureGuard(Action(X11Screen.CheckDesktop))
            enable X11 X11Screen.CanControl X11Screen.Capture
