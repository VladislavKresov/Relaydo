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
        let titleRow = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 8.)
        let refresh = Button(Content = "Проверить обновления")
        let title = TextBlock(Text = "Каталог плагинов", FontWeight = FontWeight.SemiBold, FontSize = 18., VerticalAlignment = VerticalAlignment.Center)
        Grid.SetColumn(refresh, 1)
        titleRow.Children.Add title
        titleRow.Children.Add refresh
        panel.Children.Add titleRow
        let curated = StackPanel(Spacing = 10.)
        panel.Children.Add curated
        panel.Children.Add status
        let advanced = StackPanel(Spacing = 8.)
        advanced.Children.Add(TextBlock(Text = "Для сторонних пакетов проверьте отпечаток ключа издателя. Сервисы запускаются с правами вашего пользователя.", TextWrapping = TextWrapping.Wrap))
        let address = TextBox(PlaceholderText = "HTTPS-адрес каталога расширений")
        let fetch = Button(Content = "Загрузить каталог")
        let offers = StackPanel(Spacing = 6.)
        advanced.Children.Add address
        advanced.Children.Add fetch
        advanced.Children.Add offers
        advanced.Children.Add toolbar
        advanced.Children.Add rows
        panel.Children.Add(Expander(Header = "Сторонние источники и локальные пакеты", Content = advanced, HorizontalAlignment = HorizontalAlignment.Stretch))
        panel.Children.Add(TextBlock(Text = "Встроенные плагины", Margin = Avalonia.Thickness(0.,10.,0.,0.), FontWeight = FontWeight.SemiBold, FontSize = 18.))
        let mutable items = PluginCatalog.Bundled()
        let mutable installedPackages: PackageEntry[] = [||]
        let mutable busy = false
        let mutable started = false

        let rec reload (message: string) =
            task {
                busy <- true
                panel.IsEnabled <- false
                try
                    try
                        let! installed, catalog, errors =
                            Task.Run(fun () ->
                                let rejected = ResizeArray<string>()
                                let reject = Action<string>(rejected.Add)
                                manager.Scan(true, reject), manager.Scan(false, reject), String.Join(", ", rejected))
                        installedPackages <- installed
                        renderCatalog ()
                        rows.Children.Clear()
                        status.Text <- if errors = "" then message else message + " Отклонены пакеты — " + errors
                        for entry in Array.append installed catalog |> Array.filter (fun entry ->
                            not (items |> Array.exists (fun item ->
                                item.Id = entry.Package.Id && PluginCatalog.Publisher item.Id = entry.Package.Publisher &&
                                (entry.Installed || entry.Package.Version <= item.Version)))) do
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
                    busy <- false
                    panel.IsEnabled <- true
            }
        and renderCatalog () =
            curated.Children.Clear()
            if items.Length = 0 then curated.Children.Add(TextBlock(Text = "Для этой платформы пока нет пакетов."))
            for item in items do
                let existing = installedPackages |> Array.tryFind (fun e -> e.Package.Id = item.Id)
                let conflict = existing |> Option.exists (fun e -> e.Package.Publisher <> PluginCatalog.Publisher item.Id)
                let update = existing |> Option.exists (fun e -> e.Package.Version < item.Version)
                let card = Border(CornerRadius = Avalonia.CornerRadius 14., Padding = Avalonia.Thickness 16.,
                                  Background = SolidColorBrush(Color.Parse "#135375DB"))
                let body = StackPanel(Spacing = 8.)
                let name = if item.Id = "local.ollama" then "Ollama Chat" else item.Id
                body.Children.Add(TextBlock(Text = name, FontSize = 18., FontWeight = FontWeight.Bold))
                let version =
                    match existing with
                    | Some e when conflict -> "Установлен пакет другого издателя"
                    | Some e when update -> $"Установлено {e.Package.Version}   →   {item.Version}"
                    | Some e -> $"Установлено   ·   {e.Package.Version}"
                    | None -> $"Версия {item.Version}"
                body.Children.Add(TextBlock(Text = version + "   ·   " + item.Runtime, Opacity = 0.75))
                if item.Id = "local.ollama" then
                    body.Children.Add(TextBlock(Text = "Локальные модели, навыки SKILL.md и инструменты MCP с подтверждением на ПК. После обновления плагина заново разрешите доступ устройствам. История предыдущей версии хранится отдельно.", TextWrapping = TextWrapping.Wrap))
                let buttons = WrapPanel(ItemSpacing = 8., LineSpacing = 4.)
                let operation label primary handler =
                    let button = Button(Content = (label: string))
                    if primary then button.Classes.Add "accent"
                    buttons.Children.Add button
                    button.Click.Add(fun _ ->
                        task {
                            panel.IsEnabled <- false
                            status.Text <- if primary then "Скачивание и проверка подписи…" else "Удаление…"
                            try
                                do! (handler () : Task)
                                do! reload "Готово. Перезапустите Relaydo, чтобы применить изменения."
                            with ex ->
                                status.Text <- ex.Message
                                panel.IsEnabled <- true
                        } |> ignore)
                if not conflict then
                    if existing.IsNone || update then
                        operation (if update then "Обновить" else "Установить") true (fun () -> PluginCatalog.InstallAsync(manager, item))
                    existing |> Option.iter (fun entry -> operation "Удалить" false (fun () -> Task.Run(fun () -> manager.Uninstall entry)))
                match existing with
                | Some entry when item.Id = "local.ollama" && not conflict ->
                    let folder = manager.Workspace(entry)
                    if System.IO.Directory.Exists folder then
                        let openWorkspace = Button(Content = "Навыки и MCP")
                        openWorkspace.Click.Add(fun _ ->
                            try
                                use _shell = System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo(folder, UseShellExecute = true))
                                ()
                            with ex -> status.Text <- ex.Message)
                        buttons.Children.Add openWorkspace
                | _ -> ()
                body.Children.Add buttons
                card.Child <- body
                curated.Children.Add card

        let checkUpdates () =
            task {
                refresh.IsEnabled <- false
                try
                    try
                        let! available = PluginCatalog.RefreshAsync()
                        items <- available
                        if not busy && panel.IsEnabled then renderCatalog ()
                    with _ ->
                        if String.IsNullOrEmpty status.Text then status.Text <- "Не удалось проверить обновления. Показан сохранённый каталог."
                finally refresh.IsEnabled <- true
            } |> ignore
        refresh.Click.Add(fun _ -> checkUpdates ())
        curated.AttachedToVisualTree.Add(fun _ ->
            if not started then
                started <- true
                checkUpdates ())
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
        window.AddPackageTools panel
