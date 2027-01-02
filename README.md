# Relaydo

[Русский](README.ru.md) · [Ubuntu guide](docs/LINUX.md)

Relaydo connects trusted Windows PCs, Ubuntu computers and Android devices. Send messages and files, share folders or view and control another device. Devices can connect directly or through a third device running Relaydo. You choose what each device can access.

[Ubuntu preview 0.3.1-alpha.2](https://github.com/VladislavKresov/Relaydo/releases/tag/linux-0.3.1-alpha.2) can install missing screen sharing, input, video and audio packages from **Settings → Remote Desktop → Install dependencies**. Review the list, approve the system prompt and select **Restart Relaydo**. See the [Ubuntu setup guide](docs/LINUX.md#install-dependencies).

The [0.3.1-alpha.1 preview for all three platforms](https://github.com/VladislavKresov/Relaydo/releases/tag/v0.3.1-alpha.1) introduced Ubuntu system audio and hardware H.264, full-screen viewing, a multi-row keyboard, single-app sharing fixes on Android and background notifications.

## Download Relaydo 0.3.0

Choose your package under **Assets** on the [0.3.0 stable release page](https://github.com/VladislavKresov/Relaydo/releases/tag/v0.3.0).

| Platform | Download | First launch |
| --- | --- | --- |
| Windows x64 | [`Relaydo-0.3.0-win-x64.zip`](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-win-x64.zip) | Extract the ZIP and run `Relaydo.exe`. |
| Ubuntu x86_64 | [`Relaydo-0.3.0-linux-x64.tar.gz`](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-linux-x64.tar.gz) | Extract to a writable folder and run `Relaydo`. |
| Android ARM64 or x86_64 | [`Relaydo-0.3.0-android.apk`](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-android.apk) | Open the APK and confirm installation in Android. |

The desktop packages include the .NET runtime. For updates, open **Settings → Relaydo updates → Check for updates** and select **Download and restart**. On Android, select **Download APK**, then open the downloaded file to install it. Ubuntu users on alpha.17 need a [one-time manual upgrade](docs/LINUX.md#updates). From alpha.18 onward, Relaydo checks for updates at startup by default.

## Pair your devices

On the first device, open **Devices → Show code**. On the second, select **Add device → Enter code**. Once paired, open the other device under **My devices**. Use **Access** to review or revoke its permissions.

### Connect through another device

Suppose your phone and your office PC can both reach your laptop. Pair each with the laptop and keep all three online.

1. On the laptop, open the phone’s **Access** tab and enable **Connect to others through this device**.
2. Still on the laptop, open the office PC’s **Access** tab and enable **Show this device to my peers**.
3. On the phone, find the office PC under **Devices → Available devices**. Check the relay name and select **Request pairing**.
4. On the office PC, accept the request under **Devices → Incoming requests**.

If several relays are available, choose one on the device card. Select **Refresh** next to **My devices** to update the list immediately.

## Use a paired device

- **Remote Desktop** — open the device’s **Overview** and request screen sharing or control. Check the requesting device’s name and code before approving. To control Android, enable Relaydo’s accessibility service on the phone. See the [Remote Desktop guide in Russian](docs/REMOTE-DESKTOP.md).
- **Chat and files** — open a device to send messages or files. The main **Files** page shows transfers and shared folders. **Clipboard** is available on Windows and Android.
- **Apps and plugins** — open **Apps** to run a local app or one shared by a connected device. Manage built-in features under **Plugins**. On desktop, install and update plugins in **Plugins → Catalog**.

## Settings

- **Ubuntu** — Relaydo has an application icon and a tray icon. With tray support, minimizing or closing the window sends it to the tray by default. Click the tray icon, select **Open Relaydo** or launch the same profile again to restore the window. Select **Quit** to exit. If the tray is unavailable, closing the window exits Relaydo. Control tray behavior under **Minimizing and closing**. **Remote Desktop** shows whether this PC can share its screen and accept control. See the [Ubuntu guide](docs/LINUX.md).
- **Android** — after pairing, enable **Background activity → Stay connected** to reconnect to trusted devices while the app is minimized. Nearby discovery pauses in the background. Stop from the notification or close the app. Android may defer network access during deep sleep.
- **Appearance** — choose English or Russian and a light or dark theme on each device. Select **System** to follow the device defaults.

## Development

Install the .NET SDK specified in [global.json](global.json). Run these commands from the repository root.

```sh
dotnet test Relaydo.Desktop.slnf -c Release
dotnet run --project src/Relaydo.Desktop
```

- [Project layout, local builds and network tests](docs/BUILD.md)
- [Plugin screens and localized labels](docs/PLUGIN-UI.md)
- [Relaydo API v1, extension SDK and example](docs/EXTENSIONS.md)
- [Network protocol](docs/PROTOCOL.md)
- [Release process](docs/RELEASING.md)
- [Relaydo logo and Pulse palette](docs/brand/index.html)

## License

[MIT](LICENSE).
