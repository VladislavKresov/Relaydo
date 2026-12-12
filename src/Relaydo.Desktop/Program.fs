namespace Relaydo.Desktop

open System
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Reflection
open System.Security.Cryptography
open System.Text
open System.Threading
open Avalonia
open Relaydo
open Relaydo.Core
open Relaydo.Platform.Desktop
open Relaydo.Platform.Desktop.Windows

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

    let private pairingLink argv =
        argv |> Array.tryFind (fun (arg: string) -> arg.StartsWith("relaydo://", StringComparison.OrdinalIgnoreCase))

    let private run argv (activation: EventWaitHandle | null) =
        let dataDirectory = dataDirOverride argv
        let runtime = AppRuntime.Initialize(DesktopPlatform.Create(dataDirectory))
        App.PendingLink <- pairingLink argv |> Option.toObj
        let processPath = Environment.ProcessPath |> Option.ofObj
        let mutable restartPath: string option = None
#if WINDOWS_PORTABLE
        use http = new HttpClient()
#endif
        if OperatingSystem.IsWindows() then
            let startupExecutable =
                processPath |> Option.filter (fun path ->
                    isNull dataDirectory && activation <> null
                    && String.Equals(Path.GetFileName path, "Relaydo.exe", StringComparison.OrdinalIgnoreCase))
            let startHidden = Array.contains "--startup" argv
            App.ConfigureDesktopWindow <- Action<_>(fun window ->
                let close = WindowsDesktop.attach window runtime.Settings startupExecutable startHidden activation
#if WINDOWS_PORTABLE
                match processPath, Assembly.GetExecutingAssembly().GetName().Version with
                | Some path, NonNull assemblyVersion ->
                    let version = Version(assemblyVersion.Major, assemblyVersion.Minor, assemblyVersion.Build)
                    let updater = WindowsUpdates(http, version)
                    UpdateControls.attach window updater path version (fun () -> restartPath <- Some path; close ())
                | _ -> ()
#else
                close |> ignore
#endif
                )
        let code = buildAvaloniaApp().StartWithClassicDesktopLifetime(argv)
        // Close files of running transfers so they resume cleanly next time.
        runtime.ShutdownAsync().Wait(TimeSpan.FromSeconds 5.0) |> ignore
        code, restartPath

    [<EntryPoint; STAThread>]
    let main argv =
        let code, restartPath =
            if OperatingSystem.IsWindows() && (pairingLink argv).IsNone then
                let profile =
                    match dataDirOverride argv with
                    | null -> "Default"
                    | path ->
                        let directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath path).ToUpperInvariant()
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes directory))
                use activation = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\Relaydo.Desktop.{profile}.Activate")
                use instance = new Mutex(false, $@"Local\Relaydo.Desktop.{profile}.Instance")
                let acquired =
                    try instance.WaitOne(0)
                    with :? AbandonedMutexException -> true
                if acquired then
                    try run argv activation
                    finally instance.ReleaseMutex()
                else
                    if not (Array.contains "--startup" argv) then activation.Set() |> ignore
                    0, None
            else
                run argv null
        match restartPath with
        | None -> ()
        | Some path ->
            let startInfo = ProcessStartInfo(path)
            argv |> Array.iter startInfo.ArgumentList.Add
            use _process = Process.Start(startInfo)
            ()
        code
