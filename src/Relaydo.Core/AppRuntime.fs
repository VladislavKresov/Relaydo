namespace Relaydo.Core

open System
open System.IO
open Microsoft.Extensions.Logging
open Relaydo.Platform

/// Process-wide services, created once by the platform head before the UI starts.
[<Sealed>]
type AppRuntime
    private
    (
        platform: PlatformServices,
        loggerFactory: ILoggerFactory,
        settings: SettingsStore,
        identity: DeviceIdentity,
        peers: PeerStore,
        node: Node,
        plugins: PluginHost,
        extensions: ExtensionService,
        logDirectory: string
    ) =
    let automations = AutomationService(node, extensions, platform.AppDataDirectory, loggerFactory.CreateLogger "Relaydo.Automations")
    let desktop = plugins.TryGet<RemoteDesktopService>("remote-desktop")
    let access = AccessRequests(node, plugins.IsActive, extensions.Actions, desktop)
    let notifications = AppNotifications(node, access, plugins.TryGet<ChatService>("chat"), desktop)
    static let mutable current: AppRuntime | null = null
    let mutable nodeStart: Threading.Tasks.Task | null = null

    member _.Platform = platform
    member _.LoggerFactory = loggerFactory
    member _.Settings = settings
    member _.Identity = identity
    member _.LogDirectory = logDirectory
    member _.Peers = peers
    /// This device on the network. Started by StartNodeAsync.
    member _.Node = node
    member _.Automations = automations
    member _.Access = access
    member _.Notifications = notifications
    member _.Extensions = extensions
    member _.Plugins = plugins
    member _.Chat = plugins.TryGet<ChatService>("chat")
    member _.Clipboard = plugins.TryGet<ClipboardService>("clipboard")
    member _.RemoteDesktop = plugins.TryGet<RemoteDesktopService>("remote-desktop")
    member _.SharedFolders = plugins.TryGet<SharedFolderStore>("shared-folders")
    member _.Transfers = plugins.TryGet<TransferService>("files")

    /// Where received files go.
    member _.ReceiveDirectory =
        match settings.TryGetString SettingKeys.ReceiveDirectory with
        | Some dir when not (String.IsNullOrWhiteSpace dir) -> dir
        | _ -> platform.DownloadsDirectory

    /// Starts the node once; later calls return the same task.
    member _.StartNodeAsync() : Threading.Tasks.Task =
        lock node (fun () ->
            match nodeStart with
            | null ->
                let t = node.StartAsync()
                nodeStart <- t
                t
            | t -> t)

    member _.CreateLogger(category: string) = loggerFactory.CreateLogger category

    member _.ShutdownAsync() =
        automations.Stop()
        plugins.StopAsync()

    member _.DeviceName =
        settings.GetString(SettingKeys.DeviceName, platform.DefaultDeviceName)

    member _.RenameDevice(value: string) =
        let name = value.Trim()
        if name.Length > Relaydo.Protocol.Wire.MaxNameLength || name |> Seq.exists (fun c ->
            Char.IsControl c || Char.GetUnicodeCategory c = Globalization.UnicodeCategory.Format) then
            invalidArg (nameof value) "Введите имя до 64 знаков без управляющих символов."
        if name = "" || name = platform.DefaultDeviceName then settings.Remove SettingKeys.DeviceName
        else settings.SetString(SettingKeys.DeviceName, name)
        node.RefreshDeviceName()

    /// The runtime created by Initialize, or null before that (design-time previewer, tests).
    static member Current = current

    /// Builds logging, settings and the device identity. Safe to call once per process;
    /// later calls return the existing runtime.
    static member Initialize(platform: PlatformServices) : AppRuntime =
        AppRuntime.Initialize(platform, Array.empty<IExtensionAction>)

    static member Initialize(platform: PlatformServices, actions: IExtensionAction[]) : AppRuntime =
        match current with
        | null ->
            let dataDir = platform.AppDataDirectory
            Directory.CreateDirectory dataDir |> ignore
            let logDir = Path.Combine(dataDir, "logs")

            let minLevel =
#if DEBUG
                LogLevel.Debug
#else
                LogLevel.Information
#endif
            let factory =
                LoggerFactory.Create(fun builder ->
                    builder.SetMinimumLevel minLevel |> ignore
                    builder.AddProvider(new ConsoleLoggerProvider(minLevel)) |> ignore
                    builder.AddProvider(new FileLoggerProvider(logDir, minLevel, 7)) |> ignore
                    for provider in platform.LoggerProviders do
                        builder.AddProvider provider |> ignore)

            let log = factory.CreateLogger "Relaydo.Startup"

            AppDomain.CurrentDomain.UnhandledException.Add(fun e ->
                log.LogCritical(e.ExceptionObject :?> exn, "Unhandled exception (terminating: {Terminating})", e.IsTerminating))
            Threading.Tasks.TaskScheduler.UnobservedTaskException.Add(fun e ->
                log.LogError(e.Exception, "Unobserved task exception")
                e.SetObserved())

            let settings = SettingsStore(Path.Combine(dataDir, "settings.json"))

            if not platform.KeyStore.IsProtected then
                log.LogWarning("Key store '{KeyStore}' is not protected by the OS; secrets are stored as files", platform.KeyStore.Name)

            let identity = DeviceIdentity.LoadOrCreate platform.KeyStore

            log.LogInformation(
                "Relaydo {Version} on {Platform} ({Os}); data: {DataDir}; key store: {KeyStore}; NetSync {NetSync}",
                (typeof<AppRuntime>.Assembly.GetName().Version |> string),
                platform.PlatformName,
                Runtime.InteropServices.RuntimeInformation.OSDescription,
                dataDir,
                platform.KeyStore.Name,
                NetSyncDiagnostics.version)
            log.LogInformation("Device {DeviceId} ({Created})", identity.DeviceId, (if identity.WasCreated then "new" else "existing"))

            let peers = PeerStore(Path.Combine(dataDir, "peers.json"), platform.KeyStore)
            let options = NodeOptions(ListenPort = settings.GetInt(SettingKeys.ListenPort, 47800))
            let deviceName () = settings.GetString(SettingKeys.DeviceName, platform.DefaultDeviceName)
            let receiveDir () =
                match settings.TryGetString SettingKeys.ReceiveDirectory with
                | Some dir when not (String.IsNullOrWhiteSpace dir) -> dir
                | _ -> platform.DownloadsDirectory

            let plugins =
                BuiltInPlugins.start settings factory log identity deviceName platform.PlatformName peers options dataDir receiveDir
            let node = plugins.TryGet<Node>("devices").Value
            node.TechnicalName <- platform.DefaultDeviceName
            let extensions = ExtensionService(node, actions, factory.CreateLogger "Relaydo.Extensions")
            let runtime = new AppRuntime(platform, factory, settings, identity, peers, node, plugins, extensions, logDir)
            current <- runtime
            runtime
        | existing -> existing
