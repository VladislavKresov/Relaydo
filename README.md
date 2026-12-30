# Relaydo

[Русский](README.ru.md)

Relaydo connects trusted devices so you can send messages, files, and clipboard text. It supports shared folders and connections through an intermediate Relaydo device.

## Download

Download the portable Windows x64 ZIP from [GitHub Releases](https://github.com/VladislavKresov/Relaydo/releases). Extract it and run `Relaydo.exe`. To install a newer version, open **Settings**, select **Check for updates** and confirm the download.

For **Ubuntu x86_64**, extract the `linux-x64.tar.gz` from [GitHub Releases](https://github.com/VladislavKresov/Relaydo/releases) to a writable folder and run `Relaydo`. Desktop shortcuts and updates are available in **Settings**. See [Ubuntu setup and Remote Desktop](docs/LINUX.md) for Wayland and X11.

The macOS, Android, and iOS targets are in development.

## Finding your way around

- **Devices → Available devices** lists nearby devices and those shared by a connected device. Select **Refresh** next to **My devices** to update the list.
  - To pair directly, select **Show code** on one device and **Add device → Enter code** on the other.
  - For a shared device, check the relay name below the device name and select **Request pairing**. On the other device, accept the request under **Incoming requests** at the top of **Devices**.
  - Open a device card for remote desktop, chat, file exchange, clipboard and access permissions. On wide screens chat stays beside the active tool.
- In **Apps**, launch a local app or one shared by a connected device. You can also launch a remote app from its host’s device card.
- In **Files**, see transfers and manage the folders you share. To send a file, choose a device and then its **Files** tab.
- In **Plugins**, manage built-in features. On desktop, use **Plugins → Catalog** to install and update plugins.
- On Android, pair a device and enable **Settings → Background activity → Stay connected** to reconnect while the app is minimized. Stop from the notification or close the app. Nearby discovery pauses in the background. Android may defer network access during deep sleep.

## Appearance and language

In **Settings**, choose English or Russian and a light or dark theme. Use **System** to follow the device defaults.

Each device remembers its own theme and language. Both themes use the [Relaydo logo and Pulse palette](docs/brand/index.html).

## Development

Install the .NET SDK specified in [global.json](global.json), then run these commands from the repository root:

```powershell
dotnet test Relaydo.Desktop.slnf -c Release
dotnet run --project src/Relaydo.Desktop
```

- [Plugin screens and localized labels](docs/PLUGIN-UI.md)
- [Relaydo API v1, extension SDK and example](docs/EXTENSIONS.md)
- [Project layout, local builds, and network tests](docs/BUILD.md)
- [Release process and platform support](docs/RELEASING.md)
- [Network protocol](docs/PROTOCOL.md)

## License

[MIT](LICENSE).
