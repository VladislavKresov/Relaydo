namespace Relaydo.Desktop

open System
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Relaydo
open Relaydo.ViewModels
open Relaydo.Platform.Desktop
open Relaydo.Views

module PackageControls =
    open DesktopStyle

    let private field ru en =
        let input = TextBox()
        translate input (fun () -> input.PlaceholderText <- Locale.Text(ru,en))
        input

    let private detail ru en =
        let text = label ru en
        text.Classes.Add "muted"
        text

    let private section ru en (content: Control) =
        Expander(Header = heading ru en, Content = content,
                 HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch)

    let private actions () = WrapPanel(ItemSpacing = 8., LineSpacing = 6.)

    let private fingerprint (entry: PackageEntry) =
        SelectableTextBlock(Text = entry.Package.Publisher, TextWrapping = TextWrapping.Wrap, FontSize = 13.)

    let attach (window: MainWindow) (manager: PackageManager) =
        let panel = StackPanel(Spacing = 12.)
        let refresh = button "Проверить обновления" "Check for updates"
        let toolbar = actions ()
        let installedTitle = heading "Установленные" "Installed"
        let availableTitle = heading "Доступные" "Available"
        for title in [ installedTitle; availableTitle ] do
            title.VerticalAlignment <- VerticalAlignment.Center
            toolbar.Children.Add title
        toolbar.Children.Add refresh
        panel.Children.Add toolbar

        let status = TextBlock(TextWrapping = TextWrapping.Wrap)
        let mutable message = fun () -> ""
        let show () =
            status.Text <- message ()
            status.IsVisible <- not (String.IsNullOrEmpty status.Text)
        translate status show
        let report text =
            message <- text
            show ()
        let failure (ex: exn) =
            let reason = ex.Message
            report (fun () ->
                match reason with
                | "Expected an HTTPS URL." -> Locale.Text("Укажите адрес HTTPS.", "Enter an HTTPS URL.")
                | "Publisher fingerprint or package changed." ->
                    Locale.Text("Проверьте отпечаток ключа и обновите список пакетов.", "Check the key fingerprint and refresh the package list.")
                | "Update requires the same publisher and a higher version." ->
                    Locale.Text("Нужна более новая версия от того же издателя.", "Choose a newer version from the same publisher.")
                | "Downloaded package differs from the catalog." ->
                    Locale.Text("Пакет не соответствует описанию в каталоге.", "The package does not match the catalog listing.")
                | "The profile supports up to 16 managed services." ->
                    Locale.Text("В профиле может быть до 16 служб.", "The profile supports up to 16 managed services.")
                | _ -> LocalText.error reason)
        panel.Children.Add status
        let installed = StackPanel(Spacing = 10.)
        let available = StackPanel(Spacing = 10.)
        panel.Children.Add installed
        panel.Children.Add available

        let external = StackPanel(Spacing = 8.)
        let address = field "https://…" "https://…"
        let fetch = button "Загрузить каталог" "Load catalog"
        let offers = StackPanel(Spacing = 10.)
        external.Children.Add(detail "Укажите адрес HTTPS. Скачанные пакеты появятся в разделе «Локальные пакеты»."
                                     "Enter an HTTPS URL. Downloads appear in Local packages.")
        external.Children.Add address
        external.Children.Add fetch
        external.Children.Add offers
        panel.Children.Add(section "Сторонний каталог" "External catalog" external)

        let local = StackPanel(Spacing = 10.)
        let openFolder = button "Открыть папку" "Open folder"
        let scan = button "Обновить список" "Refresh list"
        let tools = actions ()
        tools.Children.Add openFolder
        tools.Children.Add scan
        let rows = StackPanel(Spacing = 10.)
        local.Children.Add(detail "Поместите файлы .relaydo в папку и обновите список. Службы запускаются с правами вашего пользователя."
                                  "Place .relaydo files in the folder and refresh the list. Services run with your account permissions.")
        local.Children.Add tools
        local.Children.Add rows
        let localSection = section "Локальные пакеты" "Local packages" local
        panel.Children.Add localSection

        let mutable items = PluginCatalog.Bundled()
        let mutable installedPackages: PackageEntry[] = [||]
        let mutable started = false
        let restart () = Locale.Text("Перезапустите Relaydo, чтобы применить изменения.", "Restart Relaydo to apply the changes.")
        let verifying () = Locale.Text("Загрузка и проверка подписи…", "Downloading and verifying the signature…")
        let working (work: unit -> Task<unit>) =
            task {
                panel.IsEnabled <- false
                try
                    try do! work ()
                    with ex -> failure ex
                finally panel.IsEnabled <- true
            } |> ignore

        let rec reload (feedback: unit -> string) : Task<unit> =
            task {
                let! active, catalog, errors =
                    Task.Run(fun () ->
                        let rejected = ResizeArray<string>()
                        let reject = Action<string>(rejected.Add)
                        manager.Scan(true, reject), manager.Scan(false, reject), String.Join(", ", rejected))
                installedPackages <- active |> Array.sortBy (fun e -> e.Package.Id)
                renderCatalog ()
                rows.Children.Clear()
                report (fun () ->
                    if errors = "" then feedback ()
                    else (feedback () + Locale.Text($" Отклонены пакеты — {errors}", $" Rejected packages — {errors}")).Trim())
                for entry in catalog |> Array.distinctBy (fun e -> e.Package) |> Array.sortBy (fun e -> e.Package.Id) do
                    let pkg = entry.Package
                    let previous = active |> Array.tryFind (fun old -> old.Package.Id = pkg.Id)
                    let covered = items |> Array.exists (fun item ->
                        item.Id = pkg.Id && PluginCatalog.Publisher item.Id = pkg.Publisher && pkg.Version <= item.Version)
                    if previous |> Option.exists (fun old -> old.Package.Publisher <> pkg.Publisher) then
                        let last = message
                        report (fun () -> (last () + Locale.Text($" Отклонена смена издателя {pkg.Id}.", $" Publisher change rejected for {pkg.Id}.")).Trim())
                    elif not covered && (previous |> Option.forall (fun old -> old.Package.Version < pkg.Version)) then
                        let row = StackPanel(Spacing = 8.)
                        row.Children.Add(heading pkg.Id pkg.Id)
                        match previous with
                        | Some old ->
                            let change = $"{old.Package.Version} → {pkg.Version}"
                            row.Children.Add(detail change change)
                        | None ->
                            row.Children.Add(detail $"Версия {pkg.Version}" $"Version {pkg.Version}")
                            row.Children.Add(label "Сверьте отпечаток ключа издателя с доверенным источником."
                                                   "Check the publisher key fingerprint against a trusted source.")
                        row.Children.Add(fingerprint entry)
                        let confirm = field "Отпечаток SHA-256" "SHA-256 fingerprint"
                        if previous.IsNone then row.Children.Add confirm
                        let apply = if previous.IsSome then button "Обновить" "Update" else button "Установить" "Install"
                        apply.Classes.Add "primary"
                        row.Children.Add apply
                        rows.Children.Add(card row)
                        apply.Click.Add(fun _ ->
                            let trusted =
                                match previous with
                                | Some old -> old.Package.Publisher
                                | None -> confirm.Text |> Option.ofObj |> Option.defaultValue ""
                            working (fun () -> task {
                                do! Task.Run(fun () -> manager.Install(entry, trusted))
                                do! reload restart
                            }))
                if rows.Children.Count = 0 then rows.Children.Add(detail "Новых пакетов нет." "No new packages.")
            }
        and renderCatalog () =
            installed.Children.Clear()
            available.Children.Clear()
            let hasInstalled = installedPackages.Length > 0
            installedTitle.IsVisible <- hasInstalled
            availableTitle.IsVisible <- not hasInstalled
            installed.IsVisible <- hasInstalled
            let add (target: StackPanel) (entry: PackageEntry option) (offer: FeedItem option) =
                let id, currentVersion, runtime =
                    match entry, offer with
                    | Some e, _ -> e.Package.Id, e.Package.Version, e.Package.Runtime
                    | None, Some item -> item.Id, item.Version, item.Runtime
                    | None, None -> invalidOp "Missing package"
                let conflict =
                    match entry, offer with
                    | Some e, Some _ -> e.Package.Publisher <> PluginCatalog.Publisher id
                    | _ -> false
                let trusted = offer.IsSome && not conflict
                let ollama = trusted && id = "local.ollama"
                let update =
                    match entry, offer with
                    | Some e, Some item -> trusted && e.Package.Version < item.Version
                    | _ -> false
                let body = StackPanel(Spacing = 8.)
                let name = if ollama then "Ollama Chat" else id
                let title = heading name name
                title.FontSize <- 18.
                body.Children.Add title
                let version =
                    match offer with
                    | Some item when update -> $"{currentVersion} → {item.Version}   ·   {runtime}"
                    | _ -> $"{currentVersion}   ·   {runtime}"
                body.Children.Add(detail version version)
                if ollama then
                    body.Children.Add(label "Локальные модели, навыки SKILL.md и инструменты MCP с подтверждением на ПК."
                                            "Local models, SKILL.md skills and MCP tools with confirmation on the host PC.")
                    if update then
                        body.Children.Add(detail "После обновления снова разрешите доступ устройствам. История предыдущей версии хранится отдельно."
                                                 "Grant device access again after updating. Earlier chat history is stored separately.")
                elif not trusted then
                    if conflict then
                        body.Children.Add(label "Издатель отличается от указанного в каталоге. Автоматическое обновление недоступно."
                                                "The publisher differs from the catalog listing. Automatic updates are unavailable.")
                    body.Children.Add(section "Ключ издателя" "Publisher key" (fingerprint entry.Value))
                let buttons = actions ()
                let operation (action: Button) primary handler =
                    action.Classes.Add(if primary then "primary" else "danger")
                    buttons.Children.Add action
                    action.Click.Add(fun _ -> working (fun () -> task {
                        report (if primary then verifying else fun () -> Locale.Text("Удаление…","Uninstalling…"))
                        do! (handler () : Task)
                        do! reload restart
                    }))
                match offer with
                | Some item when entry.IsNone || update ->
                    operation (if update then button "Обновить" "Update" else button "Установить" "Install") true
                        (fun () -> PluginCatalog.InstallAsync(manager, item))
                | _ -> ()
                match entry with
                | Some current ->
                    if ollama then
                        let folder = manager.Workspace current
                        if System.IO.Directory.Exists folder then
                            let openWorkspace = button "Навыки и MCP" "Skills and MCP"
                            openWorkspace.Click.Add(fun _ ->
                                try
                                    use _shell = System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo(folder, UseShellExecute = true))
                                    ()
                                with ex -> failure ex)
                            buttons.Children.Add openWorkspace
                    operation (button "Удалить" "Uninstall") false (fun () -> Task.Run(fun () -> manager.Uninstall current))
                | None -> ()
                body.Children.Add buttons
                target.Children.Add(card body)
            for entry in installedPackages do
                add installed (Some entry) (items |> Array.tryFind (fun item -> item.Id = entry.Package.Id))
            for item in items |> Array.sortBy _.Id do
                if not (installedPackages |> Array.exists (fun e -> e.Package.Id = item.Id)) then
                    if hasInstalled && available.Children.Count = 0 then available.Children.Add(heading "Доступные" "Available")
                    add available None (Some item)
            if not hasInstalled && available.Children.Count = 0 then
                available.Children.Add(detail "Для этой платформы пока нет пакетов." "No packages are available for this platform yet.")
            available.IsVisible <- available.Children.Count > 0

        let checkUpdates () =
            task {
                refresh.IsEnabled <- false
                try
                    try
                        let! current = PluginCatalog.RefreshAsync()
                        items <- current
                        renderCatalog ()
                    with _ ->
                        if String.IsNullOrEmpty status.Text then report (fun () -> Locale.Text("Не удалось проверить обновления. Показан сохранённый каталог.","Could not check for updates. Showing the saved catalog."))
                finally refresh.IsEnabled <- true
            } |> ignore
        refresh.Click.Add(fun _ -> checkUpdates ())
        panel.AttachedToVisualTree.Add(fun _ ->
            if not started then
                started <- true
                checkUpdates ())
        fetch.Click.Add(fun _ ->
            working (fun () -> task {
                offers.Children.Clear()
                let! found = PackageFeed.FetchAsync(address.Text |> Option.ofObj |> Option.defaultValue "")
                let count = found.Length
                offers.Children.Add(detail $"Пакетов для этой системы — {count}" $"Packages for this system — {count}")
                for item in found |> Array.sortBy _.Id do
                    let name = $"{item.Id} · {item.Version}"
                    let row = StackPanel(Spacing = 5.)
                    row.Children.Add(heading name name)
                    row.Children.Add(detail item.Download.Host item.Download.Host)
                    let download = button "Скачать" "Download"
                    row.Children.Add download
                    offers.Children.Add(card row)
                    download.Click.Add(fun _ ->
                        working (fun () -> task {
                            report verifying
                            do! PackageFeed.DownloadAsync(item, manager.Catalog)
                            do! reload (fun () -> Locale.Text("Пакет добавлен в локальный каталог.","Package added to the local catalog."))
                            localSection.IsExpanded <- true
                        }))
            }))
        openFolder.Click.Add(fun _ ->
            try manager.OpenCatalog()
            with ex -> failure ex)
        scan.Click.Add(fun _ -> working (fun () -> reload (fun () -> "")))
        working (fun () -> reload (fun () -> ""))
        window.AddPackageTools panel
