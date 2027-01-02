namespace Relaydo.Desktop

open System
open System.IO
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Platform
open Avalonia.Threading
open Relaydo.ViewModels
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop.Linux
open Relaydo.Views

module internal LinuxDesktop =
    open DesktopStyle

    let attach (window: MainWindow) (settings: SettingsStore) (instance: LinuxInstance | null) =
        use icon = AssetLoader.Open(Uri "avares://Relaydo.UI/Assets/Icon.png")
        window.Icon <- WindowIcon(icon)

        let mutable hidden = false
        let mutable closed = false
        let mutable quitting = false
        let mutable generation = 0
        let show () =
            generation <- generation + 1
            if not closed then
                hidden <- false
                DesktopTray.show window
        let close () =
            generation <- generation + 1
            quitting <- true
            try window.Close()
            finally quitting <- false
        match instance with
        | NonNull active ->
            active.SetActivationHandler(Action(fun () -> Dispatcher.UIThread.Post(Action show)))
        | _ -> ()

        let body = StackPanel(Spacing = 6.)
        body.Children.Add(heading "Сворачивание и закрытие" "Minimizing and closing")
        let alerts = new LinuxNotifications()
        DesktopTray.notifications window show (fun notice title activate ->
            alerts.Show(notice,title,Locale.Text("Открыть Relaydo","Open Relaydo"),activate))
        window.Closed.Add(fun _ -> alerts.Dispose())
        let enabled () = settings.GetBool(SettingKeys.CloseToTray, true)
        let toggle = CheckBox(IsChecked = Nullable(enabled ()))
        translate toggle (fun () ->
            toggle.Content <- Locale.Text("Убирать окно в трей при сворачивании и закрытии", "Send to tray on minimize or close"))
        let hint = label "В этом сеансе трей недоступен. При закрытии окна Relaydo завершит работу."
                         "The system tray is unavailable in this session. Closing the window will quit Relaydo."
        hint.Classes.Add "muted"
        let error = TextBlock(TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false)
        toggle.IsEnabled <- false
        toggle.IsCheckedChanged.Add(fun _ ->
            let selected = toggle.IsChecked.GetValueOrDefault()
            if selected <> enabled () then
                try
                    settings.SetBool(SettingKeys.CloseToTray, selected)
                    error.IsVisible <- false
                with ex ->
                    toggle.IsChecked <- Nullable(enabled ())
                    error.Text <- LocalText.error ex.Message
                    error.IsVisible <- true)
        body.Children.Add toggle
        body.Children.Add hint
        body.Children.Add error
        window.AddDesktopTools(card body)

        // Never leave an invisible process behind when the shell loses its tray.
        let availability available =
            Dispatcher.UIThread.Post(fun () ->
                if not closed then
                    toggle.IsEnabled <- available
                    hint.IsVisible <- not available
                    if hidden && not available then show ())
        let monitor =
            try
                DesktopTray.attach window show close
                Some(new LinuxTrayMonitor(Action<bool> availability))
            with _ -> None
        let hide (tray: LinuxTrayMonitor) closing =
            generation <- generation + 1
            let ticket = generation
            task {
                // Leave the synchronous Closing handler before calling Close or Hide.
                do! Task.Yield()
                let! available = tray.CanHideAsync()
                if ticket = generation && not closed then
                    if available && enabled () && (closing || window.WindowState = WindowState.Minimized) then
                        hidden <- true
                        window.Hide()
                        if window.WindowState = WindowState.Minimized then window.WindowState <- WindowState.Normal
                    elif closing then close ()
            } |> ignore
        window.Closing.Add(fun e ->
            match monitor with
            | Some tray when not e.Cancel && not quitting && enabled () && e.CloseReason = WindowCloseReason.WindowClosing ->
                e.Cancel <- true
                hide tray true
            | _ -> ())
        window.PropertyChanged.Add(fun e ->
            match monitor with
            | Some tray when e.Property = Window.WindowStateProperty && window.WindowState = WindowState.Minimized
                             && window.IsVisible && not hidden && not closed && enabled () -> hide tray false
            | _ -> ())
        window.Closed.Add(fun _ ->
            closed <- true
            monitor |> Option.iter _.Dispose())
        close

    let addShortcut (window: MainWindow) (path: string) (profile: string | null) =
        if isNull profile then
            try
                use icon = AssetLoader.Open(Uri "avares://Relaydo.UI/Assets/Icon.png")
                LinuxShortcut.EnsureRegistered(path, icon)
            with
            | :? IOException | :? UnauthorizedAccessException | :? ArgumentException | :? InvalidDataException ->
                () // Shell integration is optional, including on a read-only home.
        let body = StackPanel(Spacing = 10.)
        body.Children.Add(heading "Рабочий стол" "Desktop")
        let create = button "Создать ярлык на рабочем столе" "Create desktop shortcut"
        let hint = label "Ярлык и пункт меню будут открывать Relaydo из текущей папки. После перемещения программы создайте ярлык заново."
                         "The shortcut and menu entry open Relaydo from this folder. Recreate the shortcut if you move the app."
        hint.Classes.Add "muted"
        let status = TextBlock(TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false)
        let mutable message = fun () -> ""
        translate status (fun () -> status.Text <- message ())
        create.Click.Add(fun _ ->
            create.IsEnabled <- false
            task {
                try
                    use icon = AssetLoader.Open(Uri "avares://Relaydo.UI/Assets/Icon.png")
                    let! installed = Task.Run(fun () -> LinuxShortcut.Install(path, profile, icon))
                    message <- fun () ->
                        Locale.Text($"Ярлык создан. Если Ubuntu попросит подтверждение, нажмите правой кнопкой на ярлык и выберите «Разрешить запуск».\n{installed}",
                                    $"Shortcut created. If prompted by Ubuntu, right-click the shortcut and choose “Allow Launching”.\n{installed}")
                with
                | :? DirectoryNotFoundException ->
                    message <- fun () -> Locale.Text("Папка рабочего стола отключена или недоступна.", "The desktop folder is disabled or unavailable.")
                | :? IOException as ex when ex.Message = "Relaydo.desktop" ->
                    message <- fun () -> Locale.Text("На рабочем столе уже есть другой файл Relaydo.desktop. Переименуйте его и повторите попытку.",
                                                    "A different Relaydo.desktop file already exists. Rename it and try again.")
                | _ -> message <- fun () -> Locale.Text("Не удалось создать ярлык. Проверьте права на запись.", "Could not create the shortcut. Check folder permissions.")
                status.Text <- message ()
                status.IsVisible <- true
                create.IsEnabled <- true
            } |> ignore)
        body.Children.Add hint
        body.Children.Add create
        body.Children.Add status
        window.AddDesktopTools(card body)

    let addSharing (window: MainWindow) (desktop: RemoteDesktopService option) =
        let body = StackPanel(Spacing = 8.)
        body.Children.Add(heading "Удалённый рабочий стол" "Remote Desktop")
        let wayland = RemoteDesktopHost.isWayland ()
        let hint =
            match desktop with
            | None ->
                label "Плагин Remote Desktop выключен. Включите его в разделе «Плагины» и перезапустите Relaydo."
                      "Remote Desktop is off. Enable it in Plugins and restart Relaydo."
            | Some service when not service.CanShare ->
                body.Children.Add(label "Можно подключаться к другим устройствам. Показ экрана этого ПК недоступен."
                                        "You can connect to other devices. This PC cannot share its screen.")
                if not wayland then
                    label "Проверьте сеанс X11 и библиотеки X11." "Check your X11 session and libraries."
                else
                    match WaylandDesktop.Status with
                    | WaylandStatus.MediaUnavailable ->
                        label "Wayland · недоступен видеозахват. Проверьте gstreamer1.0-pipewire и gstreamer1.0-plugins-base, затем перезапустите Relaydo."
                              "Wayland · video capture unavailable. Check gstreamer1.0-pipewire and gstreamer1.0-plugins-base, then restart Relaydo."
                    | WaylandStatus.NoMonitor ->
                        label "Wayland · системный портал не поддерживает показ монитора." "Wayland · the desktop portal cannot share a monitor."
                    | _ ->
                        label "Wayland · системный портал ScreenCast не ответил. Проверьте xdg-desktop-portal и портал вашей среды, затем перезапустите Relaydo."
                              "Wayland · the ScreenCast portal did not respond. Check xdg-desktop-portal and the portal for your desktop environment, then restart Relaydo."
            | Some service when not service.CanHostControl ->
                label "Для этого экрана доступен только просмотр. Управление мышью и клавиатурой в этом сеансе недоступно."
                      "This screen is view only. Mouse and keyboard control is unavailable in this session."
            | Some _ when wayland ->
                label "Wayland · при входящем подключении выберите экран и подтвердите доступ в системном диалоге Ubuntu. Права каждого устройства можно изменить в его карточке."
                      "Wayland · choose a screen and confirm access in the Ubuntu system dialog for each connection. Manage permissions on the device page."
            | Some _ ->
                label "X11 · можно показывать основной экран и разрешать управление. Настройте права в карточке нужного устройства."
                      "X11 · you can share your main screen and allow remote control. Manage permissions on the device page."
        hint.Classes.Add "muted"
        body.Children.Add hint
        window.AddDesktopTools(card body)
