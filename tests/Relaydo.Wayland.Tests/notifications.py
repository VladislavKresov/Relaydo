"""Isolated freedesktop notification service for the Linux adapter test."""
import os
import subprocess
import sys
import time
import traceback

from gi.repository import Gio, GLib
from portal import interface, process, V

SERVICE = "org.freedesktop.Notifications"
PATH = "/org/freedesktop/Notifications"
BUS = "org.freedesktop.DBus"


def test(dll):
    bus = Gio.bus_get_sync(Gio.BusType.SESSION)
    name = bus.call_sync(BUS, "/org/freedesktop/DBus", BUS, "RequestName", V("(su)", (SERVICE, 4)),
                         None, Gio.DBusCallFlags.NONE, 2000, None)
    assert name.unpack() == (1,), "Private test bus is required"
    methods = {"Notify": (["s", "u", "s", "s", "s", "as", "a{sv}", "i"], "u"),
               "CloseNotification": (["u"], "")}
    events = ["Notify", "CloseNotification", "Notify", "CloseNotification"]
    failures = []

    def acknowledge(event):
        client.stdin.write(event + "\n")
        client.stdin.flush()

    def handle(conn, sender, path, iface, method, params, reply):
        try:
            assert method == events.pop(0)
            message = len(events) >= 2
            number = 42 if message else 73
            if method == "Notify":
                app, replace, icon, title, body, actions, hints, timeout = params.unpack()
                assert (app, replace, icon) == ("Relaydo", 0, "Relaydo")
                assert actions == ["default", "Open"] and hints["desktop-entry"] == "Relaydo"
                expected = ("Message", "&lt;PC &amp; phone&gt;", 12000) if message else ("Access", "Laptop", 45000)
                assert (title, body, timeout) == expected
                reply.return_value(V("(u)", (number,)))
                if message:
                    def activate():
                        conn.emit_signal(None, PATH, SERVICE, "ActionInvoked", V("(us)", (number, "default")))
                        return False
                    GLib.timeout_add(200, activate)
                else:
                    acknowledge("request-shown")
            else:
                assert params.unpack() == (number,)
                reply.return_value(None)
                acknowledge("message-closed" if message else "request-closed")
        except Exception:
            failures.append(traceback.format_exc())

    bus.register_object(PATH, interface(SERVICE, methods, {}), handle, None, None)
    with process("dotnet", dll, "--notifications", stdin=subprocess.PIPE, text=True,
                 env={**os.environ, "RELAYDO_PRIVATE_NOTIFICATIONS": "1"}) as client:
        deadline = time.monotonic() + 20
        context = GLib.MainContext.default()
        while not failures and client.poll() is None and time.monotonic() < deadline:
            while context.pending():
                context.iteration(False)
            time.sleep(0.01)
        assert not failures, failures
        assert client.poll() == 0 and not events, f"Exit {client.poll()}, pending notifications: {events}"


if __name__ == "__main__":
    test(sys.argv[1])
