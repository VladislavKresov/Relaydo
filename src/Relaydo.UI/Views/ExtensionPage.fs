namespace Relaydo.Views

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Relaydo.Core
open Relaydo.ViewModels

module internal ExtensionPage =
    let private text (value: string) =
        TextBlock(Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center)

    let private card (content: Control) =
        let border = Border(Child = content)
        border.Classes.Add "card"
        border

    let private mono = FontFamily(if OperatingSystem.IsWindows() then "Consolas" else "monospace")
    let private codeBackground = SolidColorBrush(Color.Parse "#225F82CC")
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
                run.Background <- codeBackground
            | ReplyMarkup.Language ->
                run.FontFamily <- mono
                run.FontSize <- 12.
                run.FontWeight <- FontWeight.SemiBold
            | ReplyMarkup.Plain -> ()
            spans.Add run
        label.Text <- null
        label.Inlines <- spans

    let private render (action: RemoteActionViewModel) =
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
                let label = text title
                label.Classes.Add "muted"
                label.FontSize <- 12.
                stack.Children.Add label
                if field.Select then
                    let menu = ComboBox(ItemsSource = field.Options, SelectedItem = field.Text, HorizontalAlignment = HorizontalAlignment.Stretch)
                    menu.SelectionChanged.Add(fun _ ->
                        match menu.SelectedItem with
                        | :? string as value -> field.Text <- value
                        | _ -> ())
                    stack.Children.Add menu
                elif field.Switch then
                    let toggle = ToggleSwitch(IsChecked = Nullable field.Flag)
                    toggle.IsCheckedChanged.Add(fun _ -> field.Flag <- toggle.IsChecked.GetValueOrDefault())
                    stack.Children.Add toggle
                else
                    let input = TextBox(Text = field.Text, AcceptsReturn = multi, MaxHeight = 180., TextWrapping = TextWrapping.Wrap)
                    input.TextChanged.Add(fun _ -> field.Text <- input.Text |> Option.ofObj |> Option.defaultValue "")
                    stack.Children.Add input
                stack
        build

    let create (device: string) (action: RemoteActionViewModel) (close: unit -> unit) =
        let layout = action.Layout.Value
        let page = DockPanel(MaxWidth = 850., LastChildFill = true)
        let dock edge (control: Control) =
            DockPanel.SetDock(control, edge)
            page.Children.Add control
        let header = Grid(ColumnDefinitions = ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10., Margin = Thickness(0.,0.,0.,10.))
        let back = Button(Content = "←", FontSize = 19., MinHeight = 44.)
        back.Click.Add(fun _ -> close ())
        header.Children.Add back
        let identity = StackPanel(VerticalAlignment = VerticalAlignment.Center)
        identity.Children.Add(TextBlock(Text = action.Title, FontSize = 19., FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis))
        let origin = TextBlock(Text = device + "  ·  " + action.Descriptor.Id, FontSize = 12., TextTrimming = TextTrimming.CharacterEllipsis)
        origin.Classes.Add "muted"
        identity.Children.Add origin
        Grid.SetColumn(identity, 1)
        header.Children.Add identity
        let reset = Button(Content = "Новый чат", IsVisible = layout.Chat.IsSome, MinHeight = 42.)
        Grid.SetColumn(reset, 2)
        header.Children.Add reset
        dock Dock.Top header
        let historyBar = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 8., Margin = Thickness(0.,0.,0.,5.))
        let picker = ComboBox(HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "История чатов")
        let remove = Button(Content = "Удалить", MinHeight = 38.)
        Grid.SetColumn(remove, 1)
        historyBar.Children.Add picker
        historyBar.Children.Add remove
        if layout.Chat.IsSome then dock Dock.Top historyBar
        let mutable options: PluginChat list = []
        let mutable updating = false
        let syncPicker () =
            if layout.Chat.IsSome then
                updating <- true
                options <- action.Chats.All
                picker.ItemsSource <- options |> List.map (fun chat -> chat.Updated.LocalDateTime.ToString("dd.MM HH:mm") + "  ·  " + chat.Title)
                picker.SelectedIndex <- options |> List.tryFindIndex ((=) action.Chats.Current) |> Option.defaultValue -1
                historyBar.IsVisible <- not options.IsEmpty
                remove.IsVisible <- picker.SelectedIndex >= 0
                remove.Content <- "Удалить"
                updating <- false
        let content = StackPanel(Spacing = 12., Margin = Thickness(0.,4.,0.,10.))
        let scroll = ScrollViewer(Content = content)
        let fields = StackPanel(Spacing = 10.)
        let renderFields () =
            fields.Children.Clear()
            for widget in layout.Widgets do fields.Children.Add(render action widget)
        renderFields ()
        if layout.DynamicChoices then
            let toolbar = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 8., Margin = Thickness(0.,0.,0.,6.))
            let refresh = Button(Content = "Обновить")
            let toggle = Button(Content = "Параметры  ▴", HorizontalAlignment = HorizontalAlignment.Stretch)
            let message = text ""
            message.Classes.Add "muted"
            message.FontSize <- 12.
            let summary () =
                let selected =
                    action.Fields |> List.filter _.Select |> List.map _.Text |> String.concat " · "
                toggle.Content <- if fields.IsVisible then "Параметры  ▴" else selected + "  ▾"
            toggle.Click.Add(fun _ ->
                fields.IsVisible <- not fields.IsVisible
                summary ())
            let reload () =
                if refresh.IsEnabled then
                    refresh.IsEnabled <- false
                    message.Text <- "Загрузка параметров…"
                    message.IsVisible <- true
                    task {
                        try
                            try
                                let! info = action.ReloadChoicesAsync()
                                renderFields ()
                                summary ()
                                message.Text <- info
                            with _ -> message.Text <- "Параметры недоступны. Повторите обновление."
                        finally
                            refresh.IsEnabled <- true
                            message.IsVisible <- not (String.IsNullOrEmpty message.Text)
                    } |> ignore
            refresh.Click.Add(fun _ -> reload ())
            page.AttachedToVisualTree.Add(fun _ -> reload ())
            toolbar.Children.Add toggle
            Grid.SetColumn(refresh, 1)
            toolbar.Children.Add refresh
            dock Dock.Top toolbar
            dock Dock.Top message
        if layout.Chat.IsSome then
            dock Dock.Top (ScrollViewer(Content = fields, MaxHeight = 135., Margin = Thickness(0.,0.,0.,8.)))
        else content.Children.Add fields
        let footer = StackPanel(Spacing = 6.)
        let status = text ""
        status.Classes.Add "muted"
        footer.Children.Add status
        let bar = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 8.)
        let submit = Button(Content = layout.Submit, MinHeight = 46., VerticalAlignment = VerticalAlignment.Bottom)
        submit.Classes.Add "accent"
        let cancel = Button(Content = "Стоп", IsVisible = false, MinHeight = 46., VerticalAlignment = VerticalAlignment.Bottom)
        for button in [submit; cancel] do
            Grid.SetColumn(button, 1)
            bar.Children.Add button
        let draft = TextBox(AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 46., MaxHeight = 120.)
        let prompt = layout.Chat |> Option.map (fun (key, hint) ->
            let field = action.Fields |> List.find (fun item -> item.Name = key)
            draft.PlaceholderText <- hint
            draft.Text <- field.Text
            bar.Children.Add draft
            field)
        footer.Children.Add bar
        dock Dock.Bottom footer
        page.Children.Add scroll
        let timer = DispatcherTimer(Interval = TimeSpan.FromMilliseconds 100.)
        let mutable active = if action.Shared then None elif prompt.IsSome then action.Turns |> Seq.tryLast |> Option.map snd else action.CurrentRun
        let mutable result = SelectableTextBlock()
        let mutable follow = true
        let bubble outgoing value =
            let label = SelectableTextBlock(Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 15.)
            let tile = card label
            if outgoing then
                tile.Classes.Add "bubble"
                tile.Classes.Add "out"
            else
                tile.HorizontalAlignment <- HorizontalAlignment.Left
            content.Children.Add tile
            label
        let mutable sendMessage = ignore
        draft.AddHandler(InputElement.KeyDownEvent, EventHandler<KeyEventArgs>(fun _ e ->
            if not (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) && e.Key = Key.Enter && e.KeyModifiers = KeyModifiers.None then
                e.Handled <- true
                sendMessage ()), Interactivity.RoutingStrategies.Tunnel)
        scroll.ScrollChanged.Add(fun e ->
            if e.ExtentDelta.Y <> 0. && follow then scroll.ScrollToEnd()
            elif e.OffsetDelta.Y <> 0. then follow <- scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 25.)
        if action.Shared then
            origin.Text <- device + "  ·  Общие чаты"
            let mutable selected = Guid.Empty
            let mutable count = 0
            let mutable offset = 0
            let mutable busy = false
            let mutable pending = false
            let mutable revision = 0
            let mutable attached = false
            let mutable entries: (Guid * string) list = []
            let preceding = Button(Content = "Предыдущие сообщения", HorizontalAlignment = HorizontalAlignment.Center)
            let latest = Button(Content = "К последним сообщениям", HorizontalAlignment = HorizontalAlignment.Center)
            let mutable browsing = false
            let setStatus value =
                status.Text <- value
                status.IsVisible <- not (String.IsNullOrEmpty value)
            let controls () =
                reset.IsEnabled <- not pending
                picker.IsEnabled <- not pending
                remove.IsVisible <- selected <> Guid.Empty && action.IsHost
                remove.IsEnabled <- not busy && not pending
                fields.IsEnabled <- not busy
                submit.IsVisible <- not busy
                submit.IsEnabled <- not pending
                cancel.IsEnabled <- not pending
            let updatePicker items =
                updating <- true
                if entries <> items then
                    entries <- items
                    picker.ItemsSource <- entries |> List.map snd
                picker.SelectedIndex <- entries |> List.tryFindIndex (fun (id, _) -> id = selected) |> Option.defaultValue -1
                historyBar.IsVisible <- not entries.IsEmpty
                updating <- false
            let show (data: SharedPage) =
                content.Children.Clear()
                offset <- data.Earlier
                if offset > 0 then content.Children.Add preceding
                if data.Turns.IsEmpty then
                    let empty = StackPanel(Spacing = 8., Margin = Thickness(8.,40.,8.,12.))
                    let intro = text "Новый общий чат"
                    intro.FontWeight <- FontWeight.SemiBold
                    intro.FontSize <- 23.
                    empty.Children.Add intro
                    let hint = text "Переписка хранится на компьютере с плагином. Её видят устройства с доступом к общей истории."
                    hint.Classes.Add "muted"
                    empty.Children.Add hint
                    content.Children.Add empty
                for turn in data.Turns do
                    bubble true turn.Question |> ignore
                    result <- bubble false (if turn.Answer = "" then "…" else turn.Answer)
                    if not turn.Running && not turn.Failed && turn.Answer <> "" then formatReply result turn.Answer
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
                        setStatus "Загрузка…"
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
                                            if value <> "" then result.Text <- value
                                        else show data
                                    cancel.IsVisible <- data.CanCancel
                                    if not background || not same then remove.Content <- "Удалить"
                                    setStatus (if data.Warning <> "" then data.Warning elif busy then "Формируется ответ…" else "")
                            with ex ->
                                if current = revision then
                                    setStatus ex.Message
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
                    if String.IsNullOrWhiteSpace draft.Text then setStatus "Введите сообщение"
                    else request "send" selected
            submit.Click.Add(fun _ -> sendMessage ())
            cancel.Click.Add(fun _ -> request "cancel" selected)
            reset.Click.Add(fun _ ->
                draft.Text <- ""
                request "read" Guid.Empty)
            picker.SelectionChanged.Add(fun _ ->
                let i = picker.SelectedIndex
                if not updating && i >= 0 && i < entries.Length && fst entries[i] <> selected then
                    draft.Text <- ""
                    request "read" (fst entries[i]))
            remove.Click.Add(fun _ ->
                if string remove.Content = "Удалить" then remove.Content <- "Удалить для всех?"
                else request "delete" selected)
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
            let earlier = Button(Content = "Показать предыдущие сообщения", HorizontalAlignment = HorizontalAlignment.Center)
            let rebuild () =
                syncPicker ()
                if prompt.IsSome then
                    content.Children.Clear()
                    let turns = action.Turns
                    if turns.IsEmpty then
                        let empty = StackPanel(Spacing = 8., Margin = Thickness(8.,45.,8.,12.))
                        let intro = text "Чем могу помочь?"
                        intro.FontSize <- 24.
                        intro.FontWeight <- FontWeight.SemiBold
                        empty.Children.Add intro
                        let hint = text ("Диалог ведётся через " + device + ".")
                        hint.Classes.Add "muted"
                        empty.Children.Add hint
                        content.Children.Add empty
                    if turns.Length > visibleTurns then content.Children.Add earlier
                    for q, run in turns |> List.skip (max 0 (turns.Length - visibleTurns)) do
                        bubble true q |> ignore
                        result <- bubble false run.Output
                        if not run.IsRunning && not run.Failed then formatReply result run.Output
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
                    let value = run.Output
                    let shown = if value <> "" then value elif busy then "…" else "Нет ответа"
                    if result.Text <> shown then result.Text <- shown
                    if not busy && not run.Failed && prompt.IsSome && value <> "" then formatReply result value
                    status.Text <- if busy then "Выполняется…" elif run.Failed then "Выполнение прервано" else ""
                | None -> status.Text <- ""
                if prompt.IsSome && action.Chats.Warning <> "" then status.Text <- action.Chats.Warning
                historyBar.IsEnabled <- not busy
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
                        status.Text <- ex.Message
                        status.IsVisible <- true
            submit.Click.Add(fun _ -> send ())
            cancel.Click.Add(fun _ -> active |> Option.iter _.Cancel())
            let switchChat () =
                visibleTurns <- 20
                active <- action.Turns |> List.tryLast |> Option.map snd
                draft.Text <- ""
                rebuild ()
                refresh ()
            reset.Click.Add(fun _ ->
                action.Chats.New()
                switchChat ())
            picker.SelectionChanged.Add(fun _ ->
                let index = picker.SelectedIndex
                if not updating && index >= 0 && index < options.Length && options[index] <> action.Chats.Current then
                    action.Chats.Open options[index]
                    switchChat ())
            remove.Click.Add(fun _ ->
                if string remove.Content = "Удалить" then remove.Content <- "Подтвердить"
                else
                    try
                        action.Chats.DeleteCurrent()
                        switchChat ()
                    with _ ->
                        status.Text <- "Не удалось удалить диалог"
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
