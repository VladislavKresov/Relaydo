namespace Relaydo.Desktop

open System
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop.Windows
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

    let attach (window: MainWindow) (updater: WindowsUpdates) executable (settings: SettingsStore) onInstalled =
        let check = button "Проверить обновления" "Check for updates"
        let download = button "Скачать и перезапустить" "Download and restart"
        download.IsVisible <- false
        download.Classes.Add "primary"
        translate download (fun () ->
            Automation.AutomationProperties.SetName(download, Locale.Text("Скачать и перезапустить","Download and restart")))
        let currentVersion = updater.CurrentVersion
        let prereleases = CheckBox(IsChecked = Nullable(settings.GetBool(SettingKeys.IncludePrereleases, false)))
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
        panel.Children.Add prereleases
        panel.Children.Add bar
        window.AddDesktopTools(card panel)

        let mutable available: WindowsUpdate option = None
        let mutable installInProgress = false
        let mutable closing = false
        let mutable restoring = false

        prereleases.IsCheckedChanged.Add(fun _ ->
            if not restoring then
                available <- None
                download.IsVisible <- false
                report current
                let previous = settings.GetBool(SettingKeys.IncludePrereleases, false)
                try settings.SetBool(SettingKeys.IncludePrereleases, prereleases.IsChecked.GetValueOrDefault())
                with ex ->
                    restoring <- true
                    prereleases.IsChecked <- Nullable previous
                    restoring <- false
                    let reason = ex.Message
                    report (fun () -> LocalText.error reason))

        let run (operation: CancellationToken -> Threading.Tasks.Task<unit>) =
            task {
                check.IsEnabled <- false
                download.IsEnabled <- false
                prereleases.IsEnabled <- false
                use timeout = new CancellationTokenSource(TimeSpan.FromMinutes 5.0)
                try
                    try
                        do! operation timeout.Token
                    with
                    | :? OperationCanceledException ->
                        report (fun () -> Locale.Text("Превышено время ожидания обновления.","The update timed out."))
                    | ex ->
                        let reason = ex.Message
                        report (fun () -> Locale.Text("Ошибка обновления. ","Update failed. ") + LocalText.error reason)
                finally
                    if not closing then
                        check.IsEnabled <- true
                        download.IsEnabled <- true
                        prereleases.IsEnabled <- true
            }
            |> ignore

        window.Closing.Add(fun e -> if installInProgress then e.Cancel <- true)
        window.Closed.Add(fun _ -> closing <- true)

        check.Click.Add(fun _ ->
            available <- None
            download.IsVisible <- false
            report (fun () -> Locale.Text("Проверка обновлений…","Checking for updates…"))
            run (fun cancellationToken ->
                task {
                    let! update = updater.CheckAsync(prereleases.IsChecked.GetValueOrDefault(), cancellationToken)
                    if not closing then
                        match Option.ofObj update with
                        | None -> report (fun () -> Locale.Text("Установлена последняя версия.","Relaydo is up to date."))
                        | Some release ->
                            available <- Some release
                            report (fun () -> Locale.Text($"Доступна версия {release.Version}.",$"Version {release.Version} is available."))
                            download.IsVisible <- true
                }))

        download.Click.Add(fun _ ->
            available |> Option.iter (fun update ->
                installInProgress <- true
                report (fun () -> Locale.Text("Загрузка и проверка обновления…","Downloading and verifying the update…"))
                run (fun cancellationToken ->
                    task {
                        try
                            do! updater.InstallAsync(update, executable, cancellationToken)
                        finally
                            installInProgress <- false
                        onInstalled ()
                    })))
