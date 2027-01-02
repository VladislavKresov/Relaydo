#!/usr/bin/env bash
# Run both sound servers in private sessions. No system devices or desktop daemon required.
set -euo pipefail
cd "$(dirname "$0")"
if (( $# == 0 )); then
    dotnet build Relaydo.Audio.Tests.csproj -c Release
    for backend in pulseaudio pipewire; do
        timeout 55s dbus-run-session -- bash ./run.sh "$backend"
    done
    exit 0
fi

runtime=$(mktemp -d /tmp/relaydo-audio.XXXXXXXX)
pids=()
cleanup() {
    local status=$?
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
    wait || true
    if (( status != 0 )); then tail -n 20 "$runtime/server.log" >&2; fi
    rm -rf -- "$runtime"
}
trap cleanup EXIT
unset DISPLAY WAYLAND_DISPLAY PULSE_SINK PULSE_SOURCE PULSE_COOKIE PULSE_CLIENTCONFIG PIPEWIRE_REMOTE PIPEWIRE_CONFIG_DIR PIPEWIRE_CONFIG_NAME
export LC_ALL=C XDG_RUNTIME_DIR="$runtime" XDG_CONFIG_HOME="$runtime/config" XDG_STATE_HOME="$runtime/state"
export PIPEWIRE_RUNTIME_DIR="$runtime" PULSE_RUNTIME_PATH="$runtime/pulse" PULSE_SERVER="unix:$runtime/pulse/native"
mkdir -p "$PULSE_RUNTIME_PATH" "$XDG_CONFIG_HOME"
echo "Checking isolated $1 output monitor"
case "$1" in
    pulseaudio)
        pulseaudio -n --daemonize=no --exit-idle-time=-1 --use-pid-file=no \
            --load="module-native-protocol-unix socket=$PULSE_RUNTIME_PATH/native" > "$runtime/server.log" 2>&1 &
        pids+=("$!")
        ;;
    pipewire)
        # Load the Pulse server module directly. This also works on CI images
        # where installing the pipewire-pulse service would replace PulseAudio.
        mkdir -p "$XDG_CONFIG_HOME/pipewire/pipewire.conf.d" "$XDG_CONFIG_HOME/wireplumber/main.lua.d" \
            "$XDG_CONFIG_HOME/wireplumber/wireplumber.conf.d"
        echo 'alsa_monitor.enabled = false' > "$XDG_CONFIG_HOME/wireplumber/main.lua.d/89-test.lua"
        echo 'wireplumber.profiles = { main = { monitor.alsa = disabled } }' > "$XDG_CONFIG_HOME/wireplumber/wireplumber.conf.d/90-test.conf"
        cat > "$XDG_CONFIG_HOME/pipewire/pipewire.conf.d/90-test.conf" <<'CONFIG'
context.modules = [ { name = libpipewire-module-protocol-pulse } ]
pulse.properties = { server.address = [ "unix:native" ] }
context.objects = [
    { factory = adapter args = {
        factory.name = support.null-audio-sink
        node.name = relaydo_silent
        media.class = Audio/Source/Virtual
        audio.position = [ FL FR ]
    } }
]
CONFIG
        pipewire >> "$runtime/server.log" 2>&1 &
        pids+=("$!")
        for i in {1..100}; do [[ -S "$runtime/pipewire-0" ]] && break; sleep 0.05; done
        wireplumber >> "$runtime/server.log" 2>&1 &
        pids+=("$!")
        ;;
    *) exit 2 ;;
esac
for i in {1..100}; do
    if [[ -S "$PULSE_RUNTIME_PATH/native" ]] && pactl info >/dev/null 2>&1; then break; fi
    sleep 0.05
done
pactl info | grep 'Server Name'
if [[ $1 == pulseaudio ]]; then
    pactl load-module module-null-source source_name=relaydo_silent
fi
pactl load-module module-null-sink sink_name=relaydo_output
ready() {
    [[ $(pactl get-default-sink) == relaydo_output && $(pactl get-default-source) == relaydo_silent ]]
}
for i in {1..100}; do
    pactl set-default-sink relaydo_output 2>/dev/null || true
    pactl set-default-source relaydo_silent 2>/dev/null || true
    ready && break
    sleep 0.05
done
pactl list short sources
ready || { echo "Could not isolate output monitor from the default input" >&2; exit 1; }
timeout 20s dotnet bin/Release/net10.0/Relaydo.Audio.Tests.dll
ready || { echo "The default audio route changed during the test" >&2; exit 1; }
