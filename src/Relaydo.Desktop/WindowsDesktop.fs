namespace Relaydo.Desktop

open System
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Threading
open Relaydo
open Relaydo.Core
open Relaydo.ViewModels
open Relaydo.Platform.Desktop.Windows
open Relaydo.Views

module WindowsDesktop =
    open DesktopStyle
    let attach (window: MainWindow) (settings: SettingsStore) executable startHidden (activation: EventWaitHandle | null) =
        let mutable allowClose = false
        let close () =
            allowClose <- true
            try window.Close()
            finally allowClose <- false

        let show () =
            window.ShowInTaskbar <- true
            window.ShowActivated <- true
            window.Show()
            if window.WindowState = WindowState.Minimized then window.WindowState <- WindowState.Normal
            window.Activate()

        let tray = new TrayIcon(ToolTipText = "Relaydo", Icon = window.Icon)
        let menu = NativeMenu()
        let showItem = NativeMenuItem()
        let exitItem = NativeMenuItem()
        let localizeTray () =
            showItem.Header <- Locale.Text("Открыть Relaydo","Open Relaydo")
            exitItem.Header <- Locale.Text("Выход","Quit")
        localizeTray ()
        let language = Observable.subscribe localizeTray Locale.Changed
        showItem.Click.Add(fun _ -> show ())
        exitItem.Click.Add(fun _ -> close ())
        menu.Items.Add(showItem)
        menu.Items.Add(NativeMenuItemSeparator())
        menu.Items.Add(exitItem)
        tray.Menu <- menu
        tray.Clicked.Add(fun _ -> show ())
        let icons = TrayIcons()
        icons.Add tray
        TrayIcon.SetIcons(nonNull Application.Current, icons)
        tray.IsVisible <- true

        window.Closing.Add(fun e ->
            if not e.Cancel && not allowClose && e.CloseReason = WindowCloseReason.WindowClosing
               && settings.GetBool(SettingKeys.CloseToTray, true) then
                e.Cancel <- true
                window.Hide())

        if startHidden then
            let mutable hideFirstOpen = true
            window.ShowActivated <- false
            window.ShowInTaskbar <- false
            window.Opened.Add(fun _ ->
                if hideFirstOpen then
                    hideFirstOpen <- false
                    window.Hide())

        let activationWait =
            match activation with
            | null -> None
            | handle ->
                Some(ThreadPool.RegisterWaitForSingleObject(
                    handle, WaitOrTimerCallback(fun _ _ -> Dispatcher.UIThread.Post(Action show)), null, Timeout.Infinite, false))
        window.Closed.Add(fun _ ->
            activationWait |> Option.iter (fun wait -> wait.Unregister(null) |> ignore)
            language.Dispose()
            tray.Dispose())

        let bar = StackPanel(Spacing = 6.)
        bar.Children.Add(heading "Запуск и закрытие" "Startup and closing")
        let error = TextBlock(TextWrapping = Media.TextWrapping.Wrap, IsVisible = false)
        let addSetting ru en key onChanged =
            let option = CheckBox(IsChecked = Nullable(settings.GetBool(key, true)))
            translate option (fun () -> option.Content <- Locale.Text(ru,en))
            let mutable reverting = false
            option.IsCheckedChanged.Add(fun _ ->
                if not reverting then
                    let previous = settings.GetBool(key, true)
                    let selected = option.IsChecked.GetValueOrDefault()
                    try
                        onChanged selected
                        try settings.SetBool(key, selected)
                        with _ ->
                            onChanged previous
                            reraise ()
                        error.IsVisible <- false
                    with ex ->
                        reverting <- true
                        option.IsChecked <- Nullable previous
                        reverting <- false
                        error.Text <- LocalText.error ex.Message
                        error.IsVisible <- true)
            bar.Children.Add option

        match executable with
        | Some path ->
            let register enabled =
                if OperatingSystem.IsWindows() then WindowsStartup.SetEnabled(path, enabled)
            addSetting "Запускать при входе в Windows" "Start when I sign in to Windows" SettingKeys.StartWithWindows register
            try register (settings.GetBool(SettingKeys.StartWithWindows, true))
            with ex ->
                error.Text <- Locale.Text("Автозапуск. ","Startup. ") + LocalText.error ex.Message
                error.IsVisible <- true
        | None -> ()
        addSetting "Сворачивать в трей при закрытии" "Minimize to the system tray on close" SettingKeys.CloseToTray ignore
        bar.Children.Add error
        window.AddDesktopTools(card bar)
        close
