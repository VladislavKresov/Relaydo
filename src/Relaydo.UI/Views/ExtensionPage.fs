namespace Relaydo.Views

open System
open System.Threading.Tasks
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.Controls.Templates
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Relaydo
open Relaydo.Core
open Relaydo.ViewModels

module internal ExtensionPage =
    let private tr ru en = Locale.Text(ru, en)

    // Localize only the bundled Ollama descriptor. The original host values, including
    // choice identifiers, remain unchanged for the signed action and its history.
    let private metadata (action: RemoteActionViewModel) (value: string) =
        if action.Descriptor.Id <> "local.ollama.chat" || Locale.Language <> "en" then value
        else
            match value with
            | "Модель" -> "Model"
            | "Ассистент" -> "Assistant"
            | "Навык" -> "Skill"
            | "MCP · один вызов" -> "MCP · one call"
            | "Спросите о чём угодно…" -> "Ask anything…"
            | "Отправить" -> "Send"
            | "Авто" -> "Auto"
            | "Без навыка" -> "No skill"
            | "Выключено" -> "Off"
            | "Универсальный" -> "General"
            | "Программист" -> "Developer"
            | "Редактор" -> "Editor"
            | _ -> value

    let private choice (action: RemoteActionViewModel) key value =
        match key, value with
        | "agent", _ | "model", "Авто" | "skill", "Без навыка" | "tool", "Выключено" ->
            metadata action value
        | _ -> value

    let private warning (msg: string) =
        if Locale.Language <> "en" then msg
        else
            msg.Replace("Запустите Ollama и нажмите «Обновить».", "Start Ollama and choose Refresh.")
               .Replace("Установите локальную модель Ollama.", "Install a local Ollama model.")
               .Replace("Проверьте папку skills.", "Check the skills folder.")
               .Replace("Проверьте mcp.json на хосте.", "Check mcp.json on the host.")
            |> LocalText.error

    // Keep host history and assistant prose intact. Only the Ollama plugin's MCP
    // preamble and built-in failure diagnostics have translated display strings.
    let private output (action: RemoteActionViewModel) failed (value: string) =
        if Locale.Language <> "en" then value
        else
            let ollama = action.Descriptor.Id = "local.ollama.chat"
            let marker = " — ожидается подтверждение на ПК…\n\n"
            let mutable shown = value
            if ollama && value.StartsWith("MCP · ", StringComparison.Ordinal) then
                let start = value.IndexOf(marker, StringComparison.Ordinal)
                if start >= 0 && start <= 160 then
                    let rest = value.Substring(start + marker.Length)
                    let ok = "Вызов выполнен.\n\n"
                    let body =
                        if rest.StartsWith(ok, StringComparison.Ordinal) then "Tool call complete.\n\n" + rest.Substring(ok.Length)
                        else rest
                    shown <- value.Substring(0, start) + " — waiting for approval on the PC…\n\n" + body
            if not failed then shown
            else
                if ollama then
                    shown <- shown.Replace("Не удалось получить модели. Проверьте Ollama на хосте и обновите список.", "Could not load models. Check Ollama on the host and refresh.")
                                  .Replace("Проверьте выбранный навык на хосте и обновите параметры.", "Check the selected skill on the host and refresh settings.")
                                  .Replace("Проверьте MCP-сервер, список разрешённых инструментов и поддержку tools у модели.", "Check the MCP server, allowed tools and model support for tool calls.")
                                  .Replace("Вызов инструмента не разрешён.", "Tool call denied.")
                                  .Replace("Ollama не завершила ответ. Проверьте модель и доступную память на ПК.", "Ollama could not finish the reply. Check the model and available memory on the PC.")
                shown.ReplaceLineEndings("\n").Split('\n')
                |> Array.map (function
                    | "Остановлено" -> "Stopped"
                    | "Расширение завершило поток с ошибкой" -> "The plugin stopped with an error."
                    | line -> LocalText.error line)
                |> String.concat "\n"

    let private text (value: string) =
        TextBlock(Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center)

    let private muted value =
        let label = text value
        label.Classes.Add "muted"
        label.FontSize <- 12.
        label

    let private compact (value: string) =
        TextBlock(Text = value, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                  TextWrapping = TextWrapping.NoWrap)

    let private button label kind =
        let b = Button(Content = label, MinHeight = 40., HorizontalContentAlignment = HorizontalAlignment.Center)
        if kind <> "" then b.Classes.Add kind
        b

    let private icon path =
        PathIcon(Data = StreamGeometry.Parse path, Width = 17., Height = 17.)

    let private iconButton path label =
        let b = button (icon path) "subtle"
        b.Width <- 42.
        b.Padding <- Thickness 9.
        AutomationProperties.SetName(b, label)
        ToolTip.SetTip(b, label)
        b

    let private card (content: Control) =
        let border = Border(Child = content)
        border.Classes.Add "card"
        border

    let private mono = FontFamily(if OperatingSystem.IsWindows() then "Consolas" else "monospace")
    let private formatReply (label: SelectableTextBlock) (value: string) =
        let spans = Documents.InlineCollection()
        for span in ReplyMarkup.parse value do
            let run = Documents.Run(span.Text)
            if span.Heading > 0 then
                run.FontSize <- [| 15.; 25.; 22.; 20.; 18.; 17.; 16. |][span.Heading]
                run.FontWeight <- FontWeight.Bold
            match span.Style with
            | ReplyMarkup.Strong -> run.FontWeight <- FontWeight.Bold
            | ReplyMarkup.Emphasis -> run.FontStyle <- FontStyle.Italic
            | ReplyMarkup.StrongEmphasis ->
                run.FontWeight <- FontWeight.Bold
                run.FontStyle <- FontStyle.Italic
            | ReplyMarkup.Code ->
                run.FontFamily <- mono
                run.FontSize <- 14.
                run.Background <- Presentation.brush "AccentSoftBrush"
            | ReplyMarkup.Language ->
                run.FontFamily <- mono
                run.FontSize <- 12.
                run.Foreground <- Presentation.brush "MutedBrush"
                run.FontWeight <- FontWeight.SemiBold
            | ReplyMarkup.Plain -> ()
            spans.Add run
        label.Text <- null
        label.Inlines <- spans

    let private render (action: RemoteActionViewModel) changed =
        let rec build widget : Control =
            match widget with
            | Caption value -> text value
            | Section(title, children) ->
                let stack = StackPanel(Spacing = 10.)
                let header = text title
                header.FontWeight <- FontWeight.SemiBold
                stack.Children.Add header
                for item in children do stack.Children.Add(build item)
                card stack
            | Row children ->
                let grid = Grid(ColumnSpacing = 10., RowSpacing = 8.)
                for item in children do grid.Children.Add(build item)
                let place width =
                    let n = max 1 (min children.Length (int (width / 145.)))
                    grid.ColumnDefinitions <- ColumnDefinitions(String.concat "," (List.replicate n "*"))
                    grid.RowDefinitions <- RowDefinitions(String.concat "," (List.replicate ((children.Length+n-1)/n) "Auto"))
                    for i in 0 .. grid.Children.Count-1 do
                        Grid.SetColumn(grid.Children[i], i % n)
                        Grid.SetRow(grid.Children[i], i / n)
                place 320.
                grid.SizeChanged.Add(fun change -> if change.WidthChanged then place change.NewSize.Width)
                grid
            | Field(name, title, multi) ->
                let field = action.Fields |> List.find (fun f -> f.Name = name)
                let stack = StackPanel(Spacing = 4.)
                let label = text (metadata action title)
                label.Classes.Add "muted"
                label.FontSize <- 12.
                stack.Children.Add label
                if field.Select then
                    let values = field.Options |> Array.ofSeq
                    let menu = ComboBox(ItemsSource = Array.map (choice action name) values,
                                        SelectedIndex = (values |> Array.tryFindIndex ((=) field.Text) |> Option.defaultValue -1),
                                        HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 40.)
                    AutomationProperties.SetName(menu, label.Text |> Option.ofObj |> Option.defaultValue name)
                    menu.SelectionChanged.Add(fun _ ->
                        let index = menu.SelectedIndex
                        if index >= 0 && index < values.Length then
                            field.Text <- values[index]
                            changed ())
                    stack.Children.Add menu
                elif field.Switch then
                    let toggle = ToggleSwitch(IsChecked = Nullable field.Flag, OnContent = tr "Вкл." "On", OffContent = tr "Выкл." "Off")
                    toggle.IsCheckedChanged.Add(fun _ -> field.Flag <- toggle.IsChecked.GetValueOrDefault())
                    stack.Children.Add toggle
                else
                    let input = TextBox(Text = field.Text, AcceptsReturn = multi, MaxHeight = 180., TextWrapping = TextWrapping.Wrap)
                    input.TextChanged.Add(fun _ -> field.Text <- input.Text |> Option.ofObj |> Option.defaultValue "")
                    stack.Children.Add input
                stack
        build

    let private historyItem (line: string) =
        let parts = line.Split([|"  ·  "|], 2, StringSplitOptions.None)
        let item = StackPanel(Spacing = 3., Margin = Thickness(1.,4.))
        let title = compact (parts[parts.Length - 1].ReplaceLineEndings(" "))
        title.FontWeight <- FontWeight.Medium
        item.Children.Add title
        if parts.Length = 2 then item.Children.Add(muted parts[0])
        ToolTip.SetTip(item, title.Text)
        item :> Control

    let create (device: string) (action: RemoteActionViewModel) (close: unit -> unit) =
        let layout = action.Layout.Value
        let chat = layout.Chat.IsSome
        let device = if action.IsHost then tr "Этот ПК" "This PC" else device
        let page = Grid(ColumnDefinitions = ColumnDefinitions("Auto,*"), MaxWidth = 1280., Margin = Thickness(14.,10.))
        let main = DockPanel(MaxWidth = 880., LastChildFill = true)
        Grid.SetColumn(main, 1)
        page.Children.Add main
        let dock edge (control: Control) =
            DockPanel.SetDock(control, edge)
            main.Children.Add control

        let header = Grid(ColumnDefinitions = ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8., Margin = Thickness(0.,0.,0.,10.))
        let back = iconButton "M20 11H7.83L13.42 5.41 12 4 4 12 12 20 13.42 18.59 7.83 13H20Z" (tr "Назад" "Back")
        back.Click.Add(fun _ -> close ())
        header.Children.Add back
        let identity = StackPanel(VerticalAlignment = VerticalAlignment.Center, Spacing = 2.)
        let title = compact action.Title
        title.FontSize <- 20.
        title.FontWeight <- FontWeight.SemiBold
        identity.Children.Add title
        let context =
            if action.Shared then tr "Общие чаты" "Shared chats"
            elif chat then tr "Личные чаты" "Private chats"
            else action.Descriptor.Id
        let origin = compact (device + "  ·  " + context)
        origin.Classes.Add "muted"
        origin.FontSize <- 12.
        ToolTip.SetTip(origin, origin.Text)
        identity.Children.Add origin
        Grid.SetColumn(identity, 1)
        header.Children.Add identity
        let reset = button (tr "+ Новый чат" "+ New chat") ""
        reset.IsVisible <- chat
        Grid.SetColumn(reset, 2)
        header.Children.Add reset
        dock Dock.Top header

        let rail = DockPanel(LastChildFill = true)
        let historyBar = card rail
        historyBar.Padding <- Thickness 12.
        let railHead = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), Margin = Thickness(4.,0.,0.,10.))
        let historyTitle = text (tr "История чатов" "Chat history")
        historyTitle.FontSize <- 17.
        historyTitle.FontWeight <- FontWeight.SemiBold
        railHead.Children.Add historyTitle
        let hide = button (tr "Готово" "Done") "subtle"
        Grid.SetColumn(hide, 1)
        railHead.Children.Add hide
        DockPanel.SetDock(railHead, Dock.Top)
        rail.Children.Add railHead
        let search = TextBox(PlaceholderText = tr "Найти чат" "Search chats", Margin = Thickness(0.,0.,0.,8.))
        DockPanel.SetDock(search, Dock.Top)
        rail.Children.Add search
        let deleteLabel = tr "Удалить чат" "Delete chat"
        let remove = button deleteLabel "danger"
        remove.IsVisible <- false
        remove.HorizontalAlignment <- HorizontalAlignment.Stretch
        remove.Margin <- Thickness(0.,8.,0.,0.)
        DockPanel.SetDock(remove, Dock.Bottom)
        rail.Children.Add remove
        let picker = ListBox(Background = Brushes.Transparent, BorderThickness = Thickness 0., Padding = Thickness 0.)
        ScrollViewer.SetHorizontalScrollBarVisibility(picker, ScrollBarVisibility.Disabled)
        picker.ItemTemplate <- FuncDataTemplate<string>((fun line _ -> historyItem line), false)
        let emptyList = muted ""
        emptyList.Margin <- Thickness(6.,22.)
        emptyList.VerticalAlignment <- VerticalAlignment.Top
        let listArea = Grid()
        listArea.Children.Add picker
        listArea.Children.Add emptyList
        rail.Children.Add listArea
        if chat then page.Children.Add historyBar

        let history = button (tr "Чаты" "Chats") "subtle"
        let mutable compactMode = true
        let mutable inHistory = false
        let showHistory visible =
            remove.Content <- deleteLabel
            inHistory <- visible && compactMode
            historyBar.IsVisible <- chat && (not compactMode || inHistory)
            historyBar.Width <- if compactMode then Double.NaN else 260.
            historyBar.Margin <- if compactMode then Thickness 0. else Thickness(0.,0.,18.,0.)
            Grid.SetColumnSpan(historyBar, if compactMode then 2 else 1)
            main.IsVisible <- not inHistory
            history.IsVisible <- chat && compactMode
            hide.IsVisible <- compactMode
            if not inHistory && not (String.IsNullOrEmpty search.Text) then search.Text <- ""
        hide.Click.Add(fun _ -> showHistory false)
        history.Click.Add(fun _ -> showHistory true)
        reset.Click.Add(fun _ -> showHistory false)
        showHistory false
        let mutable updating = false
        let mutable options: PluginChat list = []
        let mutable allTitles: string[] = [||]
        let mutable indices: int[] = [||]
        let mutable index = -1
        let selectIndex () =
            picker.SelectedIndex <- indices |> Array.tryFindIndex ((=) index) |> Option.defaultValue -1
            remove.IsVisible <- picker.SelectedIndex >= 0 && (not action.Shared || action.IsHost)
        let filter () =
            updating <- true
            remove.Content <- deleteLabel
            let query = (search.Text |> Option.ofObj |> Option.defaultValue "").Trim()
            indices <- [|for i in 0 .. allTitles.Length-1 do
                             if allTitles[i].Contains(query, StringComparison.OrdinalIgnoreCase) then yield i|]
            picker.ItemsSource <- indices |> Array.map (fun i -> allTitles[i])
            emptyList.IsVisible <- indices.Length = 0
            emptyList.Text <- if allTitles.Length > 0 then tr "Чаты не найдены" "No matching chats" else tr "Здесь появятся ваши чаты" "Your chats will appear here"
            selectIndex ()
            updating <- false
        let syncList titles selected =
            let changed = allTitles <> titles
            index <- selected
            allTitles <- titles
            if changed then filter ()
            else
                updating <- true
                selectIndex ()
                updating <- false
        let selectedIndex () =
            if updating || picker.SelectedIndex < 0 || picker.SelectedIndex >= indices.Length then -1
            else indices[picker.SelectedIndex]
        search.TextChanged.Add(fun _ -> filter ())
        filter ()
        let syncPicker () =
            if chat then
                options <- action.Chats.All
                let titles = options |> List.map (fun c -> c.Updated.LocalDateTime.ToString("dd.MM HH:mm") + "  ·  " + c.Title)
                syncList (Array.ofList titles) (options |> List.tryFindIndex ((=) action.Chats.Current) |> Option.defaultValue -1)
                remove.Content <- deleteLabel
        let content = StackPanel(Spacing = 18., Margin = Thickness(2.,6.,8.,12.))
        let scroll = ScrollViewer(Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled)
        let fields = StackPanel(Spacing = 10.)
        let toolbar = Grid(ColumnDefinitions = ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6., Margin = Thickness(0.,0.,0.,8.))
        toolbar.Children.Add history
        let panelTitle = compact ""
        panelTitle.FontWeight <- FontWeight.Medium
        let toggle = button panelTitle ""
        toggle.HorizontalAlignment <- HorizontalAlignment.Stretch
        toggle.HorizontalContentAlignment <- HorizontalAlignment.Stretch
        toggle.IsVisible <- not layout.Widgets.IsEmpty && (layout.DynamicChoices || chat)
        let refresh = iconButton "M17.65 6.35A8 8 0 1 0 20 14H17.9A6 6 0 1 1 16.24 7.76L13 11H21V3Z" (tr "Обновить" "Refresh")
        refresh.IsVisible <- layout.DynamicChoices
        Grid.SetColumn(toggle, 1)
        Grid.SetColumn(refresh, 2)
        toolbar.Children.Add toggle
        toolbar.Children.Add refresh
        if chat || layout.DynamicChoices then dock Dock.Top toolbar
        fields.IsVisible <- not (chat && layout.DynamicChoices)
        let message = muted ""
        message.IsVisible <- false
        message.Margin <- Thickness(2.,0.,2.,6.)
        let summary () =
            let selected =
                action.Fields
                |> List.filter _.Select
                |> List.choose (fun f ->
                    match action.Descriptor.Id, f.Name, f.Text with
                    | "local.ollama.chat", "skill", "Без навыка"
                    | "local.ollama.chat", "tool", "Выключено"
                    | "local.ollama.chat", "agent", "Универсальный" -> None
                    | "local.ollama.chat", "tool", tool -> Some ("MCP · " + tool)
                    | _ -> Some (choice action f.Name f.Text))
                |> String.concat " · "
            let caption = tr "Параметры" "Settings"
            panelTitle.Text <-
                if fields.IsVisible then "▴  " + caption
                elif String.IsNullOrWhiteSpace selected then "▾  " + caption
                else "▾  " + selected
            ToolTip.SetTip(toggle, if selected = "" then caption else selected)
        let renderFields () =
            fields.Children.Clear()
            for widget in layout.Widgets do fields.Children.Add(render action summary widget)
            summary ()
        renderFields ()
        toggle.Click.Add(fun _ ->
            fields.IsVisible <- not fields.IsVisible
            summary ())
        if layout.DynamicChoices then
            let reload () =
                if refresh.IsEnabled then
                    refresh.IsEnabled <- false
                    message.Text <- tr "Загрузка параметров…" "Loading settings…"
                    message.IsVisible <- true
                    task {
                        try
                            try
                                let! info = action.ReloadChoicesAsync()
                                renderFields ()
                                message.Text <- warning info
                            with _ -> message.Text <- tr "Параметры недоступны. Обновите список." "Settings unavailable. Refresh to try again."
                        finally
                            refresh.IsEnabled <- true
                            message.IsVisible <- not (String.IsNullOrEmpty message.Text)
                    } |> ignore
            refresh.Click.Add(fun _ -> reload ())
            page.AttachedToVisualTree.Add(fun _ -> reload ())
            dock Dock.Top message
        let fieldScroll = ScrollViewer(MaxHeight = 210., HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled)
        if chat then
            fieldScroll.Content <- fields
            dock Dock.Top fieldScroll
        else content.Children.Add fields
        let footer = StackPanel(Spacing = 6., Margin = Thickness(0.,8.,0.,0.))
        let status = muted ""
        status.IsVisible <- false
        footer.Children.Add status
        let bar = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 8.)
        let caption = metadata action layout.Submit
        let submit = button caption "primary"
        AutomationProperties.SetName(submit, caption)
        let cancel = button (tr "Стоп" "Stop") "danger"
        cancel.IsVisible <- false
        for b in [submit; cancel] do
            b.MinHeight <- 46.
            b.VerticalAlignment <- VerticalAlignment.Bottom
            Grid.SetColumn(b, 1)
            bar.Children.Add b
        let draft = TextBox(AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 46., MaxHeight = 120.)
        let prompt = layout.Chat |> Option.map (fun (key, hint) ->
            let field = action.Fields |> List.find (fun item -> item.Name = key)
            draft.PlaceholderText <- metadata action hint
            draft.Text <- field.Text
            bar.Children.Add draft
            field)
        footer.Children.Add bar
        dock Dock.Bottom footer
        main.Children.Add scroll
        let sendIcon = icon "M4 13L4 11 15 11 10 6 11.5 4.5 19 12 11.5 19.5 10 18 15 13Z"
        let resize (size: Size) =
            let compactWidth = size.Width < 850.
            if compactWidth <> compactMode then
                compactMode <- compactWidth
                showHistory false
            if chat then
                let tiny = size.Width < 490.
                if tiny && not (obj.ReferenceEquals(submit.Content,sendIcon)) then submit.Content <- sendIcon
                elif not tiny then submit.Content <- caption
                draft.MaxHeight <- Math.Clamp(size.Height * 0.21, 60., 132.)
                fieldScroll.MaxHeight <- Math.Clamp(size.Height * 0.28, 72., 220.)
        page.SizeChanged.Add(fun change -> resize change.NewSize)
        let timer = DispatcherTimer(Interval = TimeSpan.FromMilliseconds 100.)
        let mutable active = if action.Shared then None elif prompt.IsSome then action.Turns |> Seq.tryLast |> Option.map snd else action.CurrentRun
        let mutable result = SelectableTextBlock()
        let mutable follow = true
        let setReply (label: SelectableTextBlock) (value: string) formatted =
            label.Tag <- value
            if formatted then formatReply label value
            else label.Text <- value
        let bubble outgoing value =
            let label = SelectableTextBlock(Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 15., Tag = value)
            if outgoing then
                let tile = Border(Child = label, Background = Presentation.brush "AccentSoftBrush",
                                  Padding = Thickness(16.,12.), CornerRadius = CornerRadius(16.,16.,4.,16.),
                                  HorizontalAlignment = HorizontalAlignment.Right, Margin = Thickness(30.,4.,0.,0.))
                content.Children.Add tile
            else
                let reply = StackPanel(Spacing = 5.)
                let head = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"))
                let author = compact action.Title
                author.FontSize <- 13.
                author.FontWeight <- FontWeight.SemiBold
                author.Foreground <- Presentation.brush "AccentBrush"
                let copyLabel = tr "Копировать" "Copy"
                let copy = button copyLabel "subtle"
                copy.FontSize <- 12.
                copy.MinHeight <- 32.
                copy.Padding <- Thickness(8.,3.)
                copy.Click.Add(fun _ ->
                    task {
                        copy.IsEnabled <- false
                        try
                            let top = TopLevel.GetTopLevel(copy) |> nonNull
                            let clipboard = top.Clipboard |> nonNull
                            do! clipboard.SetTextAsync(string label.Tag)
                            if OperatingSystem.IsWindows() then do! clipboard.FlushAsync()
                            copy.Content <- tr "Скопировано" "Copied"
                        with _ -> copy.Content <- tr "Ошибка" "Copy failed"
                        do! Task.Delay 1450
                        copy.Content <- copyLabel
                        copy.IsEnabled <- true
                    } |> ignore)
                Grid.SetColumn(copy, 1)
                head.Children.Add author
                head.Children.Add copy
                reply.Children.Add head
                reply.Children.Add label
                content.Children.Add reply
            label
        let emptyChat () =
            let empty = StackPanel(Spacing = 10., Margin = Thickness(12.,32.,12.,16.), MaxWidth = 440.,
                                   HorizontalAlignment = HorizontalAlignment.Center)
            let symbol = icon "M4 2H20C21 2 22 3 22 4V16C22 17 21 18 20 18H9L2 22V4C2 3 3 2 4 2ZM4 4V18.5L8.4 16H20V4ZM7 7H17V9H7ZM7 11H14V13H7Z"
            symbol.Foreground <- Presentation.brush "AccentBrush"
            symbol.Width <- 24.
            symbol.Height <- 24.
            empty.Children.Add(Border(Child = symbol, HorizontalAlignment = HorizontalAlignment.Center,
                                      Padding = Thickness 14., CornerRadius = CornerRadius 16.,
                                      Background = Presentation.brush "AccentSoftBrush"))
            let intro = text (tr "Чем могу помочь?" "How can I help?")
            intro.HorizontalAlignment <- HorizontalAlignment.Center
            intro.TextAlignment <- TextAlignment.Center
            intro.FontWeight <- FontWeight.SemiBold
            intro.FontSize <- 24.
            empty.Children.Add intro
            let hint =
                if action.Shared then
                    tr "Чат хранится на хосте и доступен устройствам с правом просмотра общей истории."
                       "This chat is saved on the host and visible to devices with shared history access."
                else
                    tr "История хранится на этом устройстве. Запросы обрабатывает плагин на хосте."
                       "History stays on this device. The plugin on the host processes your messages."
            let note = muted hint
            note.TextAlignment <- TextAlignment.Center
            note.FontSize <- 14.
            empty.Children.Add note
            content.Children.Add empty
        let mutable sendMessage = ignore
        draft.AddHandler(InputElement.KeyDownEvent, EventHandler<KeyEventArgs>(fun _ e ->
            if not (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) && e.Key = Key.Enter && e.KeyModifiers = KeyModifiers.None then
                e.Handled <- true
                sendMessage ()), Interactivity.RoutingStrategies.Tunnel)
        scroll.ScrollChanged.Add(fun e ->
            if e.ExtentDelta.Y <> 0. && follow then scroll.ScrollToEnd()
            elif e.OffsetDelta.Y <> 0. then follow <- scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 25.)
        if action.Shared then
            let mutable selected = Guid.Empty
            let mutable count = 0
            let mutable offset = 0
            let mutable busy = false
            let mutable pending = false
            let mutable revision = 0
            let mutable attached = false
            let mutable entries: (Guid * string) list = []
            let preceding = Button(Content = tr "Предыдущие сообщения" "Earlier messages", HorizontalAlignment = HorizontalAlignment.Center)
            let latest = Button(Content = tr "К последним сообщениям" "Latest messages", HorizontalAlignment = HorizontalAlignment.Center)
            let mutable browsing = false
            let setStatus value =
                status.Text <- value
                status.IsVisible <- not (String.IsNullOrEmpty value)
            let controls () =
                reset.IsEnabled <- not pending
                picker.IsEnabled <- not pending
                remove.IsVisible <- selected <> Guid.Empty && action.IsHost && picker.SelectedIndex >= 0
                remove.IsEnabled <- not busy && not pending
                fields.IsEnabled <- not busy
                submit.IsVisible <- not busy
                submit.IsEnabled <- not pending
                cancel.IsEnabled <- not pending
            let updatePicker items =
                entries <- items
                let selectedIndex = entries |> List.tryFindIndex (fun (id, _) -> id = selected) |> Option.defaultValue -1
                syncList (entries |> List.map snd |> Array.ofList) selectedIndex
            let show (data: SharedPage) =
                content.Children.Clear()
                offset <- data.Earlier
                if offset > 0 then content.Children.Add preceding
                if data.Turns.IsEmpty then emptyChat ()
                for turn in data.Turns do
                    bubble true turn.Question |> ignore
                    let answer = output action turn.Failed turn.Answer
                    result <- bubble false (if answer = "" then "…" else answer)
                    if not turn.Running && not turn.Failed && answer <> "" then formatReply result answer
                if browsing then content.Children.Add latest
                follow <- not browsing
                if follow then scroll.ScrollToEnd() else scroll.ScrollToHome()
            let request op id =
                if not pending then
                    // A user action supersedes a slow background refresh.
                    revision <- revision + 1
                    let current = revision
                    timer.Stop()
                    let previous = selected
                    let wasBusy = busy
                    let question = draft.Text |> Option.ofObj |> Option.defaultValue ""
                    let background = op = "poll" || op = "stream"
                    if not background then
                        pending <- true
                        controls ()
                        setStatus (tr "Загрузка…" "Loading…")
                    task {
                        try
                            try
                                let command = if op = "older" then "read" else op
                                let! data = action.RequestAsync(command, id, count, question, if op = "older" then offset else 0)
                                if current = revision then
                                    let same = previous = data.Id && count = data.Count
                                    selected <- data.Id
                                    count <- data.Count
                                    busy <- data.Busy
                                    updatePicker data.Chats
                                    if op = "send" && draft.Text = question then draft.Text <- ""
                                    if op <> "poll" || not same || busy then
                                        browsing <- op = "older"
                                        if same && wasBusy && busy && op = "stream" && not data.Turns.IsEmpty then
                                            let value = (List.last data.Turns).Answer
                                            if value <> "" then setReply result (output action false value) false
                                        else show data
                                    cancel.IsVisible <- data.CanCancel
                                    if not background || not same then remove.Content <- deleteLabel
                                    setStatus (if data.Warning <> "" then warning data.Warning elif busy then tr "Формируется ответ…" "Generating a reply…" else "")
                            with ex ->
                                if current = revision then
                                    setStatus (warning ex.Message)
                                    if op = "poll" || op = "stream" then
                                        content.Children.Clear()
                                        updatePicker []
                                        selected <- Guid.Empty
                                        count <- 0
                                        busy <- false
                                        cancel.IsVisible <- false
                        finally
                            if current = revision then
                                pending <- false
                                controls ()
                                timer.Interval <- TimeSpan.FromMilliseconds(if busy then 350. else 4000.)
                                if attached && not browsing then timer.Start()
                    } |> ignore
            sendMessage <- fun () ->
                if not busy && not pending then
                    if String.IsNullOrWhiteSpace draft.Text then setStatus (tr "Введите сообщение" "Enter a message")
                    else request "send" selected
            submit.Click.Add(fun _ -> sendMessage ())
            cancel.Click.Add(fun _ -> request "cancel" selected)
            reset.Click.Add(fun _ ->
                draft.Text <- ""
                request "read" Guid.Empty)
            picker.SelectionChanged.Add(fun _ ->
                let i = selectedIndex ()
                if not updating && i >= 0 && i < entries.Length && fst entries[i] <> selected then
                    draft.Text <- ""
                    showHistory false
                    request "read" (fst entries[i]))
            remove.Click.Add(fun _ ->
                if string remove.Content = deleteLabel then remove.Content <- tr "Удалить для всех?" "Delete for everyone?"
                else
                    showHistory false
                    request "delete" selected)
            preceding.Click.Add(fun _ -> request "older" selected)
            latest.Click.Add(fun _ -> request "read" selected)
            timer.Tick.Add(fun _ -> request (if busy then "stream" else "poll") selected)
            page.AttachedToVisualTree.Add(fun _ ->
                attached <- true
                request "latest" Guid.Empty)
            page.DetachedFromVisualTree.Add(fun _ ->
                attached <- false
                timer.Stop())
        else
            let mutable visibleTurns = 20
            let earlier = Button(Content = tr "Показать предыдущие сообщения" "Show earlier messages", HorizontalAlignment = HorizontalAlignment.Center)
            let rebuild () =
                syncPicker ()
                if prompt.IsSome then
                    content.Children.Clear()
                    let turns = action.Turns
                    if turns.IsEmpty then emptyChat ()
                    if turns.Length > visibleTurns then content.Children.Add earlier
                    for q, run in turns |> List.skip (max 0 (turns.Length - visibleTurns)) do
                        bubble true q |> ignore
                        let answer = output action run.Failed run.Output
                        result <- bubble false answer
                        if not run.IsRunning && not run.Failed then formatReply result answer
                elif active.IsSome then
                    if content.Children.Count > 1 then content.Children.RemoveAt 1
                    result <- bubble false ""
                follow <- true
                scroll.ScrollToEnd()
            earlier.Click.Add(fun _ ->
                visibleTurns <- visibleTurns + 20
                rebuild ()
                follow <- false
                scroll.ScrollToHome())
            let refresh () =
                let busy = active |> Option.exists _.IsRunning
                match active with
                | Some run ->
                    let value = output action run.Failed run.Output
                    let shown = if value <> "" then value elif busy then "…" else tr "Нет ответа" "No reply"
                    if string result.Tag <> shown then setReply result shown false
                    if not busy && not run.Failed && prompt.IsSome && value <> "" then formatReply result value
                    status.Text <- if busy then tr "Выполняется…" "Running…" elif run.Failed then tr "Выполнение прервано" "Interrupted" else ""
                | None -> status.Text <- ""
                if prompt.IsSome && action.Chats.Warning <> "" then status.Text <- warning action.Chats.Warning
                picker.IsEnabled <- not busy
                remove.IsEnabled <- not busy
                status.IsVisible <- not (String.IsNullOrEmpty status.Text)
                fields.IsEnabled <- not busy
                submit.IsVisible <- not busy
                cancel.IsVisible <- busy
                reset.IsEnabled <- not busy
                if not busy then timer.Stop()
            let send () =
                if submit.IsVisible then
                    try
                        prompt |> Option.iter (fun f -> f.Text <- draft.Text |> Option.ofObj |> Option.defaultValue "")
                        active <- Some(action.SubmitLayout())
                        draft.Text <- ""
                        rebuild ()
                        timer.Start()
                        refresh ()
                    with ex ->
                        status.Text <- warning ex.Message
                        status.IsVisible <- true
            submit.Click.Add(fun _ -> send ())
            cancel.Click.Add(fun _ -> active |> Option.iter _.Cancel())
            let switchChat () =
                showHistory false
                visibleTurns <- 20
                active <- action.Turns |> List.tryLast |> Option.map snd
                draft.Text <- ""
                rebuild ()
                refresh ()
            reset.Click.Add(fun _ ->
                action.Chats.New()
                switchChat ())
            picker.SelectionChanged.Add(fun _ ->
                let index = selectedIndex ()
                if not updating && index >= 0 && index < options.Length && options[index] <> action.Chats.Current then
                    action.Chats.Open options[index]
                    switchChat ())
            remove.Click.Add(fun _ ->
                if string remove.Content = deleteLabel then remove.Content <- tr "Подтвердить удаление" "Confirm deletion"
                else
                    try
                        action.Chats.DeleteCurrent()
                        switchChat ()
                    with _ ->
                        showHistory false
                        status.Text <- tr "Не удалось удалить диалог" "Could not delete the chat"
                        status.IsVisible <- true)
            timer.Tick.Add(fun _ -> refresh ())
            page.AttachedToVisualTree.Add(fun _ ->
                timer.Start()
                refresh ())
            page.DetachedFromVisualTree.Add(fun _ ->
                timer.Stop()
                prompt |> Option.iter (fun field -> field.Text <- draft.Text |> Option.ofObj |> Option.defaultValue ""))
            rebuild ()
            sendMessage <- send
        page
