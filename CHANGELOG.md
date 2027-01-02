# Relaydo 0.3.1-alpha.2 for Ubuntu x86_64

Install missing Remote Desktop components directly from Relaydo. This Linux preview covers screen sharing, input, video and system audio on Ubuntu and compatible APT desktops.

1. Open **Settings → Remote Desktop**. Review the missing packages for your current Wayland or X11 session.
2. Select **Install dependencies** and approve the system prompt. Relaydo checks the packages again when installation finishes.
3. Select **Restart Relaydo** to load the new components.

[Download the portable archive](https://github.com/VladislavKresov/Relaydo/releases/download/linux-0.3.1-alpha.2/Relaydo-0.3.1-alpha.2-linux-x64.tar.gz) or enable **Include prereleases** and check for updates. See the [Ubuntu setup guide](https://github.com/VladislavKresov/Relaydo/blob/linux-0.3.1-alpha.2/docs/LINUX.md#install-dependencies) for requirements and troubleshooting.

# Relaydo 0.3.1-alpha.1

This prerelease adds system audio and hardware video encoding on Ubuntu, full-screen viewing and device notifications on Windows, Ubuntu and Android.

## Downloads

| Platform | Package | Getting started |
| --- | --- | --- |
| Windows x64 | [Portable ZIP](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.1-alpha.1/Relaydo-0.3.1-alpha.1-win-x64.zip) | Extract the archive and run `Relaydo.exe`. |
| Ubuntu x86_64 | [Portable tar.gz](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.1-alpha.1/Relaydo-0.3.1-alpha.1-linux-x64.tar.gz) | Extract to a writable folder and run `Relaydo`. |
| Android ARM64 and x86_64 | [Signed APK](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.1-alpha.1/Relaydo-0.3.1-alpha.1-android.apk) | Open the APK and confirm installation in Android. |

Both desktop packages include the .NET runtime. Each download has a matching SHA-256 checksum in **Assets**.

## Remote Desktop

- **Ubuntu video.** Relaydo tries GStreamer hardware H.264 encoders on NVIDIA and VA-API devices. If the driver or receiver cannot use H.264, the session falls back to JPEG. Check the codec, resolution and frame rate in the viewer. Each Wayland viewer still needs a separate portal selection.
- **Ubuntu sound.** Enable **Listen to system audio** before connecting. The host shares the playback mix through PulseAudio or PipeWire-Pulse with a separate audio permission. The microphone is never selected. See the [Ubuntu setup guide](https://github.com/VladislavKresov/Relaydo/blob/v0.3.1-alpha.1/docs/LINUX.md#video-and-system-audio).
- **Full screen.** Use the expand button or **Ctrl + Alt + F11**. The floating controls keep the on-screen keyboard and exit button within reach. Use Back on Android to leave full screen.
- **Keyboard.** Letters follow the rows of a physical keyboard. Use **Win** to open Start on Windows, or **Win+** followed by a key for a shortcut. **RU** switches the key labels for a Russian keyboard. The remote PC determines its active layout.
- **Android sharing.** Sharing one app can start after Android switches to it. The capture adjusts when the window changes size. For remote control, share the entire display.

## Notifications and background connections

Messages, pairing requests, access requests and screen sharing invitations can now appear in system notifications while Relaydo is in the background. Opening a notification never grants permission. Message contents stay inside Relaydo.

On Android, allow notifications and turn on **Stay connected** after pairing. Pending requests can wait for you to reopen the app until the request expires. Notifications use your existing Relaydo connection. Force stopping the app ends delivery, and Android may restrict connectivity during deep sleep.

## Updating

Enable **Include prereleases** in update settings, then check for updates. The current stable release remains [0.3.0](https://github.com/VladislavKresov/Relaydo/releases/tag/v0.3.0).
