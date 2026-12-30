namespace Relaydo

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Markup.Xaml
open Relaydo.Core
open Relaydo.ViewModels
open Relaydo.Views

/// The heads call AppRuntime.Initialize before Avalonia starts; the previewer runs without it.
type App() =
    inherit Application()

    // One view model per process: on Android the activity (and its view) can be recreated.
    let viewModel =
        lazy
            (match AppRuntime.Current with
             | null -> MainViewModel(None)
             | runtime -> MainViewModel(Some runtime))

    /// relaydo://pair links passed on the command line (desktop) before the UI existed.
    static member val PendingLink: string | null = null with get, set

    static member val ConfigureDesktopWindow: Action<MainWindow> | null = null with get, set

    override this.Initialize() =
        this.Name <- "Relaydo"
        AvaloniaXamlLoader.Load(this)
        Locale.Initialize(this)

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop ->
            let window = MainWindow(DataContext = viewModel.Value)
            match App.ConfigureDesktopWindow with
            | null -> ()
            | configure -> configure.Invoke(window)
            desktop.MainWindow <- window
        | :? IActivityApplicationLifetime as activity -> // Android
            activity.MainViewFactory <- fun () -> MainView(DataContext = viewModel.Value) :> Control
        | :? ISingleViewApplicationLifetime as single -> // iOS
            single.MainView <- MainView(DataContext = viewModel.Value)
        | _ -> ()

        // Links opened from outside: the camera app scanning a pairing QR (Android, iOS).
        match this.TryGetFeature(typeof<IActivatableLifetime>) with
        | :? IActivatableLifetime as activatable ->
            activatable.Activated.Add(fun e ->
                match e with
                | :? ProtocolActivatedEventArgs as p when p.Kind = ActivationKind.OpenUri ->
                    viewModel.Value.HandleLink(string p.Uri)
                | _ -> ())
        | _ -> ()

        match App.PendingLink with
        | null -> ()
        | link ->
            App.PendingLink <- null
            viewModel.Value.HandleLink link

        base.OnFrameworkInitializationCompleted()
