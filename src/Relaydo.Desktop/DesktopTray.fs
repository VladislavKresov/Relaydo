namespace Relaydo.Desktop

open System
open Avalonia
open Avalonia.Controls
open Relaydo
open Relaydo.Views

module internal DesktopTray =
    let show (window: MainWindow) =
        window.ShowInTaskbar <- true
        window.ShowActivated <- true
        if not window.IsVisible then window.Show()
        if window.WindowState = WindowState.Minimized then window.WindowState <- WindowState.Normal
        window.Activate()

    let attach (window: MainWindow) (show: unit -> unit) (close: unit -> unit) =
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
        window.Closed.Add(fun _ ->
            language.Dispose()
            tray.Dispose())