namespace Relaydo.ViewModels

open System
open Relaydo
open Relaydo.Core

/// Translate only built-in metadata and known protocol diagnostics. Device names,
/// chat contents, paths and third-party action titles are always displayed as supplied.
module LocalText =
    let internal pluginName (metadata: PluginMetadata) =
        match metadata.Id with
        | "devices" -> Locale.Text(metadata.Name, "Devices")
        | "chat" -> Locale.Text(metadata.Name, "Chat")
        | "remote-desktop" -> Locale.Text(metadata.Name, "Remote Desktop")
        | "clipboard" -> Locale.Text(metadata.Name, "Clipboard")
        | "files" -> Locale.Text(metadata.Name, "File transfer")
        | "shared-folders" -> Locale.Text(metadata.Name, "Shared folders")
        | "relay" -> Locale.Text(metadata.Name, "Relay")
        | _ -> metadata.Name

    let internal pluginDescription (metadata: PluginMetadata) =
        match metadata.Id with
        | "devices" -> Locale.Text(metadata.Description, "Discover, pair and connect devices.")
        | "chat" -> Locale.Text(metadata.Description, "Send messages, keep chat history and deliver queued messages after reconnecting.")
        | "remote-desktop" -> Locale.Text(metadata.Description, "View and control Windows, Android and Linux devices. Listen to system audio where supported. Set permissions for each device.")
        | "clipboard" -> Locale.Text(metadata.Description, "Read an authorized device’s clipboard and copy its contents on demand.")
        | "files" -> Locale.Text(metadata.Description, "Send files and folders, queue transfers and resume interrupted transfers.")
        | "shared-folders" -> Locale.Text(metadata.Description, "Browse shared folders, download files and upload changes.")
        | "relay" -> Locale.Text(metadata.Description, "Connect through a trusted device.")
        | _ -> metadata.Description

    let permission(label: string) : string =
        if label = "Показывать это устройство соседям через запрашивающее устройство" then
            Locale.Text("Показывать это устройство другим через запрашивающее устройство", "Show this device to others through the requesting device")
        elif Locale.Language = "ru" then label
        else
            let action = "Запускать действие • "
            let history = "Использовать плагин и общую историю чатов • "
            match label with
            | "Присылать сообщения" -> "Send messages"
            | "Читать буфер обмена по запросу" -> "Read the clipboard on request"
            | "Присылать файлы" -> "Send files"
            | "Просматривать и скачивать файлы из общих папок" -> "Browse and download files from shared folders"
            | "Изменять и удалять файлы в папках с разрешённой записью" -> "Edit and delete files in writable shared folders"
            | "Подключаться к другим устройствам через это устройство" -> "Connect to other devices through this device"
            | "Просматривать экран" -> "View the screen"
            | "Просматривать экран и управлять устройством" -> "View the screen and control this device"
            | "Просматривать экран и слушать системный звук" -> "View the screen and hear system audio"
            | value when value.StartsWith(action, System.StringComparison.Ordinal) -> "Run action • " + value.Substring(action.Length)
            | value when value.StartsWith(history, System.StringComparison.Ordinal) -> "Use the plugin and shared chat history • " + value.Substring(history.Length)
            | value -> value

    let private (|Prefix|_|) (prefix: string) (text: string) =
        if text.StartsWith(prefix, StringComparison.Ordinal) then Some(text.Substring prefix.Length) else None

    let private (|Between|_|) (prefix: string) (suffix: string) (text: string) =
        if text.Length >= prefix.Length + suffix.Length && text.StartsWith(prefix, StringComparison.Ordinal)
            && text.EndsWith(suffix, StringComparison.Ordinal) then
            Some(text.Substring(prefix.Length, text.Length - prefix.Length - suffix.Length))
        else None

    let error (text: string) =
        if Locale.Language = "ru" || String.IsNullOrEmpty text then text
        else
            match text with
            | "Буфер обмена занят, попробуйте ещё раз" -> "The clipboard is busy. Try again."
            | "В выбранных папках нет файлов" -> "The selected folders contain no files."
            | "Введите имя до 64 знаков без управляющих символов." -> "Enter a name of up to 64 characters without control characters."
            | "Воспроизведение недоступно" -> "Playback is unavailable."
            | "Действие уже запущено" -> "This action is already running."
            | "Демонстрация завершена на устройстве" -> "Screen sharing ended on the remote device."
            | "Для ретрансляции нужно прямое подключение" -> "Relaying requires a direct connection."
            | "Достигнут лимит ретрансляций" -> "The relay connection limit has been reached."
            | "Достигнут лимит сеансов или устройство уже подключено" -> "The session limit has been reached or the device is already connected."
            | "Доступ изменился" -> "Access has changed."
            | "Доступ к месту назначения передачи изменился" -> "Access to the transfer destination has changed."
            | "Доступен только просмотр" -> "Only viewing is available."
            | "Другая версия протокола Relaydo" -> "The device uses a different Relaydo protocol version."
            | "Другой пользователь уже управляет устройством" -> "Another user is already controlling the device."
            | "Запрос звука уже выполняется" -> "An audio request is already in progress."
            | "Запрос от этого устройства уже ожидает подтверждения" -> "A request from this device is already awaiting approval."
            | "Запрос отклонён или время ожидания истекло." -> "The request was declined or timed out."
            | "Звук не разрешён" -> "Audio permission was denied."
            | "Звук недоступен" -> "Audio is unavailable."
            | "Ключ устройства не совпадает с QR-кодом" -> "The device key does not match the QR code."
            | "Контрольная сумма не совпала после нескольких попыток" -> "The checksum still did not match after several attempts."
            | "Между этими устройствами уже идёт спаривание" -> "These devices are already pairing."
            | "На другом устройстве разрешите чтение буфера обмена для этого устройства." -> "Allow this device to read the clipboard on the other device."
            | "На ПК недоступен Remote Desktop" -> "Remote Desktop is unavailable on the other device."
            | "На устройстве назначения не открыто спаривание или ссылка устарела" -> "Pairing is closed on the other device or the link has expired."
            | "На устройстве не открыто спаривание или код устарел" -> "Pairing is closed on the device or the code has expired."
            | "Не удалось подключиться к устройству" -> "Could not connect to the device."
            | "Неверный аудиопакет" -> "Invalid audio packet."
            | "Неверный запрос звука" -> "Invalid audio request."
            | "Неверный запрос кадра" -> "Invalid frame request."
            | "Неверный запрос прав" -> "Invalid permissions request."
            | "Неверный запрос права" -> "Invalid permission request."
            | "Неверный запрос просмотра" -> "Invalid screen sharing request."
            | "Неверный код" -> "Incorrect code."
            | "Неверный номер кадра" -> "Invalid frame number."
            | "Неверный ответ устройства" -> "Invalid device response."
            | "Неверный пакет ввода" -> "Invalid input packet."
            | "Неверный размер JPEG" -> "Invalid JPEG size."
            | "Неверный список прав" -> "Invalid permissions list."
            | "Недопустимый ввод" -> "Invalid input."
            | "Недопустимый запрос буфера обмена" -> "Invalid clipboard request."
            | "Недопустимый запрос части буфера" -> "Invalid clipboard part request."
            | "Недопустимый размер буфера обмена" -> "Invalid clipboard size."
            | "Недопустимый размер видео" -> "Invalid video dimensions."
            | "Недопустимый размер кадра" -> "Invalid frame size."
            | "Недостаточно места на диске получателя" -> "Not enough disk space on the receiving device."
            | "Недоступное качество" -> "This quality setting is unavailable."
            | "Недоступный источник события" -> "Event source unavailable."
            | "Неизвестная передача" -> "Unknown transfer."
            | "Неизвестный видеокодек" -> "Unknown video codec."
            | "Неизвестный запрос на скачивание" -> "Unknown download request."
            | "Неизвестный запрос списка устройств" -> "Unknown device list request."
            | "Некорректное устройство в запросе" -> "Invalid device in the request."
            | "Некорректный запрос ретрансляции" -> "Invalid relay request."
            | "Некорректный ключ устройства" -> "Invalid device key."
            | "Некорректный ответ ретранслятора" -> "Invalid response from the relay."
            | "Некорректный ответ GitHub" -> "Invalid response from GitHub."
            | "Некорректный порт ретрансляции" -> "Invalid relay port."
            | "Нет доступа к папке" -> "Folder access denied."
            | "Нет доступа к файлу" -> "File access denied."
            | "Нет источника изображения" -> "No image source available."
            | "Нет прямого подключения к устройству" -> "No direct connection to the device."
            | "Нет разрешения на запись в общие папки" -> "Write access to shared folders was denied."
            | "Нет разрешения на запись в эту папку" -> "Write access to this folder was denied."
            | "Нет разрешения на запрошенные функции" -> "Access to the requested features was denied."
            | "Нет разрешения на это действие" -> "Permission denied for this action."
            | "Нет файлов для отправки" -> "No files to send."
            | "Обработчик просмотра уже установлен" -> "The screen sharing handler is already registered."
            | "Общая папка не найдена" -> "Shared folder not found."
            | "Остановлено" -> "Stopped"
            | "Папка не найдена" -> "Folder not found."
            | "Папка недоступна" -> "Folder unavailable."
            | "Передача не активна" -> "The transfer is inactive."
            | "Плагин общих папок выключен" -> "The shared folders plugin is disabled."
            | "Повреждённый заголовок буфера обмена" -> "Corrupted clipboard header."
            | "Повреждённый кадр" -> "Corrupted frame."
            | "Повторите запрос позже" -> "Try again later."
            | "Подключение завершено" -> "Disconnected."
            | "Право изменилось" -> "The permission has changed."
            | "Право недоступно или уже выдано" -> "The permission is unavailable or has already been granted."
            | "Промежуточное устройство недоступно" -> "The relay device is unavailable."
            | "Просмотр не подтверждён на устройстве" -> "The device did not approve screen sharing."
            | "Просмотр уже открыт" -> "Screen sharing is already open."
            | "Пустое сообщение" -> "Message is empty."
            | "Разрешение на подключение изменилось" -> "Connection permission has changed."
            | "Расширение завершило поток с ошибкой" -> "The plugin stream ended with an error."
            | "Связь с промежуточным устройством потеряна" -> "Lost connection to the relay device."
            | "Сеанс не подтверждён" -> "Session not approved."
            | "Сеанс только для просмотра" -> "This session is view-only."
            | "Системный буфер обмена недоступен" -> "The system clipboard is unavailable."
            | "Слишком большой запрос" -> "Request too large."
            | "Слишком большой кадр H.264" -> "The H.264 frame is too large."
            | "Слишком большой список прав" -> "The permissions list is too large."
            | "Слишком много запросов на спаривание" -> "Too many pairing requests."
            | "Смена размера" -> "Size changed."
            | "Сначала настройте управление" -> "Set up remote control first."
            | "Снимок буфера обмена получен не полностью" -> "The clipboard snapshot is incomplete."
            | "Снимок буфера обмена устарел. Прочитайте его ещё раз." -> "The clipboard snapshot has expired. Read it again."
            | "Соединение закрылось сразу после открытия" -> "The connection closed immediately after opening."
            | "Соединение с устройством закрыто" -> "The connection to the device was closed."
            | "Сопряжение изменилось" -> "Pairing has changed."
            | "Сопряжение удалено" -> "Pairing removed."
            | "Список файлов передачи изменился" -> "The transfer file list has changed."
            | "Управление не подтверждено" -> "Remote control was not approved."
            | "Устройство не в сети" -> "Device offline."
            | "Устройство не ответило на запрос за 60 секунд" -> "The device did not respond within 60 seconds."
            | "Устройство не ответило" -> "The device did not respond."
            | "Устройство не подтвердило спаривание" -> "The device did not confirm pairing."
            | "Устройство не предъявило ключ" -> "The device did not provide a key."
            | "Устройство не спарено" -> "The device is not paired."
            | "Устройство отклонило запрос на спаривание" -> "The device declined pairing."
            | "Функция недоступна на устройстве" -> "This feature is unavailable on the device."
            | "Чтение буфера недоступно. Проверьте версию Relaydo и включите плагин «Буфер обмена» на другом устройстве." -> "Clipboard access is unavailable. Check the Relaydo version and enable the Clipboard plugin on the other device."
            | "Это то же самое устройство" -> "This is the same device."
            | "Это устройство больше не опубликовано через промежуточный компьютер" -> "This device is no longer shared through the relay."
            | "Это устройство не разрешает присылать ему файлы" -> "This device does not allow incoming files."
            | "Relaydo завершает работу" -> "Relaydo is shutting down."
            | "В ссылке нет адресов устройства" -> "The link contains no device addresses."
            | "В этом чате уже формируется ответ" -> "A reply is already being generated in this chat."
            | "Введите сообщение" -> "Enter a message."
            | "Ввод Windows недоступен. Сеанс остановлен." -> "Windows input is unavailable. The session has stopped."
            | "Действие недоступно" -> "Action unavailable."
            | "Действие уже выполняется" -> "The action is already running."
            | "Диалог изменился на другом устройстве. Обновите его перед отправкой." -> "The conversation changed on another device. Refresh it before sending."
            | "Диалог удалён. Обновите список." -> "The conversation was deleted. Refresh the list."
            | "Доступ отозван" -> "Access revoked."
            | "Изменилось разрешение экрана." -> "The screen resolution changed."
            | "История формируется на хосте" -> "Chat history is stored on the host."
            | "Кадр слишком большой" -> "Frame too large."
            | "Лишние данные в снимке буфера обмена" -> "Unexpected data in the clipboard snapshot."
            | "Не ссылка спаривания Relaydo" -> "This is not a Relaydo pairing link."
            | "Не удалось загрузить часть истории" -> "Could not load part of the chat history."
            | "Не удалось получить ответ плагина" -> "Could not get a reply from the plugin."
            | "Не удалось сохранить историю на устройстве" -> "Could not save chat history on this device."
            | "Недопустимое количество объектов в буфере" -> "Invalid number of clipboard items."
            | "Неизвестная версия снимка буфера обмена" -> "Unknown clipboard snapshot version."
            | "Неизвестный формат буфера обмена" -> "Unknown clipboard format."
            | "Некорректные данные расширения" -> "Invalid plugin data."
            | "Некорректный запрос расширения" -> "Invalid plugin request."
            | "Неполная ссылка спаривания" -> "Incomplete pairing link."
            | "Нет доступа к общей истории" -> "Shared chat history access denied."
            | "Операция недоступна" -> "Operation unavailable."
            | "Основной экран Windows недоступен. Демонстрация остановлена." -> "The primary Windows display is unavailable. Screen sharing stopped."
            | "Остановить ответ можно на устройстве отправителя или на хосте" -> "Only the sender or the host can stop the reply."
            | "Ответ прерван" -> "Reply interrupted."
            | "Повреждённая ссылка спаривания" -> "Invalid pairing link."
            | "Повреждённый объект буфера обмена" -> "Corrupted clipboard item."
            | "Повреждённый снимок буфера обмена" -> "Corrupted clipboard snapshot."
            | "Расширение не ответило или вернуло ошибку" -> "The plugin did not respond or returned an error."
            | "Сеанс завершён" -> "Session ended."
            | "Системные сочетания доступны только с экранной панели." -> "System shortcuts are only available from the on-screen toolbar."
            | "Слишком много запросов" -> "Too many requests."
            | "Слишком много объектов в буфере обмена" -> "Too many items on the clipboard."
            | "Слишком много одновременных запросов" -> "Too many simultaneous requests."
            | "Сначала активируйте окно просмотра." -> "Focus the viewer window first."
            | "Сначала разрешите плагин" -> "Allow access to the plugin first."
            | "Снимок буфера обмена превышает 32 МиБ" -> "The clipboard snapshot exceeds 32 MiB."
            | "Сократите сообщение" -> "Shorten your message."
            | "Ссылка от более новой версии Relaydo" -> "This link was created by a newer version of Relaydo."
            | "Устройство недоступно или не поддерживает Relaydo API v1" -> "This device is unavailable or does not support Relaydo API v1."
            | "Устройство недоступно" -> "Device unavailable."
            | "Чат недоступен" -> "Chat unavailable."
            | "Ключ издателя плагина не совпадает с доверенным." -> "The plugin publisher’s key does not match the trusted key."
            | "Неизвестный издатель плагина." -> "Unknown plugin publisher."
            | "Пакет отсутствует в доверенном каталоге." -> "This package is missing from the trusted catalog."
            | Between "На «" "» нет разрешения на подключение через это устройство" name ->
                $"“{name}” does not allow connections through this device."
            | Between "Не удалось открыть сеанс через «" "». Проверьте доступ к временному порту TCP/UDP на промежуточном компьютере" name ->
                $"Could not connect through “{name}”. Check access to the temporary TCP/UDP port on the relay."
            | Between "Не удалось спариться через «" "». Проверьте доступ к TCP и UDP на промежуточном устройстве" name ->
                $"Could not pair through “{name}”. Check TCP and UDP access on the relay."
            | Between "Нужно разрешение на " ". Выдайте право в карточке устройства на хосте." rights ->
                match rights with
                | "просмотр" -> "Allow screen viewing for this device on the host."
                | "просмотр и системный звук" -> "Allow screen viewing and system audio for this device on the host."
                | "просмотр и управление" -> "Allow screen viewing and remote control for this device on the host."
                | "просмотр и управление и системный звук" -> "Allow screen viewing, remote control and system audio for this device on the host."
                | _ -> text
            // Native platform errors can arrive from a peer using a different language.
            | "Откройте Relaydo на телефоне и повторите запрос." -> "Open Relaydo on the phone and try again."
            | "Приложение пометило содержимое буфера как конфиденциальное." -> "The app marked the clipboard contents as sensitive."
            | "Слишком много объектов в буфере обмена." -> "There are too many items on the clipboard."
            | "Android не предоставил доступ к файлу в буфере." -> "Android did not grant access to the file on the clipboard."
            | "Не удалось открыть документ." -> "Could not open the document."
            | "Буфер обмена превышает 32 МиБ." -> "Clipboard contents exceed 32 MiB."
            | "Недопустимый размер изображения." -> "Invalid image dimensions."
            | "Не удалось открыть изображение." -> "Could not open the image."
            | "Ошибка преобразования в PNG." -> "Could not convert the image to PNG."
            | "В буфере несколько файлов с одним именем." -> "Multiple files on the clipboard have the same name."
            | "Формат буфера не поддерживается." -> "Unsupported clipboard format."
            | "Недопустимый путь в буфере." -> "Invalid clipboard path."
            | "Текст слишком велик для системного буфера Android." -> "The text is too large for the Android clipboard."
            | "Android не поддерживает этот формат буфера." -> "Android does not support this clipboard format."
            | "Системный звук недоступен" -> "System audio is unavailable."
            | "Ошибка аудиовыхода" -> "Audio output failed."
            | "Показ экрана остановлен" -> "Screen sharing stopped."
            | "Откройте Relaydo на телефоне." -> "Open Relaydo on the phone."
            | "На телефоне включите службу Relaydo в специальных возможностях и повторите запрос." -> "On the phone, enable Relaydo in Accessibility settings and try again."
            | "Остановите текущий показ и начните с сеанса управления." -> "Stop the current screen share and start a remote control session first."
            | "Нет разрешения на системный звук." -> "Permission to share system audio was denied."
            | "Телефон заблокирован или показ экрана остановлен." -> "The phone is locked or screen sharing has stopped."
            | "Нет пикселей Android" -> "The Android screen buffer is unavailable."
            | "Нет кадра Android" -> "No Android screen frame is available."
            | "Нет поверхности кодировщика." -> "The encoder surface is unavailable."
            | "GPU не поддерживает вывод проекции на эту поверхность." -> "The GPU cannot display the projection on this surface."
            | "Служба управления отключена." -> "The remote control service is disabled."
            | "Нет нового подтверждения управления." -> "A new remote control session requires approval."
            | Prefix "Не найдено: " path -> $"Not found: {path}"
            | Prefix "Папка не найдена: " path -> $"Folder not found: {path}"
            | Prefix "Файл изменился или удалён: " path -> $"File changed or deleted: {path}"
            | Prefix "Файл изменился: " path -> $"File changed: {path}"
            | Prefix "Получатель не смог записать " path -> $"The recipient could not write {path}"
            | Prefix "Неверный ответ устройства: " reason -> $"Invalid response from the device: {reason}"
            | Prefix "Повреждённое сообщение: " reason -> $"Corrupted message: {reason}"
            | Prefix "Повреждённое предложение: " reason -> $"Corrupted transfer offer: {reason}"
            | Prefix "Неизвестный метод " name -> $"Unknown method {name}"
            | message when message = $"Не больше {Relaydo.Protocol.Files.MaxEntries} файлов за одну передачу" ->
                $"Send up to {Relaydo.Protocol.Files.MaxEntries} files at a time."
            | Prefix "Сообщение длиннее " message when message.StartsWith($"{Relaydo.Protocol.ChatPayload.MaxTextLength} символов", StringComparison.Ordinal) ->
                $"The message exceeds {Relaydo.Protocol.ChatPayload.MaxTextLength} characters."
            | message when message = $"Больше {Relaydo.Protocol.Files.MaxEntries} файлов" ->
                $"More than {Relaydo.Protocol.Files.MaxEntries} files."
            | _ -> text

/// Reformat a status on language changes without repeating the underlying action.
type internal DisplayText(changed: unit -> unit, initial: unit -> string) =
    let mutable render = initial
    member _.Show(create: unit -> string) =
        render <- create
        changed ()
    member this.Error(message: string) = this.Show(fun () -> LocalText.error message)
    member this.Value
        with get () = render ()
        and set (value: string) = this.Show(fun () -> value)
