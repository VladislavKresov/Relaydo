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
        logDirectory: string
    ) =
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
    member _.Plugins = plugins
    member _.Chat = plugins.TryGet<ChatService>("chat")
    member _.Clipboard = plugins.TryGet<ClipboardService>("clipboard")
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

    member _.ShutdownAsync() = plugins.StopAsync()

    member _.DeviceName =
        settings.GetString(SettingKeys.DeviceName, platform.DefaultDeviceName)

    /// The runtime created by Initialize, or null before that (design-time previewer, tests).
    static member Current = current

    /// Builds logging, settings and the device identity. Safe to call once per process;
    /// later calls return the existing runtime.
    static member Initialize(platform: PlatformServices) : AppRuntime =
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

            let plugin id name description required dependencies activate =
                { Metadata =
                    { Id = id
                      Name = name
                      Description = description
                      Required = required
                      Dependencies = dependencies }
                  Activate = activate }

            let running service stop = { Service = nonNull (box service); Stop = stop }
            let noStop () = Threading.Tasks.Task.CompletedTask
            let getNode get = get "devices" |> unbox<Node>
            let definitions =
                [ plugin "devices" "Устройства" "Обнаружение, сопряжение и подключение устройств." true [] (fun _ ->
                      let node = new Node(identity, deviceName, platform.PlatformName, peers, factory, options)
                      running node (fun () -> node.DisposeAsync().AsTask()))
                  plugin "chat" "Чат" "Сообщения, история и доставка после переподключения." false [ "devices" ] (fun get ->
                      running (ChatService(getNode get, Path.Combine(dataDir, "chat"), factory)) noStop)
                  if OperatingSystem.IsWindows() then
                      plugin "clipboard" "Буфер обмена" "Чтение буфера разрешённого устройства и копирование по кнопке." false [ "devices" ] (fun get ->
                          running (ClipboardService(getNode get)) noStop)
                  plugin "files" "Передача файлов" "Отправка файлов и папок, очередь и докачка." false [ "devices" ] (fun get ->
                      let transfers = TransferService(getNode get, None, dataDir, receiveDir, factory)
                      running transfers transfers.StopAsync)
                  plugin "shared-folders" "Общие папки" "Просмотр, скачивание и загрузка в общие папки." false [ "files" ] (fun get ->
                      let store = SharedFolderStore(Path.Combine(dataDir, "shared-folders.json"))
                      let transfers = get "files" |> unbox<TransferService>
                      transfers.EnableSharedFolders store
                      running store noStop)
                  plugin "relay" "Ретрансляция" "Подключение через одно доверенное устройство." false [ "devices" ] (fun get ->
                      (getNode get).EnableRelay()
                      running true noStop) ]

            let plugins = PluginHost(settings, definitions, log)
            let node = plugins.TryGet<Node>("devices").Value
            let runtime = new AppRuntime(platform, factory, settings, identity, peers, node, plugins, logDir)
            current <- runtime
            runtime
        | existing -> existing
