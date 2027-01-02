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
open Relaydo.Platform.Desktop.Linux

module Program =

    /// Used by the Avalonia previewer as well, so it must not touch platform services.
    [<CompiledName "BuildAvaloniaApp">]
    let buildAvaloniaApp () =
        let builder =
            AppBuilder.Configure<App>()
                .WithInterFont()
                .UsePlatformDetect()
#if DEBUG
                .WithDeveloperTools()
#endif
                .LogToTrace(areas = Array.empty)
        if OperatingSystem.IsLinux() then builder.With(X11PlatformOptions(WmClass = "Relaydo"))
        else builder

    /// "--data-dir <path>" runs an instance with its own identity and settings
    /// (several devices on one machine while developing).
    let private dataDirOverride (argv: string[]) : string | null =
        match Array.tryFindIndex ((=) "--data-dir") argv with
        | Some i when i + 1 < argv.Length -> argv[i + 1]
        | _ -> null

    let private pairingLink argv =
        argv |> Array.tryFind (fun (arg: string) -> arg.StartsWith("relaydo://", StringComparison.OrdinalIgnoreCase))

    let private run argv (activation: EventWaitHandle | null) (instance: LinuxInstance | null) =
        let dataDirectory = dataDirOverride argv
        let platform = DesktopPlatform.Create(dataDirectory)
        let rejected = ResizeArray<string>()
        use packages = new PackageManager(platform.AppDataDirectory)
        let local = DesktopExtensions.Load(platform.AppDataDirectory, Action<string>(rejected.Add))
        let managed = packages.StartServices(Action<string>(rejected.Add))
        let actions =
            Array.append local managed
            |> Array.groupBy (fun item -> item.Descriptor.Id)
            |> Array.choose (fun (id, items) ->
                if items.Length = 1 then Some items[0]
                else
                    rejected.Add id
                    None)
        let actions =
            if actions.Length <= 64 then actions
            else
                rejected.Add "extensions (>64)"
                Array.empty
        let runtime = AppRuntime.Initialize(platform, actions)
        runtime.Access.Enable(Action<AccessInvitation>(RemoteDesktopHost.ask))
        if OperatingSystem.IsWindows() then
            runtime.RemoteDesktop |> Option.iter RemoteDesktopHost.attach
        elif OperatingSystem.IsLinux() then
            let desktop = runtime.RemoteDesktop
            desktop |> Option.iter RemoteDesktopHost.attachLinux
            let backend = if RemoteDesktopHost.isWayland () then "Wayland" else "X11"
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(
                runtime.CreateLogger "Relaydo.Startup",
                "Remote Desktop: {Backend}; viewer={Viewer}; sharing={Sharing}; control={Control}",
                backend, desktop.IsSome, desktop |> Option.exists _.CanShare, desktop |> Option.exists _.CanHostControl)
        let extensionLog = runtime.CreateLogger "Relaydo.Extensions"
        for file in rejected do
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(extensionLog, "Rejected extension manifest {File}", file)
        App.PendingLink <- pairingLink argv |> Option.toObj
        let processPath = Environment.ProcessPath |> Option.ofObj
        let mutable restartPath: string option = None
#if WINDOWS_PORTABLE || LINUX_PORTABLE
        use http = new HttpClient()
#endif
        App.ConfigureDesktopWindow <- Action<_>(fun window -> PackageControls.attach window packages)
        if OperatingSystem.IsWindows() then
            let startupExecutable =
                processPath |> Option.filter (fun path ->
                    isNull dataDirectory && activation <> null
                    && String.Equals(Path.GetFileName path, "Relaydo.exe", StringComparison.OrdinalIgnoreCase))
            let startHidden = Array.contains "--startup" argv
            App.ConfigureDesktopWindow <- Action<_>(fun window ->
                PackageControls.attach window packages
                let close = WindowsDesktop.attach window runtime.Settings startupExecutable startHidden activation
                runtime.RemoteDesktop |> Option.iter (fun service ->
                    window.Closed.Add(fun _ -> service.EndSharing(); service.EndViewing())
                    window.PropertyChanged.Add(fun change ->
                        if change.Property = Avalonia.Controls.Window.IsVisibleProperty && not window.IsVisible then
                            service.EndViewing()))
#if WINDOWS_PORTABLE
                match processPath, Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
                | Some path, NonNull metadata ->
                    let updater = WindowsUpdates(http, metadata.InformationalVersion)
                    UpdateControls.attach window updater path runtime.Settings (fun () -> restartPath <- Some path; close ())
                | _ -> ()
#else
                close |> ignore
#endif
                )
        elif OperatingSystem.IsLinux() then
            App.ConfigureDesktopWindow <- Action<_>(fun window ->
                PackageControls.attach window packages
                let close = LinuxDesktop.attach window runtime.Settings instance
                let restart =
                    processPath
                    |> Option.filter (fun path -> Path.GetFileName(path) <> "dotnet")
                    |> Option.map (fun path -> fun () -> restartPath <- Some path; close ())
                LinuxDesktop.addSharing window runtime.RemoteDesktop restart
                runtime.RemoteDesktop |> Option.iter (fun service ->
                    window.Closed.Add(fun _ -> service.EndSharing(); service.EndViewing())
                    window.PropertyChanged.Add(fun change ->
                        if change.Property = Avalonia.Controls.Window.IsVisibleProperty && not window.IsVisible then
                            service.EndViewing()))
#if LINUX_PORTABLE
                match processPath, Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
                | Some path, NonNull metadata ->
                    LinuxDesktop.addShortcut window path dataDirectory
                    let updater = LinuxUpdates(http, metadata.InformationalVersion)
                    UpdateControls.attach window updater path runtime.Settings (fun () -> restartPath <- Some path; close ())
                | _ -> ()
#else
                close |> ignore
#endif
                )
        let code =
            let app = buildAvaloniaApp()
            if OperatingSystem.IsLinux() then
                app.StartWithClassicDesktopLifetime(argv, Avalonia.Controls.ShutdownMode.OnMainWindowClose)
            else app.StartWithClassicDesktopLifetime(argv)
        // Close files of running transfers so they resume cleanly next time.
        runtime.ShutdownAsync().Wait(TimeSpan.FromSeconds 5.0) |> ignore
        code, restartPath

    [<EntryPoint; STAThread>]
    let main argv =
        if OperatingSystem.IsLinux() && not (RemoteDesktopHost.isWayland ()) then
            X11Screen.InitializeThreads() |> ignore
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
                    try run argv activation null
                    finally instance.ReleaseMutex()
                else
                    if not (Array.contains "--startup" argv) then activation.Set() |> ignore
                    0, None
            elif OperatingSystem.IsLinux() && (pairingLink argv).IsNone then
                let profile =
                    match dataDirOverride argv with
                    | NonNull path -> Path.GetFullPath path
                    | _ -> DesktopPlatform.DefaultDataDirectory()
                use instance = LinuxInstance.Acquire(profile)
                if isNull instance then 0, None
                else run argv null instance
            else
                run argv null null
        match restartPath with
        | None -> ()
        | Some path ->
            let startInfo = ProcessStartInfo(path)
            // Pairing invitations and startup switches are one-shot arguments.
            match dataDirOverride argv with
            | NonNull path ->
                startInfo.ArgumentList.Add "--data-dir"
                startInfo.ArgumentList.Add path
            | _ -> ()
            use _process = Process.Start(startInfo)
            ()
        code
