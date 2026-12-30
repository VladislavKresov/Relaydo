namespace Relaydo.Desktop

open System
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop
open Relaydo.ViewModels
open Relaydo.Views

module internal DesktopStyle =
    // A package can be added, removed or rescanned. Only its visible controls
    // should stay subscribed when a user changes languages.
    let translate (control: Control) refresh =
        let mutable active: IDisposable option = None
        let detach () =
            active |> Option.iter _.Dispose()
            active <- None
        refresh ()
        control.AttachedToVisualTree.Add(fun _ ->
            detach ()
            refresh ()
            active <- Some(Observable.subscribe refresh Locale.Changed))
        control.DetachedFromVisualTree.Add(fun _ -> detach ())

    let button ru en =
        let item = Button()
        translate item (fun () -> item.Content <- Locale.Text(ru,en))
        item

    let label ru en =
        let item = TextBlock(TextWrapping = TextWrapping.Wrap)
        translate item (fun () -> item.Text <- Locale.Text(ru,en))
        item

    let heading ru en =
        let title = label ru en
        title.FontWeight <- FontWeight.SemiBold
        title.FontSize <- 16.
        title

    let card content =
        let box = Border(Child = content)
        box.Classes.Add "card"
        box

module UpdateControls =
    open DesktopStyle

    let attach (window: MainWindow) (updater: DesktopUpdates<'T>) executable (settings: SettingsStore) onInstalled =
        let check = button "Проверить обновления" "Check for updates"
        let download = button "Скачать и перезапустить" "Download and restart"
        download.IsVisible <- false
        download.Classes.Add "primary"
        translate download (fun () ->
            Automation.AutomationProperties.SetName(download, Locale.Text("Скачать и перезапустить","Download and restart")))
        let currentVersion = updater.CurrentVersion
        let linux = OperatingSystem.IsLinux()
        let includePreview = linux && currentVersion.Contains('-')
        let autoKey = "desktop.checkUpdatesOnStartup"
        let automatic = CheckBox(IsChecked = Nullable(settings.GetBool(autoKey, true)))
        translate automatic (fun () -> automatic.Content <- Locale.Text("Проверять обновления при запуске", "Check for updates at startup"))
        let prereleases = CheckBox(IsChecked = Nullable(settings.GetBool(SettingKeys.IncludePrereleases, includePreview)))
        translate prereleases (fun () -> prereleases.Content <- Locale.Text("Получать предрелизы","Include prereleases"))
        let status = TextBlock(TextWrapping = TextWrapping.Wrap)
        status.Classes.Add "muted"
        let current () = Locale.Text($"Версия {currentVersion}",$"Version {currentVersion}")
        let mutable message = current
        translate status (fun () -> status.Text <- message ())
        let report text =
            message <- text
            status.Text <- message ()
        let bar = WrapPanel(ItemSpacing = 8., LineSpacing = 6.)
        bar.Children.Add check
        bar.Children.Add download
        let panel = StackPanel(Spacing = 8.)
        panel.Children.Add(heading "Обновления Relaydo" "Relaydo updates")
        panel.Children.Add status
        if linux then panel.Children.Add automatic
        panel.Children.Add prereleases
        panel.Children.Add bar
        window.AddDesktopTools(card panel)

        let mutable available: 'T option = None
        let mutable startup: CancellationTokenSource option = None
        let mutable announcement = ""
        let mutable installInProgress = false
        let mutable closing = false
        let mutable restoring = false

        let clearAnnouncement () =
            match window.DataContext with
            | :? MainViewModel as vm when announcement <> "" && vm.StatusMessage = announcement -> vm.StatusMessage <- ""
            | _ -> ()
            announcement <- ""

        let reset () =
            clearAnnouncement ()
            available <- None
            download.IsVisible <- false

        let save (box: CheckBox) key fallback changed =
            box.IsCheckedChanged.Add(fun _ ->
                if not restoring then
                    let previous = settings.GetBool(key, fallback)
                    let selected = box.IsChecked.GetValueOrDefault()
                    try
                        settings.SetBool(key, selected)
                        changed selected
                    with ex ->
                        restoring <- true
                        box.IsChecked <- Nullable previous
                        restoring <- false
                        let reason = ex.Message
                        report (fun () -> LocalText.error reason))
        save prereleases SettingKeys.IncludePrereleases includePreview (fun _ -> reset (); report current)
        if linux then
            save automatic autoKey true (fun enabled ->
                if not enabled then startup |> Option.iter _.Cancel())

        let run background (operation: CancellationToken -> Threading.Tasks.Task<unit>) =
            task {
                check.IsEnabled <- false
                download.IsEnabled <- false
                prereleases.IsEnabled <- false
                let limit = if background then TimeSpan.FromSeconds 25.0 else TimeSpan.FromMinutes 5.0
                use timeout = new CancellationTokenSource(limit)
                if background then startup <- Some timeout
                try
                    try
                        do! operation timeout.Token
                    with
                    | _ when closing -> ()
                    | :? OperationCanceledException when background && not (automatic.IsChecked.GetValueOrDefault()) -> report current
                    | :? OperationCanceledException ->
                        report (fun () -> Locale.Text("Превышено время ожидания обновления.","The update timed out."))
                    | :? IO.InvalidDataException ->
                        report (fun () -> Locale.Text("Не удалось проверить пакет обновления.", "Could not verify the update package."))
                    | :? UnauthorizedAccessException when linux ->
                        report (fun () -> Locale.Text("Нет доступа к папке Relaydo. Переместите приложение в домашнюю папку и повторите обновление.",
                                                      "Relaydo cannot write to its folder. Move the app to your home directory and retry."))
                    | ex ->
                        let reason = ex.Message
                        report (fun () -> Locale.Text("Ошибка обновления. ","Update failed. ") + LocalText.error reason)
                finally
                    startup <- None
                    if not closing then
                        check.IsEnabled <- true
                        download.IsEnabled <- true
                        prereleases.IsEnabled <- true
            }
            |> ignore

        window.Closing.Add(fun e -> if installInProgress then e.Cancel <- true)
        window.Closed.Add(fun _ ->
            closing <- true
            startup |> Option.iter _.Cancel())

        let checkNow background =
            reset ()
            report (fun () -> Locale.Text("Проверка обновлений…","Checking for updates…"))
            run background (fun cancellationToken ->
                task {
                    let! update = updater.CheckAsync(prereleases.IsChecked.GetValueOrDefault(), cancellationToken)
                    cancellationToken.ThrowIfCancellationRequested()
                    if not closing then
                        match Option.ofObj update with
                        | None -> report (fun () -> Locale.Text("Установлена последняя версия.","Relaydo is up to date."))
                        | Some release ->
                            available <- Some release
                            report (fun () -> Locale.Text($"Доступна версия {release.Version}.",$"Version {release.Version} is available."))
                            download.IsVisible <- true
                            if background then
                                match window.DataContext with
                                | :? MainViewModel as vm when String.IsNullOrEmpty vm.StatusMessage ->
                                    announcement <- Locale.Text($"Доступна Relaydo {release.Version}. Для установки откройте «Настройки».",
                                                                $"Relaydo {release.Version} is available. Open Settings to install it.")
                                    vm.StatusMessage <- announcement
                                | _ -> ()
                })

        check.Click.Add(fun _ -> checkNow false)
        if linux then
            window.Opened.Add(fun _ ->
                if automatic.IsChecked.GetValueOrDefault() then checkNow true)

        // Only this explicit action may download, replace the executable and restart.
        download.Click.Add(fun _ ->
            available |> Option.iter (fun update ->
                installInProgress <- true
                report (fun () -> Locale.Text("Загрузка и проверка обновления…","Downloading and verifying the update…"))
                run false (fun cancellationToken ->
                    task {
                        try
                            do! updater.InstallAsync(update, executable, cancellationToken)
                        finally
                            installInProgress <- false
                        onInstalled ()
                    })))
