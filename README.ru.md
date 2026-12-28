# Relaydo

[English](README.md)

Relaydo связывает доверенные устройства для обмена сообщениями, файлами и текстом из буфера обмена. Приложение поддерживает общие папки и подключение через промежуточное устройство Relaydo.

## Скачать

Скачайте ZIP для Windows x64 на странице [GitHub Releases](https://github.com/VladislavKresov/Relaydo/releases), распакуйте его и запустите Relaydo.exe. Для обновления нажмите **Check for updates** и подтвердите скачивание. Проекты для macOS, Linux, Android и iOS находятся в разработке.

## Разработка

Установите .NET SDK согласно [global.json](global.json). Из корня репозитория запустите:

```powershell
dotnet test Relaydo.Desktop.slnf -c Release
dotnet run --project src/Relaydo.Desktop
```

- [Relaydo API v1, SDK и пример расширения](docs/EXTENSIONS.md)
- [Remote Desktop — просмотр экрана Windows с другого ПК или Android](docs/REMOTE-DESKTOP.md)
- [Структура проекта, локальная сборка и сетевые проверки](docs/BUILD.md)
- [Подготовка выпуска и добавление платформ](docs/RELEASING.md)
- [Описание сетевого протокола](docs/PROTOCOL.md)

## Лицензия

[MIT](LICENSE).
