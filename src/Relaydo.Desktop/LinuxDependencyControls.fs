namespace Relaydo.Desktop

open System
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Media
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop.Linux
open Relaydo.Views

module internal LinuxDependencyControls =
    open DesktopStyle

    let private summary state =
        match state with
        | DependencyState.Ready ->
            Locale.Text("Пакеты установлены.", "Packages are installed.")
        | DependencyState.Missing ->
            Locale.Text("Установите недостающие компоненты экрана, звука и видео. Система запросит подтверждение.",
                        "Install missing screen, audio and video components. Your system will ask for approval.")
        | DependencyState.Unsupported ->
            Locale.Text("Автоматическая установка доступна в Ubuntu и совместимых системах с APT.",
                        "Automatic installation is available on Ubuntu and compatible APT systems.")
        | DependencyState.NoAgent ->
            Locale.Text("Для установки нужен pkexec. Установите его через менеджер пакетов и повторите проверку.",
                        "Install pkexec in your system package manager, then check again.")
        | DependencyState.Cancelled ->
            Locale.Text("Установка отменена.", "Installation cancelled.")
        | DependencyState.Denied ->
            Locale.Text("Система не подтвердила доступ. Проверьте права администратора и службу polkit.",
                        "Authorization failed. Check administrator access and the polkit authentication agent.")
        | DependencyState.Busy ->
            Locale.Text("Менеджер пакетов занят. Повторите попытку после завершения другой установки.",
                        "The package manager is busy. Retry when the other installation finishes.")
        | DependencyState.Unavailable ->
            Locale.Text("Проверьте источники приложений и обновите список пакетов в менеджере обновлений Ubuntu.",
                        "Check your software sources and refresh the package list in Ubuntu Software Updater.")
        | _ ->
            Locale.Text("Установка не завершена. Проверьте сеть и обновите список пакетов в менеджере обновлений Ubuntu.",
                        "Installation did not finish. Check your connection and refresh packages in Ubuntu Software Updater.")

    let attach (window: MainWindow) (body: StackPanel) wayland (desktop: RemoteDesktopService option) restart =
        let dependencies = LinuxDependencies(wayland)
        let install = button "Установить зависимости" "Install dependencies"
        let check = button "Проверить снова" "Check again"
        let relaunch = button "Перезапустить Relaydo" "Restart Relaydo"
        let status = TextBlock(TextWrapping = TextWrapping.Wrap)
        let details = TextBlock(TextWrapping = TextWrapping.Wrap)
        let missing = TextBlock(TextWrapping = TextWrapping.Wrap)
        let progress = ProgressBar(IsIndeterminate = true, Height = 4., IsVisible = false)
        let actions = WrapPanel(ItemSpacing = 8., LineSpacing = 6.)
        let prompt = label "Перезапустите Relaydo, чтобы применить изменения. Активные соединения прервутся."
                           "Restart Relaydo to load the changes. Active connections will close."
        for control in [details; missing; prompt] do
            control.Classes.Add "muted"
            control.IsVisible <- false
        for action in [install; relaunch] do
            action.Classes.Add "primary"
            action.IsVisible <- false
        actions.Children.Add install
        actions.Children.Add relaunch
        actions.Children.Add check
        for item in ([status; details; missing; progress; prompt; actions] : Control list) do body.Children.Add item
        let mutable message = fun () -> ""
        let mutable busy = false
        let mutable installing = false
        let mutable changed = false
        let mutable closed = false
        let mutable checkedOnce = false
        let mutable unavailable = ""
        let mutable names = ""
        let render () =
            status.Text <- message ()
            details.IsVisible <- names <> ""
            details.Text <- Locale.Text("К установке · ", "To install · ") + names
            missing.IsVisible <- unavailable <> ""
            missing.Text <- Locale.Text("Нет в источниках APT · ", "Unavailable from APT · ") + unavailable
            prompt.IsVisible <- changed
            relaunch.IsVisible <- changed && Option.isSome restart
        translate status render
        let remoteControl () = desktop |> Option.exists _.UnderControl
        let localOnly () =
            message <- fun () -> Locale.Text("Сначала завершите удалённое управление этим ПК.",
                                             "End remote control of this PC first.")
            render ()
        let run installNow =
            if not busy && not closed then
                if installNow && remoteControl () then localOnly ()
                else
                    busy <- true
                    installing <- installNow
                    check.IsEnabled <- false
                    install.IsEnabled <- false
                    relaunch.IsEnabled <- false
                    progress.IsVisible <- true
                    message <- fun () ->
                        if installNow then Locale.Text("Ожидаем подтверждения и установки пакетов…","Waiting for approval and package installation…")
                        else Locale.Text("Проверяем пакеты…","Checking packages…")
                    render ()
                    task {
                        try
                            try
                                // No remote input while the system authentication UI is open.
                                use pause =
                                    if installNow then desktop |> Option.map _.PauseInput() |> Option.toObj
                                    else null
                                let! result =
                                    if installNow then dependencies.InstallAsync()
                                    else dependencies.CheckAsync()
                                if not closed then
                                    names <- String.Join(", ", result.Missing)
                                    unavailable <- String.Join(", ", result.Unavailable)
                                    changed <- changed || result.Changed
                                    install.IsVisible <- names <> "" && result.State <> DependencyState.NoAgent
                                    message <- fun () -> summary result.State
                            with _ ->
                                message <- fun () ->
                                    if installNow then summary DependencyState.Failed
                                    else Locale.Text("Не удалось проверить пакеты. Повторите попытку.","Unable to check packages. Try again.")
                        finally
                            busy <- false
                            installing <- false
                            if not closed then
                                check.IsEnabled <- true
                                install.IsEnabled <- true
                                relaunch.IsEnabled <- true
                                progress.IsVisible <- false
                                render ()
                    } |> ignore
        window.Closed.Add(fun _ -> closed <- true)
        window.Closing.Add(fun e -> if installing && e.CloseReason = WindowCloseReason.WindowClosing then e.Cancel <- true)
        check.Click.Add(fun _ -> run false)
        install.Click.Add(fun _ -> run true)
        relaunch.Click.Add(fun _ ->
            if remoteControl () then localOnly ()
            elif not busy then restart |> Option.iter (fun restartApp -> restartApp ()))
        // The Settings tab is created lazily. Never ask for elevation when it opens.
        status.AttachedToVisualTree.Add(fun _ ->
            if not checkedOnce then
                checkedOnce <- true
                run false)
