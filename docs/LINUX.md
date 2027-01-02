# Relaydo for Ubuntu x86_64

[Download Relaydo 0.3.0](https://github.com/VladislavKresov/Relaydo/releases/tag/v0.3.0) · [Pair your devices](../README.md#pair-your-devices) · [README in Russian](../README.ru.md)

## First launch

Download [`Relaydo-0.3.0-linux-x64.tar.gz`](https://github.com/VladislavKresov/Relaydo/releases/download/v0.3.0/Relaydo-0.3.0-linux-x64.tar.gz) from the stable release. Extract it to a permanent folder you can write to, then run `Relaydo`. The archive includes the .NET runtime. Run Relaydo as your regular user.

If you prefer the terminal, run these commands from the folder containing the archive.

```bash
mkdir -p "$HOME/Applications"
tar -xzf Relaydo-0.3.0-linux-x64.tar.gz -C "$HOME/Applications"
"$HOME/Applications/Relaydo-0.3.0/Relaydo"
```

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

The stable 0.3.0 build uses JPEG without audio on Ubuntu. The [0.3.1 preview](https://github.com/VladislavKresov/Relaydo/releases/tag/v0.3.1-alpha.1) adds H.264 and playback audio on both Wayland and X11. Install the optional components and restart Relaydo.

```bash
sudo apt install libpulse0 gstreamer1.0-tools gstreamer1.0-plugins-bad gstreamer1.0-libav
gst-inspect-1.0 | grep -E 'nvh264enc|vah264enc|vah264lpenc|vaapih264enc|avdec_h264|h264parse'
```

- **Video.** The host tries NVIDIA NVENC and VA-API encoders available to the current user. Some older VA-API stacks also require `gstreamer1.0-vaapi`. Encoding depends on the GPU and driver. A listed encoder can still reject the requested size or format. Playback uses `avdec_h264` on Ubuntu. The viewer reports H.264 or JPEG and the actual frame rate. Up to 60 fps is a target, and JPEG remains available without the optional components.
- **Sound.** Use a running PulseAudio or PipeWire-Pulse session. Enable **Listen to system audio** on the viewer before connecting and approve audio on the host. This shares all audio on the default output at session start, including other apps. There is no microphone fallback. If that output disappears, reconnect after selecting a working output. On a PC with speakers, consider headphones to prevent feedback.
- **Privacy.** Every Wayland connection has its own portal selection, encoder and frame history. System notifications are delivered by the desktop notification service while Relaydo is running in the background. Selecting one opens Relaydo. Permission decisions stay inside the app.

### Check screen sharing availability

Open **Settings → Remote Desktop** on Ubuntu. The status shows whether sharing and control are available and identifies missing components. If you see **view only**, the current session can share the screen but cannot accept keyboard and mouse input.

For **GNOME Wayland**, install any missing desktop portal and media components.

```bash
sudo apt install xdg-desktop-portal xdg-desktop-portal-gnome pipewire gstreamer1.0-pipewire gstreamer1.0-plugins-base
```

Restart Relaydo after installing packages. If the system dialog still does not appear, sign out of Ubuntu and sign back in to restart the desktop session.

For **X11**, check that you are in an X11 session. The following packages provide X11 capture, cursor, screen saver and input support.

```bash
sudo apt install libx11-6 libxrandr2 libxfixes3 libxss1 libxtst6 libxkbcommon0 libx11-xcb1 libxcb-shm0
```

Restart Relaydo and check **Settings → Remote Desktop** again.
