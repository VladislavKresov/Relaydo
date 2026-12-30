"""Private D-Bus portal for the synthetic client or the published Relaydo app under Xvfb."""
import contextlib
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import tempfile
import time
import traceback

from gi.repository import Gio, GLib

ROOT = "/org/freedesktop/portal/desktop"
DESKTOP = "org.freedesktop.portal.Desktop"
REMOTE = "org.freedesktop.portal.RemoteDesktop"
CAST = "org.freedesktop.portal.ScreenCast"
REQUEST = "org.freedesktop.portal.Request"
SESSION = "org.freedesktop.portal.Session"
V = GLib.Variant


def interface(name, methods, properties):
    xml = f'<node><interface name="{name}">'
    for method, (args, ret) in methods.items():
        xml += f'<method name="{method}">'
        xml += ''.join(f'<arg direction="in" type="{arg}"/>' for arg in args)
        xml += f'<arg direction="out" type="{ret}"/>' if ret else ''
        xml += '</method>'
    xml += ''.join(f'<property name="{k}" type="u" access="read"/>' for k in properties)
    info = Gio.DBusNodeInfo.new_for_xml(xml + '</interface></node>')
    return info.interfaces[0]


class Portal:
    def __init__(self, runtime, node, serial):
        self.runtime, self.node, self.serial = runtime, node, serial
        self.bus = Gio.bus_get_sync(Gio.BusType.SESSION)
        self.sessions = {}
        self.probes = set()
        self.starts = self.fds = 0
        self.events = [
            ("NotifyPointerMotionAbsolute", (node, 639.0, 359.0)),
            ("NotifyPointerButton", (272, 1)),
            ("NotifyKeyboardKeycode", (30, 1)),
            ("NotifyPointerButton", (272, 0)),
            ("NotifyKeyboardKeycode", (30, 0)),
            ("NotifyKeyboardKeysym", (0x01000000 | ord("я"), 1)),
            ("NotifyKeyboardKeysym", (0x01000000 | ord("я"), 0)),
        ]
        self.failure = None
        options = "a{sv}"
        shared = {"CreateSession": ([options], "o"), "Start": (["o", "s", options], "o")}
        self.register(CAST, {**shared, "SelectSources": (["o", options], "o"),
                             "OpenPipeWireRemote": (["o", options], "h")},
                      {"AvailableSourceTypes": 1, "AvailableCursorModes": 3})
        self.register(REMOTE, {**shared, "SelectDevices": (["o", options], "o"),
                               "NotifyPointerMotionAbsolute": (["o", options, "u", "d", "d"], ""),
                               **{key: (["o", options, "i", "u"], "") for key in
                                  ("NotifyPointerButton", "NotifyKeyboardKeycode", "NotifyKeyboardKeysym")}},
                      {"AvailableDeviceTypes": 3})
        name = self.bus.call_sync("org.freedesktop.DBus", "/org/freedesktop/DBus",
                                  "org.freedesktop.DBus", "RequestName", V("(su)", (DESKTOP, 4)),
                                  None, Gio.DBusCallFlags.NONE, 2000, None)
        assert name.unpack() == (1,), "Private test bus is required"

    def register(self, name, methods, properties):
        def read_property(bus, sender, path, iface, key):
            if self.node is None:
                # Match the packaged process itself, even if another bus client introspects the portal.
                pid, = bus.call_sync("org.freedesktop.DBus", "/org/freedesktop/DBus",
                                     "org.freedesktop.DBus", "GetConnectionUnixProcessID",
                                     V("(s)", (sender,)), None, Gio.DBusCallFlags.NONE, 1500, None).unpack()
                self.probes.add((pid, iface, key))
            return V("u", properties[key])
        self.bus.register_object(ROOT, interface(name, methods, properties), self.call, read_property, None)

    def call(self, bus, sender, path, iface, method, parameters, reply):
        try:
            self.handle(bus, sender, iface, method, parameters.unpack(), reply)
        except Exception:
            self.failure = traceback.format_exc()
            reply.return_dbus_error("org.freedesktop.portal.Error.Failed", "Portal assertion failed")

    def handle(self, bus, sender, iface, method, args, reply):
        if self.node is None:
            raise AssertionError("Startup must not request a capture or control session")
        owner = sender[1:].replace(".", "_")
        status, result = 0, {}
        if method == "CreateSession":
            options = args[0]
            session = f"{ROOT}/session/{owner}/{options['session_handle_token']}"
            self.sessions[session] = state = {"owner": sender, "interface": iface}
            result["session_handle"] = V("s", session)
        else:
            session = args[0]
            state = self.sessions[session]
            assert state["owner"] == sender
            if method == "OpenPipeWireRemote":
                assert state.get("granted") and not state.get("opened")
                state["opened"] = True
                self.fds += 1
                with socket.socket(socket.AF_UNIX) as sock:
                    sock.connect(str(self.runtime / "pipewire-0"))
                    descriptors = Gio.UnixFDList.new()
                    handle = descriptors.append(sock.fileno())
                    reply.return_value_with_unix_fd_list(V("(h)", (handle,)), descriptors)
                return
            if method.startswith("Notify"):
                assert state["interface"] == REMOTE and state.get("opened") and self.events
                assert (method, args[2:]) == self.events.pop(0), (method, args[2:])
                reply.return_value(None)
                if not self.events:
                    bus.emit_signal(sender, session, SESSION, "Closed", V("(a{sv})", ({},)))
                return
            options = args[-1]
            if method == "SelectDevices":
                assert state["interface"] == REMOTE and options["types"] == 3
                state["control"] = True
            elif method == "SelectSources":
                assert options["types"] == 1 and not options["multiple"] and options["cursor_mode"] == 2
                state["selected"] = True
            else:
                assert method == "Start" and state["selected"] and state["interface"] == iface
                assert (iface == REMOTE) == bool(state.get("control"))
                self.starts += 1
                status = 1 if self.starts == 1 else 0
                state["granted"] = self.starts > 2
                if iface == REMOTE:
                    result["devices"] = V("u", 2 if self.starts == 2 else 3)
                props = {"size": V("(ii)", (640, 360))}
                if self.starts == 4:
                    props["pipewire-serial"] = V("t", self.serial)
                result["streams"] = V("a(ua{sv})", [(self.node, props)])
        assert not {"persist_mode", "restore_token"}.intersection(options)
        request = f"{ROOT}/request/{owner}/{options['handle_token']}"
        # Exercise the subscription race: respond before returning the request path.
        bus.emit_signal(sender, request, REQUEST, "Response", V("(ua{sv})", (status, result)))
        reply.return_value(V("(o)", (request,)))


