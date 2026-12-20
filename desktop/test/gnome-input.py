"""Pointer and keys for a headless GNOME test session through Mutter's RemoteDesktop API.
Reads lines from stdin: 'to X Y', 'down', 'up', 'right', 'drag DX DY', 'key KEYSYM...' (held together) or 'shot FILE'."""
import sys
import time

from gi.repository import Gio, GLib

bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
RD = 'org.gnome.Mutter.RemoteDesktop'
V = GLib.Variant


def call(path, iface, method, args=None):
    return bus.call_sync(RD if iface.startswith(RD) else 'org.gnome.Shell.Screenshot', path, iface, method, args,
                         None, Gio.DBusCallFlags.NONE, 10000, None)


session = call('/org/gnome/Mutter/RemoteDesktop', RD, 'CreateSession').unpack()[0]
call(session, RD + '.Session', 'Start')
# Shell.Screenshot only answers a few desktop services, so take one of their names in this private session.
bus.call_sync('org.freedesktop.DBus', '/org/freedesktop/DBus', 'org.freedesktop.DBus', 'RequestName',
              V('(su)', ('org.gnome.SettingsDaemon.MediaKeys', 4)), None, Gio.DBusCallFlags.NONE, 5000, None)


def send(method, signature, *args):
    call(session, RD + '.Session', method, V(signature, args))
    time.sleep(0.06)


def move(dx, dy):
    # Mutter keeps the pointer on its monitor when one motion would leave the desktop, so go in short steps.
    steps = int(max(abs(dx), abs(dy)) // 100) + 1
    for _ in range(steps):
        call(session, RD + '.Session', 'NotifyPointerMotionRelative', V('(dd)', (dx / steps, dy / steps)))
    time.sleep(0.06)


for line in sys.stdin:
    word, *args = line.split()
    if word == 'to':
        for dx, dy in ((-5000, 0), (0, -5000), (float(args[0]), 0), (0, float(args[1]))):
            move(dx, dy)
    elif word in ('down', 'up'):
        send('NotifyPointerButton', '(ib)', 272, word == 'down')
    elif word == 'right':
        send('NotifyPointerButton', '(ib)', 273, True)
        send('NotifyPointerButton', '(ib)', 273, False)
    elif word == 'drag':
        move(float(args[0]), float(args[1]))
    elif word == 'key':
        syms = [int(arg, 0) for arg in args]
        for sym in syms:
            send('NotifyKeyboardKeysym', '(ub)', sym, True)
        for sym in reversed(syms):
            send('NotifyKeyboardKeysym', '(ub)', sym, False)
    elif word == 'shot':
        call('/org/gnome/Shell/Screenshot', 'org.gnome.Shell.Screenshot', 'Screenshot', V('(bbs)', (False, False, args[0])))
    print('done', flush=True)
