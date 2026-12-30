namespace Relaydo

open System
open Avalonia.Threading

/// Bridge to the Android session service. No persistent switch: the native service
/// owns the state, including permission results and the notification's Stop action.
[<AbstractClass; Sealed>]
type BackgroundMode private () =
    static let mutable read = Func<bool>(fun () -> false)
    static let mutable write = Action<bool>(ignore)
    static let mutable visible = true
    static let changed = Event<unit>()
    static let visibility = Event<bool>()

    static member Register(isEnabled: Func<bool>, setEnabled: Action<bool>) =
        read <- isEnabled
        write <- setEnabled

    static member Refresh() =
        // Post even on the UI thread so the native permission callback cannot
        // change a toggle while its own click is still being processed.
        Dispatcher.UIThread.Post(fun () -> changed.Trigger())

    static member SetVisible(value: bool) =
        let update () =
            if value <> visible then
                visible <- value
                visibility.Trigger value
        if Dispatcher.UIThread.CheckAccess() then update ()
        else Dispatcher.UIThread.Post(fun () -> update ())

    static member internal Visible = visible
    static member internal VisibilityChanged = visibility.Publish
    static member internal Changed = changed.Publish
    static member internal Enabled = read.Invoke()
    static member internal Request(value: bool) =
        write.Invoke value
        BackgroundMode.Refresh()