# Сборка Relaydo

## Структура

| Проект | Язык | Что внутри |
|---|---|---|
| `src/Relaydo.Platform` | F# | Контракты платформы: `IKeyStore`, `PlatformServices` |
| `src/Relaydo.Protocol` | F# | Прикладной протокол поверх NetSync: connect data, сообщения, анонс обнаружения, ссылка спаривания ([PROTOCOL.md](PROTOCOL.md)) |
| `src/Relaydo.Core` | F# | Логирование, настройки, идентичность, хранилище пиров и прав, узел (`Node`): сервер, клиенты, сессии, спаривание, RPC, обнаружение, переподключение |
| `src/Relaydo.Platform.Desktop` | C# | Хранилища ключей: DPAPI (Windows), Keychain (macOS), Secret Service (Linux) с файловым запасным вариантом |
| `src/Relaydo.UI` | F# | Общий Avalonia-интерфейс |
| `src/Relaydo.Desktop` | F# | Хост Windows/macOS/Linux |
| `src/Relaydo.Android` | C# | Хост Android, Android Keystore, logcat |
| `src/Relaydo.iOS` | C# | Хост iOS, Keychain |
| `tests/Relaydo.Core.Tests` | F# | xUnit |

`Relaydo.slnx` содержит всё. `Relaydo.Desktop.slnf` — только десктоп и тесты, собирается без мобильных workload'ов.

## Требования

- **Все:** .NET SDK 10.0.4xx (закреплён в `global.json`).
- **Android:** workload `android` для SDK 10 и JDK 17+ (рекомендуется Microsoft OpenJDK 21), Android SDK (API 36).
- **iOS:** Mac с Xcode, который поддерживает .NET 10 for iOS, workload `ios`; для устройства — Apple Developer account.

## Команды

Десктоп: тесты и запуск.

```powershell
dotnet test Relaydo.Desktop.slnf
```

```powershell
dotnet run --project src/Relaydo.Desktop
```

### Переносимый пакет

На Windows x64, из корня репозитория в PowerShell:

```powershell
./scripts/Publish-Desktop.ps1 -RuntimeIdentifier win-x64
```

Для распространения используйте один файл
`artifacts/desktop/win-x64/Relaydo.exe`. В него упакованы .NET и нативные
библиотеки Avalonia. При запуске .NET извлекает нужные нативные файлы в
кэш пользователя. Установка .NET на компьютере пользователя не требуется.
Файлы из `bin/Debug` и `bin/Release/net10.0` без RID предназначены для
разработки и требуют установленного .NET.

Каталог данных по умолчанию выбирает ОС. Чтобы задать отдельный каталог,
запустите `Relaydo.exe --data-dir "D:\RelaydoData"`. Ключи, защищённые
хранилищем ОС, зависят от исходной учётной записи или устройства. Перенос
сборки на другой компьютер не переносит существующие сопряжения.

### Проверка сети на десктопе

Второй экземпляр со своей идентичностью (несколько «устройств» на одной машине):

```powershell
dotnet run --project src/Relaydo.Desktop -- --data-dir "$env:TEMP\relaydo-2"
```

Второй экземпляр займёт свободный порт, потому что 47800 занят первым. Устройства на одной машине находят друг друга через LAN-обнаружение.

### Проверка доступа через устройство

1. Запустите актуальную версию Relaydo на A, B и C. Спарьте A с B и C с B.
2. На B выберите A и включите право «Подключаться к другим устройствам
   через это устройство». В карточке C включите «Показывать это устройство
   соседям». Для обнаружения и запроса в обратную сторону разрешите
   ретрансляцию для C и опубликуйте A.
3. Переведите A и C в сети без прямого доступа друг к другу, сохранив
   прямые соединения каждого из них с B. Например, B остаётся в LAN A и
   одновременно подключается к VPN, в котором доступен C. B должен принимать
   TCP и UDP на временном порту приложения с обеих сторон.
4. Если A и C ещё не спарены, на A откройте «Через соседей» и нажмите
   «Запросить спаривание» у C. На C откройте ту же вкладку и примите
   запрос за 60 секунд. Если A и C уже спарены, нажмите «Переподключить» на A.
5. Откройте C на A и проверьте статус «в сети через другое устройство»,
   затем отправьте сообщение и файл.
6. На B снимите право у A. Сессия A ↔ C должна закрыться, а сессии с B
   должны остаться в сети.

Тест настоящего LAN-обнаружения (broadcast по интерфейсам машины) по умолчанию выключен:

```powershell
$env:RELAYDO_TEST_LAN = "1"; dotnet test Relaydo.Desktop.slnf --filter "FullyQualifiedName~LAN"
```

