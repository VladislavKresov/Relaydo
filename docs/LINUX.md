# Relaydo for Ubuntu x86_64

[Ubuntu preview 0.3.1-alpha.2](https://github.com/VladislavKresov/Relaydo/releases/tag/linux-0.3.1-alpha.2) · [Stable 0.3.0](https://github.com/VladislavKresov/Relaydo/releases/tag/v0.3.0) · [Pair your devices](../README.md#pair-your-devices) · [README in Russian](../README.ru.md)

## First launch

For in-app installation of Remote Desktop components, download [`Relaydo-0.3.1-alpha.2-linux-x64.tar.gz`](https://github.com/VladislavKresov/Relaydo/releases/download/linux-0.3.1-alpha.2/Relaydo-0.3.1-alpha.2-linux-x64.tar.gz). Extract it to a permanent folder you can write to, then run `Relaydo` as your regular user. The archive includes the .NET runtime. Continue to [Install dependencies](#install-dependencies).

Relaydo stores your settings and paired devices separately from the executable in `$XDG_DATA_HOME/relaydo` or, by default, `~/.local/share/relaydo`.

## Desktop shortcut and tray

Relaydo uses its own icon for the application window and system tray. To add a desktop shortcut, select **Settings → Desktop → Create desktop shortcut**. If Ubuntu prompts you, right-click the shortcut and choose **Allow Launching**. Recreate the shortcut after moving the executable.

Launching Relaydo again from the shortcut or executable brings back the existing window for that profile. A separate profile started with `--data-dir` has its own window.

| What you want to do | How to do it |
| --- | --- |
| Keep Relaydo running in the tray | Minimize or close the window. This is the default when the desktop provides a tray. |
| Restore the window | Click the tray icon, select **Open Relaydo** from its menu, or launch the same profile again. |
| Exit completely | Select **Quit** from the tray menu. |
| Quit when closing the window | Turn off **Settings → Minimizing and closing → Send to tray on minimize or close**. |

When the desktop has no system tray, the switch is unavailable. Minimizing works normally and closing the window quits Relaydo. If the tray disappears while Relaydo is hidden, the window reappears.

## Updates

- **From alpha.17** — quit the old copy, extract the current archive, then start the new executable with the same profile. Your existing pairings and settings carry over. Recreate the shortcut if the path changed.
- **From alpha.18 onward** — Relaydo checks for updates at startup by default. To check manually, open **Settings → Relaydo updates → Check for updates**. Select **Download and restart** to install an available version. Relaydo verifies the package size and SHA-256 digest against the GitHub release metadata.

You can turn off startup checks or change **Include prereleases** in the same section. Stable releases are available with prereleases turned off.

## Remote Desktop

### Install dependencies

Starting with **0.3.1-alpha.2**, you can set up Remote Desktop without a terminal on Ubuntu and compatible APT desktops. If you have an earlier build, enable **Include prereleases** and [check for updates](#updates) or [download the Ubuntu preview](https://github.com/VladislavKresov/Relaydo/releases/tag/linux-0.3.1-alpha.2).

1. Open **Settings → Remote Desktop**. Review the missing packages for your current session. If all packages are present, you can skip installation.
2. Select **Install dependencies**. Approve the system authentication dialog from polkit. Run Relaydo as your regular user.
3. Wait for Relaydo to check the packages again. Finish active sessions and select **Restart Relaydo** to load the new components.

Relaydo uses your configured APT repositories. On Wayland it checks PipeWire and the desktop portal for GNOME, KDE or a supported wlroots session. On X11 it checks the libraries for screen capture and input. Both sessions use GStreamer for H.264 and the PulseAudio client library for playback audio. The installer leaves your graphics drivers, active sound server and credential store in place.

### Connect from Ubuntu

Open **Devices**, choose an online device under **My devices** and select **Overview → Remote desktop**. Choose **Request screen sharing** to watch, or request control to use the keyboard and mouse. Click the remote image to direct input to the other device. Use Relaydo’s on-screen keys for shortcuts that Ubuntu handles locally.

You can connect to another device even when Ubuntu cannot share its own screen. If the buttons are missing, check that **Remote Desktop** is enabled under **Plugins** on both devices, restart Relaydo after any changes and wait for the connection to return.

### Share your Ubuntu screen

1. On the other device, open the Ubuntu computer’s **Overview** and request screen sharing or control.
2. On Ubuntu, verify the requesting device’s name and code before approving. Close any private windows and remember that notifications may appear on the shared screen.
3. On **Wayland**, select the monitor in the system dialog. For control, allow both keyboard and pointer access. Each viewer needs a separate system confirmation, even when Relaydo remembers your approval. On **X11**, Relaydo shares the primary monitor.
4. To end sharing, select **Stop** on the host’s sharing indicator. To review or revoke permissions, open the requesting device’s card on Ubuntu and select **Access**.

Keyboard input follows the host’s active layout. When sending text to an X11 host, the characters must be available in that layout. In the 0.3.1 preview, select **Win** on the on-screen keyboard to open Start on Windows or **Win+** to prepare a shortcut. Toggle full screen with **Ctrl + Alt + F11**.

### Video and system audio

The stable 0.3.0 build uses JPEG without audio on Ubuntu. The 0.3.1 preview adds H.264 and playback audio on both Wayland and X11. Use [Install dependencies](#install-dependencies) to add missing components.

- **Video.** The host tries NVIDIA NVENC and VA-API encoders available to the current user. Some older VA-API stacks also require `gstreamer1.0-vaapi`. Encoding depends on the GPU and driver. A listed encoder can still reject the requested size or format. Playback uses `avdec_h264` on Ubuntu. The viewer reports H.264 or JPEG and the actual frame rate. Up to 60 fps is a target, and JPEG remains available without the optional components.
- **Sound.** Use a running PulseAudio or PipeWire-Pulse session. Enable **Listen to system audio** on the viewer before connecting and approve audio on the host. This shares all audio on the default output at session start, including other apps. There is no microphone fallback. If that output disappears, reconnect after selecting a working output. On a PC with speakers, consider headphones to prevent feedback.
- **Privacy.** Every Wayland connection has its own portal selection, encoder and frame history. System notifications are delivered by the desktop notification service while Relaydo is running in the background. Selecting one opens Relaydo. Permission decisions stay inside the app.

### Check screen sharing availability

Open **Settings → Remote Desktop** on Ubuntu. The status shows whether sharing and control are available and identifies missing components. If you see **view only**, the current session can share the screen but cannot accept keyboard and mouse input.

- **No installation button.** Check your Relaydo version. The installer requires a compatible APT desktop and a graphical polkit authentication agent.
- **Packages still missing.** Check your network connection and available software sources, wait for other system updates to finish, then try again.
- **No system picker on Wayland.** If the desktop portal has just been installed, sign out and back in to start a fresh desktop session. The portal determines whether remote control is available.
- **Switched between Wayland and X11.** Open **Settings → Remote Desktop** again to check the components for your new session.
