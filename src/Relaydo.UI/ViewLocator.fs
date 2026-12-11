namespace Relaydo

open Avalonia.Controls
open Avalonia.Controls.Templates
open Relaydo.ViewModels
open Relaydo.Views

/// Maps view models to views explicitly. No reflection (Type.GetType / Activator), so it survives
/// trimming and AOT on iOS/Android. Add a case for every new view model.
type ViewLocator() =
    interface IDataTemplate with
        member _.Build(data) : Control | null =
            match data with
            | :? MainViewModel -> MainView()
            | null -> null
            | other -> TextBlock(Text = $"No view for {other.GetType().Name}")

        member _.Match(data) = data :? ViewModelBase
