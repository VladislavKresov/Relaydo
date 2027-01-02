#!/usr/bin/env bash
# Ubuntu 24.04: dbus-daemon python3-gi gir1.2-glib-2.0 pipewire pipewire-bin
# wireplumber gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-pipewire libfontconfig1
# gstreamer1.0-plugins-bad gstreamer1.0-plugins-ugly gstreamer1.0-libav
set -euo pipefail
cd "$(dirname "$0")"
dotnet build Relaydo.Wayland.Tests.csproj -c Release
unset DISPLAY WAYLAND_DISPLAY PIPEWIRE_REMOTE DBUS_SESSION_BUS_ADDRESS
export XDG_SESSION_TYPE=wayland
dbus-run-session -- /usr/bin/python3 portal.py "$PWD/bin/Release/net10.0/Relaydo.Wayland.Tests.dll"