@contextlib.contextmanager
def process(*command, **options):
    child = subprocess.Popen(command, **options)
    try:
        yield child
    finally:
        if child.poll() is None:
            child.terminate()
            try:
                child.wait(3)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait()


def video_node(producer):
    for _ in range(60):
        if producer.poll() is not None:
            raise RuntimeError("Video producer exited")
        info = subprocess.check_output(["pw-dump"], timeout=4)
        for obj in json.loads(info):
            props = obj.get("info", {}).get("props", {})
            if obj["type"] == "PipeWire:Interface:Node" and props.get("node.name") == "relaydo-test-source":
                return obj["id"], int(props["object.serial"])
        time.sleep(0.1)
    raise RuntimeError("No synthetic PipeWire source")


def test(runtime):
    with contextlib.ExitStack() as stack:
        stack.enter_context(process("pipewire"))
        for _ in range(60):
            if (runtime / "pipewire-0").exists():
                break
            time.sleep(0.1)
        stack.enter_context(process("wireplumber"))
        producer = stack.enter_context(process(
            "gst-launch-1.0", "-q", "videotestsrc", "is-live=true", "pattern=red", "!",
            "video/x-raw,format=BGRA,width=1280,height=720,framerate=15/1", "!",
            "pipewiresink", "mode=provide", "stream-properties=props,node.name=relaydo-test-source,media.class=Video/Source"))
        portal = Portal(runtime, *video_node(producer))
        # The client cannot connect by a default path. It must use the descriptor sent above.
        client = stack.enter_context(process("dotnet", sys.argv[1],
            env={**os.environ, "PIPEWIRE_REMOTE": "unavailable", "RELAYDO_PRIVATE_PORTAL": "1"}))
        loop = GLib.MainLoop()
        deadline = time.monotonic() + 40

        def check():
            if portal.failure or client.poll() is not None or time.monotonic() > deadline:
                loop.quit()
                return False
            return True

        GLib.timeout_add(100, check)
        loop.run()
        assert not portal.failure, portal.failure
        assert client.poll() == 0, f"Client failed or timed out ({client.poll()})"
        assert portal.starts == 4 and portal.fds == 2 and not portal.events


def test_app(runtime, executable):
    if not os.environ.get("DISPLAY"):
        raise RuntimeError("--app requires Xvfb")
    portal = Portal(runtime, None, None)
    env = {**os.environ, "XDG_SESSION_TYPE": "wayland", "PIPEWIRE_REMOTE": "unavailable",
           "XDG_CONFIG_HOME": str(runtime / "config"), "XDG_DATA_HOME": str(runtime / "data"),
           "XDG_CACHE_HOME": str(runtime / "cache")}
    env.pop("WAYLAND_DISPLAY", None)
    expected = "Remote Desktop: Wayland; viewer=True; sharing=True; control=True"
    log = runtime / "app.log"
    with log.open("wb") as output, process(executable, "--data-dir", runtime / "profile",
                                          env=env, stdout=output, stderr=subprocess.STDOUT) as client:
        required = {(client.pid, CAST, "AvailableSourceTypes"), (client.pid, REMOTE, "AvailableDeviceTypes")}
        context = GLib.MainContext.default()
        deadline = time.monotonic() + 45
        while client.poll() is None and time.monotonic() < deadline:
            while context.pending():
                context.iteration(False)
            if portal.failure:
                raise AssertionError(portal.failure)
            if required <= portal.probes and expected.encode() in log.read_bytes():
                window = subprocess.run(["xwininfo", "-name", "Relaydo"], env={**env, "LC_ALL": "C"},
                                        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=3)
                if window.returncode == 0 and b"Map State: IsViewable" in window.stdout and client.poll() is None:
                    print(f"Published Relaydo window visible. {expected}")
                    return
            time.sleep(0.05)
        # Startup logs contain identifiers. Only report whitelisted status fields.
        status = re.search(r"Remote Desktop: (?:Wayland|X11); viewer=(?:True|False); "
                           r"sharing=(?:True|False); control=(?:True|False)", log.read_text(errors="replace"))
        missing = sorted(key for _, _, key in required - portal.probes)
        raise AssertionError(f"Relaydo exited ({client.poll()}) or window timed out. Missing probes: {missing}. "
                             f"{status.group() if status else 'Remote Desktop status missing'}")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="relaydo-wayland-") as directory:
        os.environ.update(XDG_RUNTIME_DIR=directory, PIPEWIRE_RUNTIME_DIR=directory, HOME=directory)
        if len(sys.argv) == 3 and sys.argv[1] == "--app":
            test_app(Path(directory), Path(sys.argv[2]).resolve(strict=True))
        elif len(sys.argv) == 2 and sys.argv[1] != "--app":
            test(Path(directory))
        else:
            sys.exit("Usage: portal.py <test.dll> | --app <Relaydo>")
