namespace Relaydo.Views

open System
open System.Collections.Generic
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Controls.Primitives
open Avalonia.Interactivity
open Avalonia.Media
open Relaydo
open Relaydo.Core

module internal DesktopGestures =
    let private tr ru en = Locale.Text(ru, en)

    let private vk (key: Key) =
        match key with
        | Key.Escape -> 27 | Key.LWin -> 91 | Key.RWin -> 92 | Key.Apps -> 93
        | Key.NumLock -> 144 | Key.Scroll -> 145
        | Key.Pause -> 19 | Key.PrintScreen -> 44
        | Key.Back -> 8 | Key.Tab -> 9 | Key.Enter -> 13 | Key.CapsLock -> 20
        | Key.Space -> 32 | Key.PageUp -> 33 | Key.PageDown -> 34 | Key.End -> 35 | Key.Home -> 36
        | Key.Left -> 37 | Key.Up -> 38 | Key.Right -> 39 | Key.Down -> 40
        | Key.Insert -> 45 | Key.Delete -> 46
        | Key.LeftShift -> 160 | Key.RightShift -> 161 | Key.LeftCtrl -> 162 | Key.RightCtrl -> 163
        | Key.LeftAlt -> 164 | Key.RightAlt -> 165
        | k when k >= Key.A && k <= Key.Z -> 65 + int k - int Key.A
        | k when k >= Key.D0 && k <= Key.D9 -> 48 + int k - int Key.D0
        | k when k >= Key.NumPad0 && k <= Key.Divide -> 96 + int k - int Key.NumPad0
        | k when k >= Key.F1 && k <= Key.F12 -> 112 + int k - int Key.F1
        | k when k >= Key.OemSemicolon && k <= Key.OemTilde -> 186 + int k - int Key.OemSemicolon
        | k when k >= Key.OemOpenBrackets && k <= Key.OemQuotes -> 219 + int k - int Key.OemOpenBrackets
        | _ -> 0

    let private keyboard (tools: StackPanel) phone linuxHost (key: InputKind -> int -> unit) =
        let modifiers = ResizeArray<int*ToggleButton>()
        let chord (keys: int list) =
            let held = [for k,toggle in modifiers do if toggle.IsChecked.GetValueOrDefault() then yield k]
            let codes = List.distinct (held @ keys)
            for k in codes do key InputKind.KeyDown k
            for k in List.rev codes do key InputKind.KeyUp k
            for _,toggle in modifiers do toggle.IsChecked <- Nullable false
        let keyboard = StackPanel(Spacing = 4.)
        let special = StackPanel(Spacing = 4.)
        let tabs = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 4.)
        let line (parent: Panel) =
            let strip = StackPanel(Orientation = Orientation.Horizontal, Spacing = 6.)
            let view = ScrollViewer(Content = strip, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto)
            parent.Children.Add view
            strip
        let add (strip: StackPanel) (label: string) codes =
            let b = Button(Content = label, Padding = Thickness(12.,6.), MinHeight = 42., MinWidth = 42., HorizontalContentAlignment = HorizontalAlignment.Center)
            b.Click.Add(fun _ -> chord codes)
            strip.Children.Add b
        let row = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 6.)
        let entry = TextBox(PlaceholderText = (if phone then tr "Ввод текста · Android 13+" "Text input · Android 13+" else tr "Текст для ПК" "Text for the PC"), MaxLength = 256)
        let submit = Button(Content = tr "Ввести" "Type", MinHeight = 42.)
        submit.Classes.Add "primary"
        let commit () =
            for c in (entry.Text |> Option.ofObj |> Option.defaultValue "") do
                if not (Char.IsControl c) then key InputKind.Character (int c)
            entry.Text <- ""
        submit.Click.Add(fun _ -> commit ())
        entry.KeyDown.Add(fun e ->
            if e.Key = Key.Enter then
                commit ()
                chord [13]
                e.Handled <- true)
        Grid.SetColumn(submit,1)
        row.Children.Add entry
        row.Children.Add submit
        let system = line tabs
        if phone then
            for label,k in [tr "Назад" "Back",27; tr "Домой" "Home",36; tr "Недавние" "Recents",93
                            tr "Уведомления" "Notifications",112; tr "Настройки" "Settings",113] do
                add system label [k]
        else
            let meta = if linuxHost then "Super" else "Win"
            // Keep a single Super press in reach without scrolling on narrow phones.
            // A separate sticky modifier builds chords without opening Start first.
            let start = Button(Content = meta, Padding = Thickness(10.,6.), MinHeight = 42., MinWidth = 48.,
                               HorizontalContentAlignment = HorizontalAlignment.Center)
            ToolTip.SetTip(start, if linuxHost then tr "Обзор" "Overview" else tr "Открыть меню Пуск" "Open Start")
            start.Click.Add(fun _ ->
                for _,toggle in modifiers do toggle.IsChecked <- Nullable false
                chord [91])
            system.Children.Add start
            for label,k in [meta + "+",91; "Ctrl",162; "Alt",164; "Shift",160] do
                let t = ToggleButton(Content = label, Padding = Thickness(12.,6.), MinHeight = 42., MinWidth = 42., HorizontalContentAlignment = HorizontalAlignment.Center)
                modifiers.Add(k,t)
                system.Children.Add t
            let extra = if linuxHost then "Ctrl+Alt+T",[162;164;84] else "Ctrl+Shift+Esc",[162;160;27]
            for label,keys in ["Alt+Tab",[164;9]; meta + "+D",[91;68]; meta + "+E",[91;69]; "Alt+F4",[164;115]
                               extra; "Ctrl+C",[162;67]; "Ctrl+V",[162;86]] do
                add system label keys
        let nav = line special
        for label,k in ["Esc",27;"Tab",9;"←",37;"↑",38;"↓",40;"→",39;"⌫",8;"Enter",13;"Del",46;tr "Пробел" "Space",32] do
            add nav label [k]
        if not phone then
            for label,k in ["Home",36;"End",35;"PgUp",33;"PgDn",34;"Ins",45;"Caps",20;tr "Меню" "Menu",93
                            "PrtSc",44;"Pause",19;"Num Lock",144;"Scroll Lock",145] do
                add nav label [k]
            let fn = line special
            for i = 1 to 12 do add fn $"F{i}" [111+i]
        // Keep all letters visible across the width of a phone. Stagger the
        // shorter rows with star-sized spacers, independent of screen rotation.
        let keyButton (caption: string) =
            Button(Content = caption, Padding = Thickness 0., MinHeight = 38., MinWidth = 0., HorizontalAlignment = HorizontalAlignment.Stretch,
                   HorizontalContentAlignment = HorizontalAlignment.Center)
        let russian = ToggleButton(Content = "RU", MinHeight = 38., Padding = Thickness(4.,0.), HorizontalAlignment = HorizontalAlignment.Stretch,
                                   HorizontalContentAlignment = HorizontalAlignment.Center)
        let shift = ToggleButton(Content = "Shift", MinHeight = 38., Padding = Thickness(4.,0.), HorizontalAlignment = HorizontalAlignment.Stretch,
                                 HorizontalContentAlignment = HorizontalAlignment.Center)
        let letters = StackPanel(Spacing = 4.)
        let rebuild () =
            let ru = russian.IsChecked.GetValueOrDefault()
            letters.Children.Clear()
            let addRow (latin: string) (cyrillic: string) (extra: int list) =
                let captions = if ru then cyrillic else latin
                let keys = [ for ch in latin -> int ch ] @ (if ru then extra else [])
                let width = if ru then 12 else 10
                let inset = float (width - captions.Length) / 2.
                let row = Grid(ColumnSpacing = 3.)
                let column weight = row.ColumnDefinitions.Add(ColumnDefinition(weight, GridUnitType.Star))
                if inset > 0. then column inset
                for caption,code in Seq.zip captions keys do
                    let b = keyButton (string caption)
                    b.Click.Add(fun _ ->
                        if phone then
                            let ch = if shift.IsChecked.GetValueOrDefault() then caption else Char.ToLowerInvariant caption
                            key InputKind.Character (int ch)
                            shift.IsChecked <- Nullable false
                        else chord [code])
                    Grid.SetColumn(b,row.ColumnDefinitions.Count)
                    column 1.
                    row.Children.Add b
                if inset > 0. then column inset
                letters.Children.Add row
            // PC hosts receive physical key positions, including OEM keys.
            // Android's input connection accepts the selected character.
            addRow "1234567890" "1234567890Ё" [192]
            addRow "QWERTYUIOP" "ЙЦУКЕНГШЩЗХЪ" [219;221]
            addRow "ASDFGHJKL" "ФЫВАПРОЛДЖЭ" [186;222]
            addRow "ZXCVBNM" "ЯЧСМИТЬБЮ" [188;190]
        rebuild ()
        russian.Click.Add(fun _ -> rebuild ())
        ToolTip.SetTip(russian,
            if phone then tr "Русская раскладка" "Russian layout"
            else tr "Русские подписи клавиш · раскладка меняется на удалённом ПК" "Russian key labels · switch the layout on the remote PC")
        let bottom = Grid(ColumnDefinitions = ColumnDefinitions("1.2*,1.5*,3*,1.5*,1.8*"), ColumnSpacing = 4.)
        let addBottom i (control: Control) =
            Grid.SetColumn(control,i)
            bottom.Children.Add control
        addBottom 0 russian
        if phone then addBottom 1 shift
        else
            let tab = keyButton "Tab"
            tab.Click.Add(fun _ -> chord [9])
            addBottom 1 tab
        for i,caption,code in [2,tr "Пробел" "Space",32; 3,"⌫",8; 4,"Enter",13] do
            let b = keyButton caption
            b.Click.Add(fun _ -> chord [code])
            addBottom i b
        keyboard.Children.Add letters
        keyboard.Children.Add bottom
        let switch = keyButton ""
        switch.MinWidth <- 52.
        switch.Classes.Add "soft"
        Grid.SetColumn(switch,1)
        tabs.Children.Add switch
        let showSpecial value =
            keyboard.IsVisible <- not value
            special.IsVisible <- value
            switch.Content <- if value then "ABC" else "Fn"
            ToolTip.SetTip(switch, if value then tr "Буквы и цифры" "Letters and numbers" else tr "Системные клавиши" "System keys")
        switch.Click.Add(fun _ -> showSpecial keyboard.IsVisible)
        showSpecial phone
        tools.Children.Add tabs
        tools.Children.Add keyboard
        tools.Children.Add special
        tools.Children.Add row

    let attach (service: RemoteDesktopService) (surface: Border) (viewport: DesktopViewport) (layout: unit -> unit)
               (tools: StackPanel) (release: unit -> unit) (hint: TextBlock) phone linuxHost (controller: DesktopController option) =
        let send kind value (x,y) =
            controller |> Option.iter (fun c -> c.Send { Kind = kind; Value = value; X = x; Y = y })
        let key kind value = send kind value (0us,0us)
        let move kind button (p: Point) = send kind button (viewport.Map(p.X,p.Y))
        let inside (p: Point) = viewport.Contains(p.X,p.Y)
        let click b p =
            move InputKind.Down b p
            move InputKind.Up b p
        let button = function
            | PointerUpdateKind.RightButtonPressed | PointerUpdateKind.RightButtonReleased -> 2
            | PointerUpdateKind.MiddleButtonPressed | PointerUpdateKind.MiddleButtonReleased -> 3
            | _ -> 1
        let points = Dictionary<int,Point>()
        let mutable start = Point()
        let mutable time = 0L
        let mutable drag = false
        let mutable multi = false
        let mutable scroll = 0.
        let mutable mouseDown = false
        let mutable panning = false
        let mutable pinching = false
        let mutable distance = 0.
        let mutable previous = Point()
        let mutable capture: IDisposable option = None
        let mutable active = true
        let linuxClient = OperatingSystem.IsLinux() && not (OperatingSystem.IsAndroid())
        let showFocus = controller.IsSome && (OperatingSystem.IsWindows() || linuxClient)
        let localHint () =
            if showFocus && active then hint.Text <- tr "Ввод на этом ПК · нажмите на экран для управления" "Local input · click the screen to control"
        localHint ()
        let held = HashSet<int>()
        let reset () =
            capture |> Option.iter _.Dispose()
            capture <- None
            localHint ()
            held.Clear()
            key InputKind.Reset 0
            points.Clear()
            drag <- false
            multi <- false
            mouseDown <- false
            panning <- false
        let sendKey code down =
            if active then
                if down then
                    held.Add code |> ignore
                    key InputKind.KeyDown code
                elif held.Remove code then key InputKind.KeyUp code
        let ctrl () = held.Contains 162 || held.Contains 163
        let alt () = held.Contains 164 || held.Contains 165
        let root = TopLevel.GetTopLevel surface
        let focus () =
            if active && controller.IsSome && surface.IsFocused && capture.IsNone then
                match service.CaptureShortcuts, root with
                | NonNull bind, (:? Window as window) when window.IsActive ->
                    try
                        let hwnd = (nonNull (window.TryGetPlatformHandle())).Handle
                        capture <- Some(bind.Invoke(hwnd,Action<int,bool>(sendKey)))
                        hint.Text <- tr "Ввод на хосте · Ctrl + Alt + F12 для возврата" "Remote input · Ctrl + Alt + F12 to release"
                    with _ -> hint.Text <- tr "Сочетания доступны на панели клавиш" "Use the keyboard panel for system shortcuts"
                | _ when linuxClient ->
                    hint.Text <- tr "Ввод на хосте · системные сочетания на панели клавиш" "Remote input · use the keyboard panel for system shortcuts"
                | _ -> ()
        surface.Focusable <- true
        surface.GotFocus.Add(fun _ -> focus ())
        surface.LostFocus.Add(fun _ -> reset ())
        surface.PointerCaptureLost.Add(fun e ->
            if points.ContainsKey e.Pointer.Id || mouseDown || panning then reset ())
        if controller.IsSome then
            keyboard tools phone linuxHost key
            tools.IsVisible <- phone && surface.Bounds.Height > 550.
            let route down (e: KeyEventArgs) =
                let code = vk e.Key
                if active && code > 0 then
                    e.Handled <- not (phone && ((code >= 48 && code <= 90) || code >= 186 || code = 32))
                    if down && code = 123 && ctrl () && alt () then release ()
                    elif code = 122 && ctrl () && alt () then e.Handled <- false
                    elif not (phone && ((code >= 48 && code <= 90) || code >= 186 || code = 32)) then sendKey code down
            surface.AddHandler(InputElement.KeyDownEvent, EventHandler<KeyEventArgs>(fun _ e -> route true e),RoutingStrategies.Tunnel)
            surface.AddHandler(InputElement.KeyUpEvent, EventHandler<KeyEventArgs>(fun _ e -> route false e),RoutingStrategies.Tunnel)
            if phone then
                surface.TextInput.Add(fun e ->
                    if active && not (isNull e.Text) then
                        for c in nonNull e.Text do
                            if not (Char.IsControl c) then key InputKind.Character (int c)
                        e.Handled <- true)
        let centreDistance () =
            let pair = points.Values |> Seq.take 2 |> Seq.toArray
            let a,b = pair[0],pair[1]
            Point((a.X+b.X)/2.,(a.Y+b.Y)/2.), max 1. (Math.Sqrt((a.X-b.X)**2. + (a.Y-b.Y)**2.))
        let transform factor (before: Point) (after: Point) =
            viewport.Transform(factor,before.X,before.Y,after.X,after.Y)
            layout ()
        surface.PointerPressed.Add(fun e ->
            let p = e.GetPosition surface
            if active && (inside p || e.Pointer.Type = PointerType.Touch) then
                surface.Focus() |> ignore
                focus ()
                e.Pointer.Capture surface
                if e.Pointer.Type = PointerType.Touch then
                    points[e.Pointer.Id] <- p
                    if points.Count = 1 then
                        start <- p
                        time <- Environment.TickCount64
                        multi <- false
                        scroll <- 0.
                        pinching <- false
                    else
                        multi <- true
                        let center,d = centreDistance ()
                        previous <- center
                        distance <- d
                        if drag then
                            key InputKind.Reset 0
                            drag <- false
                else
                    let b = button (e.GetCurrentPoint surface).Properties.PointerUpdateKind
                    panning <- controller.IsNone || (b=3 && viewport.Zoom>1.)
                    previous <- p
                    if not panning then
                        mouseDown <- true
                        move InputKind.Down b p
                e.Handled <- true)
        surface.PointerMoved.Add(fun e ->
            let p = e.GetPosition surface
            if e.Pointer.Type <> PointerType.Touch then
                if panning then
                    transform 1. previous p
                    previous <- p
                elif surface.IsFocused && (inside p || mouseDown) then move InputKind.Move 0 p
            elif points.ContainsKey e.Pointer.Id then
                let old = points[e.Pointer.Id]
                points[e.Pointer.Id] <- p
                if multi && points.Count = 2 then
                    let center,d = centreDistance ()
                    if abs (d-distance) >= 6. then pinching <- true
                    if pinching || viewport.Zoom > 1. || controller.IsNone then
                        transform (if pinching then d/distance else 1.) previous center
                        if pinching then distance <- d
                    else
                        scroll <- scroll + (center.Y-previous.Y)
                        if abs scroll >= 20. then
                            move InputKind.Wheel (120 * sign scroll) center
                            scroll <- 0.
                    previous <- center
                elif not multi then
                    if controller.IsNone then transform 1. old p
                    elif inside start then
                        if not drag && (abs (p.X-start.X) > 7. || abs (p.Y-start.Y) > 7.) then
                            drag <- true
                            move InputKind.Down 1 start
                        if drag then move InputKind.Move 0 p
                e.Handled <- true)
        surface.PointerReleased.Add(fun e ->
            let p = e.GetPosition surface
            if e.Pointer.Type = PointerType.Touch then
                if points.Remove e.Pointer.Id && not multi && inside start then
                    if drag then move InputKind.Up 1 p
                    elif inside p then click (if Environment.TickCount64-time >= 500L then 2 else 1) p
                    drag <- false
            elif mouseDown then
                move InputKind.Up (button (e.GetCurrentPoint surface).Properties.PointerUpdateKind) p
                mouseDown <- false
            panning <- false
            e.Pointer.Capture null
            e.Handled <- true)
        surface.PointerWheelChanged.Add(fun e ->
            let p = e.GetPosition surface
            if inside p then
                if controller.IsNone || ctrl () || e.KeyModifiers.HasFlag KeyModifiers.Control then
                    transform (1.2 ** e.Delta.Y) p p
                else move InputKind.Wheel (Math.Clamp(int (120.*e.Delta.Y),-1200,1200)) p
                e.Handled <- true)
        let subscriptions =
            match root with
            | :? Window as window ->
                [window.Deactivated.Subscribe(fun _ -> reset ())
                 window.Activated.Subscribe(fun _ -> focus ())]
            | _ -> []
        if not (OperatingSystem.IsAndroid()) then surface.Focus() |> ignore
        { new IDisposable with
            member _.Dispose() =
                active <- false
                subscriptions |> List.iter _.Dispose()
                reset () }
