namespace Relaydo.Desktop

open System
open Avalonia
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop

module Program =

    /// Used by the Avalonia previewer as well, so it must not touch platform services.
    [<CompiledName "BuildAvaloniaApp">]
    let buildAvaloniaApp () =
        AppBuilder
            .Configure<App>()
            .WithInterFont()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .LogToTrace(areas = Array.empty)

    /// "--data-dir <path>" runs an instance with its own identity and settings
    /// (several devices on one machine while developing).
    let private dataDirOverride (argv: string[]) : string | null =
        match Array.tryFindIndex ((=) "--data-dir") argv with
        | Some i when i + 1 < argv.Length -> argv[i + 1]
        | _ -> null

    [<EntryPoint; STAThread>]
    let main argv =
        let runtime = AppRuntime.Initialize(DesktopPlatform.Create(dataDirOverride argv))
        // "Relaydo relaydo://pair?…" (e.g. from a registered URL handler, stage 6).
        App.PendingLink <- argv |> Array.tryFind (fun a -> a.StartsWith("relaydo://", StringComparison.OrdinalIgnoreCase)) |> Option.toObj
        let code = buildAvaloniaApp().StartWithClassicDesktopLifetime(argv)
        // Close files of running transfers so they resume cleanly next time.
        runtime.ShutdownAsync().Wait(TimeSpan.FromSeconds 5.0) |> ignore
        code
