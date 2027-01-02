#!/usr/bin/env bash
# Run individual Ubuntu checks from the repository root.
# H.264 fixtures use gstreamer1.0-plugins-bad, gstreamer1.0-plugins-ugly and gstreamer1.0-libav.
# The isolated audio checks use pulseaudio and pulseaudio-utils.
set -euo pipefail
log=$(mktemp)
trap 'rm -f -- "$log"' EXIT
# Include diagnostics from native tests in the workflow summary on failure.
check() {
    "$@" 2>&1 | tee "$log" || {
        if [[ ${GITHUB_ACTIONS:-} == true ]]; then
            tail -n 10 "$log" | while IFS= read -r line; do
                echo "::error::${line//%/%25}"
            done
        fi
        exit 1
    }
}

v=${2:-}
archive="Relaydo-$v-linux-x64.tar.gz"
case "${1:-}" in
    wayland)
        check bash tests/Relaydo.Wayland.Tests/run.sh
        check dbus-run-session -- /usr/bin/python3 -B tests/Relaydo.Wayland.Tests/notifications.py \
            tests/Relaydo.Wayland.Tests/bin/Release/net10.0/Relaydo.Wayland.Tests.dll
        ;;
    x11)
        unset WAYLAND_DISPLAY
        export XDG_SESSION_TYPE=x11
        check bash tests/Relaydo.Audio.Tests/run.sh
        check dotnet build tests/Relaydo.X11.Tests -c Release
        for extra in '' '-extension MIT-SHM'; do
            check xvfb-run -a -s "-screen 0 1600x900x24 -nolisten tcp -noreset $extra" \
                dotnet run --project tests/Relaydo.X11.Tests -c Release --no-build
        done
        ;;
    package)
        check pwsh ./scripts/Publish-Desktop.ps1 -RuntimeIdentifier linux-x64 -OutputDirectory artifacts/linux-out -Version "$v"
        install -Dm755 artifacts/linux-out/Relaydo "stage/Relaydo-$v/Relaydo"
        cp LICENSE "stage/Relaydo-$v/"
        mkdir -p release
        tar -C stage -czf "release/$archive" "Relaydo-$v"
        (cd release && sha256sum "$archive" > "$archive.sha256")
        ;;
    updates)
        export RELAYDO_LINUX_PACKAGE="$PWD/release/$archive"
        check dotnet test tests/Relaydo.LinuxUpdates.Tests -c Release
        ;;
    launch)
        dir=$(mktemp -d)
        tar -C "$dir" -xzf "release/$archive"
        portal="$PWD/tests/Relaydo.Wayland.Tests/portal.py"
        cd "$dir/Relaydo-$v"
        test -f LICENSE
        test -x Relaydo
        export XDG_SESSION_TYPE=x11
        unset WAYLAND_DISPLAY
        xvfb-run -a -s '-screen 0 1280x960x24 -nolisten tcp' bash -euo pipefail <<'TEST'
./Relaydo --data-dir "$PWD/test-profile" > app.log 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT
for i in {1..45}; do
    if ! kill -0 "$pid" 2>/dev/null; then break; fi
    if xwininfo -name Relaydo 2>/dev/null | grep 'Map State: IsViewable'; then
        sleep 3
        kill -0 "$pid"
        xwininfo -name Relaydo | grep 'Map State: IsViewable'
        grep -F 'Remote Desktop: X11; viewer=True; sharing=True; control=True' app.log
        exit 0
    fi
    sleep 1
done
grep -F 'Remote Desktop:' app.log || true
exit 1
TEST
        # The Wayland portal provides the permissions. Xvfb only displays the Avalonia window.
        export XDG_SESSION_TYPE=wayland
        check xvfb-run -a -s '-screen 0 1280x960x24 -nolisten tcp' dbus-run-session -- \
            /usr/bin/python3 "$portal" --app "$PWD/Relaydo"
        ;;
    shell)
        dir=$(mktemp -d)
        tar -C "$dir" -xzf "release/$archive"
        check xvfb-run -a -s '-screen 0 1280x960x24 -nolisten tcp -noreset' dbus-run-session -- \
            /usr/bin/python3 tests/Relaydo.Wayland.Tests/shell.py "$dir/Relaydo-$v/Relaydo"
        ;;
    *) echo "Usage: bash scripts/Test-Linux.sh {wayland|x11|package|updates|launch|shell} [version]" >&2; exit 2 ;;
esac