Подробный лог всех тестовых узлов (по умолчанию тесты молчат):

```powershell
$env:RELAYDO_TEST_LOG = "$env:TEMP\relaydo-test-logs"; dotnet test Relaydo.Desktop.slnf --filter "FullyQualifiedName~FileTransfer"
```

### Встроенные плагины

Вкладка «Плагины» показывает активные функции и настройки для следующего
запуска. Устройства и сопряжение обязательны. Чат, передача файлов, общие
папки и ретрансляция включены по умолчанию. Общие папки требуют передачу
файлов. Настройки сохраняются в `settings.json`.

`PluginHost` активирует встроенный каталог из `AppRuntime` по порядку
зависимостей до запуска сети и останавливает плагины в обратном порядке.
В каталоге у каждого плагина есть стабильный идентификатор, метаданные,
зависимости и обработчик активации. Только активные плагины регистрируют свои
RPC и сетевые возможности. Avalonia использует каталог через `AppRuntime`.

В Windows по умолчанию Relaydo запускается при входе пользователя и остаётся
в трее при закрытии окна. Обе настройки доступны внизу окна. Команда «Выход»
в меню значка завершает работу. Профили, запущенные с `--data-dir`, не
регистрируют автозапуск.

Включите плагин «Буфер обмена» на обоих устройствах. На устройстве-источнике
в карточке доверенного устройства включите «Читать мой буфер обмена по
запросу». На другом устройстве нажмите «Прочитать», затем «Скопировать».
Передаются текст, HTML, RTF, изображение, обычные файлы и папки. Размер
снимка ограничен 32 МиБ. Скопированные файлы сохраняются локально в
`clipboard-files`, чтобы принимающее приложение могло вставить их с диска.

Для общей папки выберите «Всем сопряжённым устройствам» или отметьте
конкретные устройства. На другом устройстве откройте карточку владельца
папки и нажмите «Обновить» в разделе «Папки устройства».

Android (APK в `src/Relaydo.Android/bin/Release/net10.0-android/`):

```powershell
dotnet build src/Relaydo.Android -c Release
```

iOS-симулятор (на Mac):

```powershell
dotnet build src/Relaydo.iOS -p:RuntimeIdentifier=iossimulator-arm64
```

## NetSync из локального клона

По умолчанию NetSync берётся из NuGet (версия в `Directory.Packages.props`). Чтобы собирать с локальным клоном (правки в библиотеке видны сразу), создайте в корне `Directory.Build.local.props` (он в `.gitignore`):

```xml
<Project>
  <PropertyGroup>
    <NetSyncLocalPath>D:\Projects\DotNet\NetSync</NetSyncLocalPath>
  </PropertyGroup>
</Project>
```

или передайте разово: `dotnet build -p:NetSyncLocalPath=D:\Projects\DotNet\NetSync`.

## CI

CI собирает десктопное решение и запускает тесты на Windows для изменений в
`main` и pull requests. Отчёт xUnit в формате TRX доступен в GitHub Actions.
Проверки на реальной сети и других платформах описаны выше.

Официальные пакеты готовит отдельный [сценарий выпуска](RELEASING.md).

## Где лежат данные

| ОС | Каталог | Ключи |
|---|---|---|
| Windows | `%LOCALAPPDATA%\Relaydo` | `keys\*.dpapi` (DPAPI, текущий пользователь) |
| macOS | `~/Library/Application Support/Relaydo` | login keychain, сервис `Relaydo` |
| Linux | `$XDG_DATA_HOME/relaydo` или `~/.local/share/relaydo` | Secret Service (`secret-tool`); без него — `keys/*.key` с правами 0600 |
| Android | внутреннее хранилище приложения | `keys/*.aes`, ключ шифрования в Android Keystore |
| iOS | `Library/Application Support/Relaydo` | Keychain, `AfterFirstUnlockThisDeviceOnly` |

В каталоге данных также лежат:
- `peers.json` — спаренные устройства;
- `chat/*.jsonl` — история чата;
- `shared-folders.json` — общие папки;
- `transfers/` — очередь и состояние незавершённых передач.

Полученные файлы по умолчанию сохраняются в `~/Downloads/Relaydo` (на Linux — `XDG_DOWNLOAD_DIR/Relaydo`). Экземпляр с `--data-dir` сохраняет их в `<каталог данных>/Downloads`. Папку можно сменить на вкладке «Общие папки».

Логи: `<каталог данных>/logs/relaydo-ГГГГММДД.log`, хранятся 7 дней.
