namespace Relaydo.Desktop

open System
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Layout
open Relaydo.Core
open Relaydo.Platform.Desktop.Windows
open Relaydo.Views

module UpdateControls =
    let attach (window: MainWindow) (updater: WindowsUpdates) executable (settings: SettingsStore) onInstalled =
        let check = Button(Content = "Проверить обновления")
        let download = Button(IsVisible = false)
        Automation.AutomationProperties.SetName(download, "Скачать и перезапустить")
        let currentVersion = updater.CurrentVersion
        let prereleases = CheckBox(Content = "Получать предрелизы", IsChecked = Nullable(settings.GetBool(SettingKeys.IncludePrereleases, false)))
        let status = TextBlock(Text = $"Версия {currentVersion}", VerticalAlignment = VerticalAlignment.Center)
        let bar = WrapPanel(Margin = Thickness(12, 4), ItemSpacing = 8, LineSpacing = 4)
        bar.Children.Add(check)
        bar.Children.Add(download)
        bar.Children.Add(prereleases)
        bar.Children.Add(status)
        window.AddDesktopTools(bar)

        let mutable available: WindowsUpdate option = None
        let mutable installInProgress = false
        let mutable closing = false
        let mutable restoring = false

        prereleases.IsCheckedChanged.Add(fun _ ->
            if not restoring then
                available <- None
                download.IsVisible <- false
                status.Text <- $"Версия {currentVersion}"
                let previous = settings.GetBool(SettingKeys.IncludePrereleases, false)
                try settings.SetBool(SettingKeys.IncludePrereleases, prereleases.IsChecked.GetValueOrDefault())
                with ex ->
                    restoring <- true
                    prereleases.IsChecked <- Nullable previous
                    restoring <- false
                    status.Text <- ex.Message)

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
                        status.Text <- "Превышено время ожидания обновления."
                    | ex ->
                        status.Text <- $"Ошибка обновления — {ex.Message}"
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
            status.Text <- "Проверка обновлений…"
            run (fun cancellationToken ->
                task {
                        let! update = updater.CheckAsync(prereleases.IsChecked.GetValueOrDefault(), cancellationToken)
                    if not closing then
                        match Option.ofObj update with
                        | None -> status.Text <- "Установлена последняя версия."
                        | Some release ->
                            available <- Some release
                            status.Text <- $"Доступна версия {release.Version}."
                            download.Content <- "Скачать и перезапустить"
                            download.IsVisible <- true
                }))

        download.Click.Add(fun _ ->
            available |> Option.iter (fun update ->
                installInProgress <- true
                status.Text <- "Загрузка и проверка обновления…"
                run (fun cancellationToken ->
                    task {
                        try
                            do! updater.InstallAsync(update, executable, cancellationToken)
                        finally
                            installInProgress <- false
                        onInstalled ()
                    })))
