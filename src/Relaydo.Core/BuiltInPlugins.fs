namespace Relaydo.Core

open System
open System.IO
open Microsoft.Extensions.Logging

module internal BuiltInPlugins =
    let start (settings: SettingsStore) (factory: ILoggerFactory) (log: ILogger) identity deviceName platformName peers options dataDir receiveDir =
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
        // Register the viewer independently of local capture support. The platform
        // head only advertises sharing and control once its backend is available.
        let hasRemoteDesktop = platformName = "Windows" || platformName = "Android" || platformName = "Linux"
        let hasClipboard = platformName = "Windows" || platformName = "Android"
        let definitions =
            [ plugin "devices" "Устройства" "Обнаружение, сопряжение и подключение устройств." true [] (fun _ ->
                  let node = new Node(identity, deviceName, platformName, peers, factory, options)
                  running node (fun () -> node.DisposeAsync().AsTask()))
              plugin "chat" "Чат" "Сообщения, история и доставка после переподключения." false [ "devices" ] (fun get ->
                  running (ChatService(getNode get, Path.Combine(dataDir, "chat"), factory)) noStop)
              if hasRemoteDesktop then
                  plugin "remote-desktop" "Remote Desktop" "Просмотр экрана и управление устройствами на Windows, Android и Linux. Звук доступен на поддерживаемых устройствах. Права настраиваются отдельно для каждого устройства." false [ "devices" ] (fun get ->
                      let desktop = RemoteDesktopService(getNode get)
                      running desktop desktop.StopAsync)
              if hasClipboard then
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

        PluginHost(settings, definitions, log)
