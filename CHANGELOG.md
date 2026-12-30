# Relaydo 0.3.0

Relaydo connects trusted computers and phones for remote desktop access, file sharing, messaging and app access. This stable release brings Windows, Ubuntu and Android to the same version.

## Downloads

| Platform | Package | Getting started |
| --- | --- | --- |
| Windows x64 | [Portable ZIP](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-win-x64.zip) | Extract the archive and run `Relaydo.exe`. |
| Ubuntu x86_64 | [Portable tar.gz](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-linux-x64.tar.gz) | Extract to a writable folder and run `Relaydo`. |
| Android ARM64 and x86_64 | [Signed APK](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-android.apk) | Open the APK and confirm installation in Android. |

Both desktop packages include the .NET runtime. Each download has a matching SHA-256 checksum in **Assets**.

## What's new

- **Ubuntu desktop integration.** Relaydo now shows its icon in the window, dock and system tray. Opening the shortcut again brings the existing window to the front. Each profile still runs independently.
- **Tray controls.** Minimize or close the Ubuntu window to keep Relaydo connected. Use **Open Relaydo** or **Quit** in the tray menu. Change this behavior in **Settings**. If the desktop has no tray, closing the window exits Relaydo.
- **Remote Desktop.** Ubuntu can request a session and share its own screen with paired devices. This fixes missing controls in Linux alpha.18. Ubuntu supports Wayland and X11, with separate permissions for viewing and input. The system picker on Wayland asks for approval for each session.
- **Devices and apps.** Find nearby devices and devices shared through a trusted peer in one list. Launch local and remote apps from the Apps tab. Manage built-in features and installed extensions in Plugins.
- **Android.** Enable **Stay connected** to reconnect to paired devices in the background. Nearby discovery pauses while the app runs in the background to reduce battery and network use.

## Updating

Use **Settings → Check for updates**. Ubuntu alpha.17 requires one manual upgrade. Existing profiles, pairings and preferences are kept. On Ubuntu, create a new shortcut in Settings if you moved the app to a different folder.

Ubuntu hosts currently share JPEG video up to Full HD without system audio. See the [Ubuntu guide](https://github.com/VladislavKresov/Relaydo/blob/v0.3.0/docs/LINUX.md) for screen sharing requirements.