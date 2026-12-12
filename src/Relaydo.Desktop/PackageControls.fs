namespace Relaydo.Desktop

open System
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Relaydo.Platform.Desktop
open Relaydo.Views

module PackageControls =
    let attach (window: MainWindow) (manager: PackageManager) =
        let panel = StackPanel(Spacing = 8.)
        let toolbar = WrapPanel(ItemSpacing = 8., LineSpacing = 4.)
        let openFolder = Button(Content = "Открыть папку каталога")
        let scan = Button(Content = "Обновить список")
        let status = TextBlock(TextWrapping = TextWrapping.Wrap)
        let rows = StackPanel(Spacing = 10.)
        toolbar.Children.Add openFolder
        toolbar.Children.Add scan
        panel.Children.Add(TextBlock(Text = "Каталог расширений", FontWeight = FontWeight.SemiBold))
        panel.Children.Add(TextBlock(Text = "Добавьте пакеты .relaydo в папку каталога. Установленные сервисы запускаются при старте Relaydo с правами вашего пользователя.", TextWrapping = TextWrapping.Wrap))
        let address = TextBox(PlaceholderText = "HTTPS-адрес каталога расширений")
        let fetch = Button(Content = "Загрузить каталог")
        let offers = StackPanel(Spacing = 6.)
        panel.Children.Add address
        panel.Children.Add fetch
        panel.Children.Add offers
        panel.Children.Add toolbar
        panel.Children.Add status
        panel.Children.Add rows
        window.AddPackageTools panel

        let rec reload (message: string) =
            task {
                panel.IsEnabled <- false
                try
                    try
                        let! installed, catalog, errors =
                            Task.Run(fun () ->
                                let rejected = ResizeArray<string>()
                                let reject = Action<string>(rejected.Add)
                                manager.Scan(true, reject), manager.Scan(false, reject), String.Join(", ", rejected))
                        rows.Children.Clear()
                        status.Text <- if errors = "" then message else message + " Отклонены пакеты — " + errors
                        for entry in Array.append installed catalog do
                            let pkg = entry.Package
                            let previous = installed |> Array.tryFind (fun old -> old.Package.Id = pkg.Id)
                            let update = previous |> Option.exists (fun old ->
                                old.Package.Publisher = pkg.Publisher && old.Package.Version < pkg.Version)
                            let conflict = not entry.Installed && (previous |> Option.exists (fun old -> old.Package.Publisher <> pkg.Publisher))
                            if conflict then
                                status.Text <- (status.Text |> Option.ofObj |> Option.defaultValue "") + $" Отклонена смена издателя {pkg.Id}."
                            elif entry.Installed || previous.IsNone || update then
                                let row = StackPanel(Spacing = 5.)
                                let label = if entry.Installed then "Установлено" elif update then "Обновление" else "Доступно"
                                row.Children.Add(TextBlock(Text = $"{pkg.Id} · {pkg.Version} · {label}", TextWrapping = TextWrapping.Wrap))
                                row.Children.Add(SelectableTextBlock(Text = pkg.Publisher, TextWrapping = TextWrapping.Wrap))
                                let confirm = TextBox(PlaceholderText = "Введите SHA-256 ключа из доверенного источника")
                                if previous.IsNone then row.Children.Add confirm
                                let title = if entry.Installed then "Удалить" elif update then "Обновить" else "Установить"
                                let apply = Button(Content = title, HorizontalAlignment = HorizontalAlignment.Left)
                                row.Children.Add apply
                                rows.Children.Add row
                                apply.Click.Add(fun _ ->
                                    let fingerprint =
                                        match previous with
                                        | Some old -> old.Package.Publisher
                                        | None -> confirm.Text |> Option.ofObj |> Option.defaultValue ""
                                    task {
                                        panel.IsEnabled <- false
                                        try
                                            do! Task.Run(fun () ->
                                                if entry.Installed then manager.Uninstall entry
                                                else manager.Install(entry, fingerprint))
                                            do! reload "Изменения сохранены. Перезапустите Relaydo."
                                        with ex ->
                                            status.Text <- ex.Message
                                            panel.IsEnabled <- true
                                    } |> ignore)
                    with ex -> status.Text <- ex.Message
                finally
                    panel.IsEnabled <- true
            }
        fetch.Click.Add(fun _ ->
            task {
                panel.IsEnabled <- false
                offers.Children.Clear()
                try
                    try
                        let! items = PackageFeed.FetchAsync(address.Text |> Option.ofObj |> Option.defaultValue "")
                        status.Text <- $"Доступно пакетов для этой системы — {items.Length}"
                        for item in items do
                            let download = Button(Content = $"Скачать {item.Id} {item.Version} · {item.Download.Host}")
                            offers.Children.Add download
                            download.Click.Add(fun _ ->
                                task {
                                    panel.IsEnabled <- false
                                    status.Text <- "Загрузка и проверка подписи…"
                                    try
                                        do! PackageFeed.DownloadAsync(item, manager.Catalog)
                                        do! reload "Пакет добавлен в локальный каталог."
                                    with ex ->
                                        status.Text <- ex.Message
                                        panel.IsEnabled <- true
                                } |> ignore)
                    with ex -> status.Text <- ex.Message
                finally
                    panel.IsEnabled <- true
            } |> ignore)
        openFolder.Click.Add(fun _ ->
            try manager.OpenCatalog()
            with ex -> status.Text <- ex.Message)
        scan.Click.Add(fun _ -> reload "" |> ignore)
        reload "" |> ignore
