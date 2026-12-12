# Relaydo

[Русский](README.ru.md)

Relaydo connects trusted devices so you can send messages, files, and clipboard text. It supports shared folders and connections through an intermediate Relaydo device.

## Download

Download the portable Windows x64 ZIP from [GitHub Releases](https://github.com/VladislavKresov/Relaydo/releases). Extract it and run `Relaydo.exe`. To install a newer version, select **Check for updates** in the app and confirm the download.

The macOS, Linux, Android, and iOS targets are in development.

## Development

Install the .NET SDK specified in [global.json](global.json), then run these commands from the repository root:

```powershell
dotnet test Relaydo.Desktop.slnf -c Release
dotnet run --project src/Relaydo.Desktop
```

- [Relaydo API v1, extension SDK and example](docs/EXTENSIONS.md)
- [Project layout, local builds, and network tests](docs/BUILD.md)
- [Release process and platform support](docs/RELEASING.md)
- [Network protocol](docs/PROTOCOL.md)

## License

[MIT](LICENSE).
