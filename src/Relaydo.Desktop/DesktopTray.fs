namespace Relaydo.Desktop

open System
open Avalonia
open Avalonia.Controls
open Relaydo
open Relaydo.Views
open Relaydo.Core
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Threading

module internal DesktopTray =
    let show (window: MainWindow) =
        window.ShowInTaskbar <- true
        window.ShowActivated <- true
        if not window.IsVisible then window.Show()
        if window.WindowState = WindowState.Minimized then window.WindowState <- WindowState.Normal
        window.Activate()

    let notifications (window: MainWindow) (show: unit -> unit) send =
        match AppRuntime.Current with
        | null -> ()
        | runtime ->
            let subscription = runtime.Notifications.Received.Subscribe(fun notice ->
                Dispatcher.UIThread.Post(fun () ->
                    let alive () = notice.Ended |> Option.ofObj |> Option.forall (fun ended -> not ended.IsCompleted)
                    if not window.IsActive && alive () && (not notice.AutoApproved || OperatingSystem.IsLinux()) then
                        let title =
                            match notice.Kind with
                            | NotificationKind.Message -> Locale.Text("Новое сообщение","New message")
                            | NotificationKind.Pairing -> Locale.Text("Запрос на сопряжение","Pairing request")
                            | NotificationKind.Desktop -> Locale.Text("Запрос удалённого доступа","Remote Desktop request")
                            | _ -> Locale.Text("Запрос доступа","Access request")
                        let activate = Action(fun () ->
                            Dispatcher.UIThread.Post(fun () ->
                                if alive () then
                                    match (nonNull Application.Current).ApplicationLifetime with
                                    | :? IClassicDesktopStyleApplicationLifetime as lifetime when
                                        notice.Kind = NotificationKind.Desktop || notice.Kind = NotificationKind.Access ->
                                        match lifetime.Windows |> Seq.tryFind (fun w -> obj.ReferenceEquals(w.Tag,notice.Ended)) with
                                        | Some prompt -> prompt.Activate()
                                        | None -> show ()
                                    | _ ->
                                        show ()
                                        runtime.Notifications.Open(notice.Kind,notice.DeviceId)))
                        send notice ("Relaydo · " + title) activate))
            window.Closed.Add(fun _ -> subscription.Dispose())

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