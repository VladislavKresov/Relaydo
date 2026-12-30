namespace Relaydo.Desktop

open System
open System.IO
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Platform
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop.Linux
open Relaydo.Views

module internal LinuxDesktop =
    open DesktopStyle

    let addShortcut (window: MainWindow) (path: string) (profile: string | null) =
        let body = StackPanel(Spacing = 10.)
        body.Children.Add(heading "Рабочий стол" "Desktop")
        let create = button "Создать ярлык на рабочем столе" "Create desktop shortcut"
        let hint = label "Ярлык откроет Relaydo из текущей папки. Если переместите приложение, создайте ярлык заново."
                         "The shortcut opens Relaydo from this folder. Create it again if you move the app."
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

    let addSharing (window: MainWindow) (service: RemoteDesktopService) =
        let body = StackPanel(Spacing = 8.)
        body.Children.Add(heading "Удалённый рабочий стол" "Remote Desktop")
        let wayland = RemoteDesktopHost.isWayland ()
        let hint =
            if not service.CanShare then
                if wayland then
                    label "Wayland · показ недоступен. Проверьте системный портал, PipeWire и пакеты gstreamer1.0-pipewire и gstreamer1.0-plugins-base. После установки перезапустите Relaydo."
                          "Wayland · sharing unavailable. Check the system portal, PipeWire, gstreamer1.0-pipewire and gstreamer1.0-plugins-base. Restart Relaydo after installation."
                else
                    label "Показ экрана недоступен. Проверьте сеанс X11 и библиотеки X11." "Screen sharing unavailable. Check your X11 session and libraries."
            elif not service.CanHostControl then
                label "Доступен только просмотр. Управление мышью и клавиатурой в этом сеансе недоступно."
                      "View only. Mouse and keyboard control is unavailable in this session."
            elif wayland then
                label "Wayland · при входящем подключении выберите экран и подтвердите доступ в системном диалоге Ubuntu. Права каждого устройства можно изменить в его карточке."
                      "Wayland · choose a screen and confirm access in the Ubuntu system dialog for each connection. Manage permissions on the device page."
            else
                label "X11 · можно показывать основной экран и разрешать управление. Настройте права в карточке нужного устройства."
                      "X11 · you can share your main screen and allow remote control. Manage permissions on the device page."
        hint.Classes.Add "muted"
        body.Children.Add hint
        window.AddDesktopTools(card body)