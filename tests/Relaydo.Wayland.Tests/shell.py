"""Packaged Ubuntu desktop checks. Run only on a fresh Xvfb display and private D-Bus."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from Xlib import X, display as xdisplay
from portal import Gio, GLib, V, process

WATCHER = "org.kde.StatusNotifierWatcher"
ITEM = "org.kde.StatusNotifierItem"
DBUS = "org.freedesktop.DBus"
XML = f"""<node><interface name="{WATCHER}">
    <method name="RegisterStatusNotifierItem"><arg type="s" direction="in"/></method>
    <property name="IsStatusNotifierHostRegistered" type="b" access="read"/>
    <property name="RegisteredStatusNotifierItems" type="as" access="read"/>
    <property name="ProtocolVersion" type="i" access="read"/>
    <signal name="StatusNotifierItemRegistered"><arg type="s"/></signal>
</interface></node>"""


def call(name, path, interface, method, args):
    return bus.call_sync(name, path, interface, method, args, None, Gio.DBusCallFlags.NONE, 3000, None).unpack()


def register(connection, sender, path, iface, method, args, reply):
    global service
    name, = args.unpack()
    service = sender if name.startswith("/") else name
    reply.return_value(V("()", ()))
    connection.emit_signal(None, path, iface, "StatusNotifierItemRegistered", V("(s)", (service,)))


def read_property(_, sender, path, iface, key):
    if key == "ProtocolVersion":
        return V("i", 0)
    if key == "IsStatusNotifierHostRegistered":
        return V("b", True)
    return V("as", [service + "/StatusNotifierItem"] if service else [])


def property_of_item(key):
    return call(service, "/StatusNotifierItem", DBUS + ".Properties", "Get", V("(ss)", (ITEM, key)))[0]


def wait_for(description, check, seconds=12):
    context = GLib.MainContext.default()
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        while context.pending():
            context.iteration(False)
        if check():
            print("PASS", description, flush=True)
            return
        time.sleep(0.08)
    raise AssertionError("Timeout: " + description)


def windows():
    result = subprocess.run(["xdotool", "search", "--onlyvisible", "--name", "^Relaydo$"],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, timeout=3)
    return result.stdout.split()


def command(*args):
    return subprocess.check_output(args, timeout=6, text=True, errors="replace")


def shell(home, executable):
    global bus, service
    service = None
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)
    bus.register_object("/StatusNotifierWatcher", Gio.DBusNodeInfo.new_for_xml(XML).interfaces[0],
                        register, read_property, None)
    assert call(DBUS, "/org/freedesktop/DBus", DBUS, "RequestName", V("(su)", (WATCHER, 4))) == (1,)
    desktop = home / "Desktop"
    desktop.mkdir()
    shortcut = desktop / "Relaydo.desktop"
    shortcut.write_text(f'[Desktop Entry]\nType=Application\nName=Relaydo\nTerminal=false\nExec="{executable}"\n'
                        'Icon=/previous/icon.png\nCategories=Network;\nX-Relaydo-Shortcut=true\n')
    shortcut.chmod(0o755)
    with process("openbox", stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL):
        wait_for("isolated window manager", lambda: "Openbox" in subprocess.run(["wmctrl", "-m"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True).stdout)
        with process(executable, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as client:
            wait_for("one visible window and registered tray item", lambda: service and len(windows()) == 1, 35)
            window, = windows()
            assert "Relaydo" in command("xprop", "-id", window, "WM_CLASS"), "WM_CLASS missing"
            # xprop may suppress large icons when stdout is not a terminal.
            display = xdisplay.Display()
            try:
                native = display.create_resource_object("window", int(window))
                prop = native.get_full_property(display.intern_atom("_NET_WM_ICON"), X.AnyPropertyType)
                assert prop and prop.format == 32, "No _NET_WM_ICON on the mapped window"
                width, height = prop.value[:2]
                pixels = prop.value[2:2 + width * height]
                assert width > 0 and height > 0 and len(pixels) == width * height
                assert len(set(pixels)) > 2 and max(pixels) >= (1 << 24), "Empty window icon"
                print(f"PASS _NET_WM_ICON {width}x{height}", flush=True)
            finally:
                display.close()
            data = home / "data"
            for launcher in [shortcut, data / "applications/Relaydo.desktop"]:
                command("desktop-file-validate", launcher)
                assert "StartupWMClass=Relaydo" in launcher.read_text() and "Icon=Relaydo" in launcher.read_text()
            assert (data / "icons/hicolor/256x256/apps/Relaydo.png").read_bytes().startswith(b"\x89PNG")
            assert property_of_item("Status") == "Active"
            assert property_of_item("IconPixmap") or property_of_item("IconName")
            print("PASS window, launcher, desktop registration and tray icons", flush=True)
            menu = property_of_item("Menu")
            _, layout = call(service, menu, "com.canonical.dbusmenu", "GetLayout", V("(iias)", (0, -1, ["label"])))
            entries = {item[1].get("label", "").replace("_", ""): item[0] for item in layout[2]}
            assert "Open Relaydo" in entries and "Quit" in entries, f"Open/Quit actions missing: {entries}"
            command("xdotool", "windowminimize", window)
            wait_for("minimized out of the taskbar", lambda: not windows() and hex(int(window))[2:] not in command("wmctrl", "-l"))
            command("gio", "launch", str(shortcut))
            wait_for("launcher restores original window", lambda: windows() == [window] and client.poll() is None)
            assert subprocess.run([executable], timeout=6, stdout=subprocess.DEVNULL).returncode == 0
            assert windows() == [window] and client.poll() is None
            command("wmctrl", "-ic", hex(int(window)))
            wait_for("close keeps process running in tray", lambda: not windows() and client.poll() is None)
            call(service, "/StatusNotifierItem", ITEM, "Activate", V("(ii)", (0, 0)))
            wait_for("tray click restores original window", lambda: windows() == [window])
            command("wmctrl", "-ic", hex(int(window)))
            wait_for("return to tray", lambda: not windows() and client.poll() is None)
            assert call(DBUS, "/org/freedesktop/DBus", DBUS, "ReleaseName", V("(s)", (WATCHER,))) == (1,)
            wait_for("window recovers if tray disappears", lambda: windows() == [window])
            command("wmctrl", "-ic", hex(int(window)))
            wait_for("close without tray exits", lambda: client.poll() == 0)


if __name__ == "__main__":
    display = os.environ.get("DISPLAY", "")
    assert display.startswith(":") and display[1:].isdigit()
    pid = int(Path(f"/tmp/.X{display[1:]}-lock").read_text())
    assert Path(f"/proc/{pid}/comm").read_text().strip() == "Xvfb" and os.environ.get("DBUS_SESSION_BUS_ADDRESS")
    with tempfile.TemporaryDirectory(prefix="relaydo-shell-") as directory:
        os.environ.update(HOME=directory, XDG_RUNTIME_DIR=directory, XDG_SESSION_TYPE="x11",
                          XDG_DATA_HOME=directory + "/data", XDG_CONFIG_HOME=directory + "/config",
                          XDG_CACHE_HOME=directory + "/cache", LC_ALL="C.UTF-8", LANG="en_US.UTF-8")
        os.environ.pop("WAYLAND_DISPLAY", None)
        shell(Path(directory), Path(sys.argv[1]).resolve(strict=True))
