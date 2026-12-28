namespace Relaydo.Views

open System
open System.Collections.Generic
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Layout
open Relaydo.Core

module internal DesktopGestures =
    let private vk (key: Key) =
        match key with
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

    let attach (image: Image) (pan: ScrollViewer) (tools: StackPanel) (controller: DesktopController) =
        let send kind value (x,y) = controller.Send { Kind = kind; Value = value; X = x; Y = y }
        let key kind value = send kind value (0us,0us)
        let press code =
            key InputKind.KeyDown code
            key InputKind.KeyUp code
        let move kind button (p: Point) =
            if not (isNull image.Source) then
                let size = (nonNull image.Source).Size
                let bounds = image.Bounds
                let scale = min (bounds.Width / size.Width) (bounds.Height / size.Height)
                let map pos area extent =
                    let length = extent * scale
                    let v = (pos - (area-length)*0.5) / length
                    uint16 (Math.Round(65535. * Math.Clamp(v,0.,1.)))
                if scale > 0. then
                    send kind button (map p.X bounds.Width size.Width, map p.Y bounds.Height size.Height)
        let inside (p: Point) =
            if isNull image.Source then false
            else
                let size = (nonNull image.Source).Size
                let b = image.Bounds
                let scale = min (b.Width/size.Width) (b.Height/size.Height)
                abs (2.*p.X-b.Width) <= scale*size.Width && abs (2.*p.Y-b.Height) <= scale*size.Height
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
        let reset () =
            key InputKind.Reset 0
            points.Clear()
            drag <- false
            multi <- false
            mouseDown <- false
        image.Focusable <- true
        image.LostFocus.Add(fun _ -> reset ())
        image.PointerCaptureLost.Add(fun e ->
            if points.ContainsKey e.Pointer.Id || mouseDown then reset ())
        image.KeyDown.Add(fun e ->
            let code = vk e.Key
            if code > 0 then
                key InputKind.KeyDown code
                e.Handled <- true)
        image.KeyUp.Add(fun e ->
            let code = vk e.Key
            if code > 0 then
                key InputKind.KeyUp code
                e.Handled <- true)
        image.PointerPressed.Add(fun e ->
            let p = e.GetPosition image
            if inside p then
                image.Focus() |> ignore
                e.Pointer.Capture image
                if e.Pointer.Type = PointerType.Touch then
                    points[e.Pointer.Id] <- p
                    if points.Count = 1 then
                        start <- p
                        time <- Environment.TickCount64
                        multi <- false
                        scroll <- 0.
                    else
                        multi <- true
                        if drag then
                            move InputKind.Up 1 start
                            drag <- false
                else
                    mouseDown <- true
                    move InputKind.Down (button (e.GetCurrentPoint image).Properties.PointerUpdateKind) p
                e.Handled <- true)
        image.PointerMoved.Add(fun e ->
            let p = e.GetPosition image
            if e.Pointer.Type <> PointerType.Touch then
                if image.IsFocused && (inside p || mouseDown) then move InputKind.Move 0 p
            elif points.ContainsKey e.Pointer.Id then
                let old = points[e.Pointer.Id]
                points[e.Pointer.Id] <- p
                if multi && points.Count = 2 then
                    scroll <- scroll + (p.Y-old.Y)*0.5
                    if abs scroll >= 20. then
                        move InputKind.Wheel (120 * sign scroll) p
                        scroll <- 0.
                elif not multi then
                    if not drag && (abs (p.X-start.X) > 7. || abs (p.Y-start.Y) > 7.) then
                        drag <- true
                        move InputKind.Down 1 start
                    if drag then move InputKind.Move 0 p
                e.Handled <- true)
        image.PointerReleased.Add(fun e ->
            let p = e.GetPosition image
            if e.Pointer.Type = PointerType.Touch then
                if points.Remove e.Pointer.Id && not multi then
                    if drag then move InputKind.Up 1 p
                    else click (if Environment.TickCount64-time >= 500L then 2 else 1) p
                    drag <- false
            elif mouseDown then
                move InputKind.Up (button (e.GetCurrentPoint image).Properties.PointerUpdateKind) p
                mouseDown <- false
            e.Pointer.Capture null
            e.Handled <- true)
        image.PointerWheelChanged.Add(fun e ->
            let p = e.GetPosition image
            if inside p then
                move InputKind.Wheel (Math.Clamp(int (120.*e.Delta.Y),-1200,1200)) p
                e.Handled <- true)

        let row = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 6.)
        let entry = TextBox(PlaceholderText = "Текст для ПК", MaxLength = 256)
        let submit = Button(Content = "Ввести")
        let commit () =
            for c in (entry.Text |> Option.ofObj |> Option.defaultValue "") do
                if not (Char.IsControl c) then key InputKind.Character (int c)
            entry.Text <- ""
        submit.Click.Add(fun _ -> commit ())
        entry.KeyDown.Add(fun e ->
            if e.Key = Key.Enter then
                commit ()
                press 13
                e.Handled <- true)
        Grid.SetColumn(submit,1)
        row.Children.Add entry
        row.Children.Add submit
        let shortcuts = WrapPanel(ItemSpacing = 5., LineSpacing = 4.)
        for label, code in [ "Esc",27; "Tab",9; "←",37; "↑",38; "↓",40; "→",39; "⌫",8; "Enter",13 ] do
            let b = Button(Content = label, Padding = Thickness(9.,6.))
            b.Click.Add(fun _ -> press code)
            shortcuts.Children.Add b
        tools.Children.Add row
        tools.Children.Add shortcuts
        tools.IsVisible <- OperatingSystem.IsAndroid()
        if not (OperatingSystem.IsAndroid()) then image.Focus() |> ignore
        let root = TopLevel.GetTopLevel pan
        match root with
        | :? Window as window ->
            let sub = window.Deactivated.Subscribe(fun _ -> reset ())
            image.DetachedFromVisualTree.Add(fun _ -> sub.Dispose())
        | _ -> ()
