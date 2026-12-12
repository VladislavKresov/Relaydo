namespace Relaydo.Views

open Avalonia.Controls
open Avalonia.Markup.Xaml

type MainWindow() as this =
    inherit Window()

    do AvaloniaXamlLoader.Load(this)

    member _.AddDesktopTools(control: Control) =
        match this.FindControl<StackPanel>("DesktopTools") with
        | null -> invalidOp "Desktop tools placeholder was not loaded."
        | placeholder -> placeholder.Children.Add(control)
