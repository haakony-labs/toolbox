"""A stand-in for the XDG portals Toolbox uses on Wayland, for tools/portal-test.sh.

Owns org.freedesktop.portal.Desktop on the session bus. RemoteDesktop and Clipboard: grants a
clipboard and keyboard session, announces one text copy and records the keys a paste sends.
Writes the method names and keys it saw to the file given as the first argument when the paste
arrives. GlobalShortcuts: grants what is asked for; SIGUSR1 presses the quick picker's shortcut
and SIGUSR2 the screenshot's. Screenshot: a picture of one 1280x800 screen, already permitted.
Based on desktop/test/portal.py.
"""
import json
import os
import signal
import sys

import gi

gi.require_version('GdkPixbuf', '2.0')
from gi.repository import GdkPixbuf, Gio, GLib

V = GLib.Variant
BUS = 'org.freedesktop.portal.Desktop'
ROOT = '/org/freedesktop/portal/desktop'
REMOTE = 'org.freedesktop.portal.RemoteDesktop'
CLIP = 'org.freedesktop.portal.Clipboard'
KEYS = 'org.freedesktop.portal.GlobalShortcuts'
SHOT = 'org.freedesktop.portal.Screenshot'
STORE = 'org.freedesktop.impl.portal.PermissionStore'
SESSION = ROOT + '/session/test'
XML = f'''<node>
<interface name="{REMOTE}">
  <method name="CreateSession"><arg type="a{{sv}}" direction="in"/><arg type="o" direction="out"/></method>
  <method name="SelectDevices"><arg type="o" direction="in"/><arg type="a{{sv}}" direction="in"/><arg type="o" direction="out"/></method>
  <method name="Start"><arg type="o" direction="in"/><arg type="s" direction="in"/><arg type="a{{sv}}" direction="in"/><arg type="o" direction="out"/></method>
  <method name="NotifyKeyboardKeysym"><arg type="o" direction="in"/><arg type="a{{sv}}" direction="in"/><arg type="i" direction="in"/><arg type="u" direction="in"/></method>
</interface>
<interface name="{CLIP}">
  <method name="RequestClipboard"><arg type="o" direction="in"/><arg type="a{{sv}}" direction="in"/></method>
  <method name="SelectionRead"><arg type="o" direction="in"/><arg type="s" direction="in"/><arg type="h" direction="out"/></method>
  <signal name="SelectionOwnerChanged"><arg type="o"/><arg type="a{{sv}}"/></signal>
</interface>
<interface name="{KEYS}">
  <method name="CreateSession"><arg type="a{{sv}}" direction="in"/><arg type="o" direction="out"/></method>
  <method name="BindShortcuts"><arg type="o" direction="in"/><arg type="a(sa{{sv}})" direction="in"/><arg type="s" direction="in"/><arg type="a{{sv}}" direction="in"/><arg type="o" direction="out"/></method>
  <signal name="Activated"><arg type="o"/><arg type="s"/><arg type="t"/><arg type="a{{sv}}"/></signal>
</interface>
<interface name="{SHOT}">
  <method name="Screenshot"><arg type="s" direction="in"/><arg type="a{{sv}}" direction="in"/><arg type="o" direction="out"/></method>
</interface>
</node>'''
STORE_XML = f'''<node><interface name="{STORE}">
  <method name="Lookup"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="a{{sas}}" direction="out"/><arg type="v" direction="out"/></method>
</interface></node>'''

out = sys.argv[1]
bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
for owned in BUS, STORE:
    assert bus.call_sync('org.freedesktop.DBus', '/org/freedesktop/DBus', 'org.freedesktop.DBus', 'RequestName',
                         V('(su)', (owned, 4)), None, Gio.DBusCallFlags.NONE, 2000, None).unpack()[0] == 1
methods, keys = [], []
shortcuts = {}  # id: the app that bound it
loop = GLib.MainLoop()


def picture():
    file = out + '.png'
    pixels = GdkPixbuf.Pixbuf.new(GdkPixbuf.Colorspace.RGB, False, 8, 1280, 800)
    pixels.fill(0xff4d4dff)
    pixels.savev(file, 'png', [], [])
    return GLib.filename_to_uri(file)


def press(action):
    name = next(n for n in shortcuts if n.startswith(action + '-'))
    bus.emit_signal(shortcuts[name], ROOT, KEYS, 'Activated', V('(osta{sv})', (SESSION, name, 0, {})))
    return True


def method(_bus, sender, _path, iface, name, params, reply):
    args = params.unpack()
    if iface == STORE:
        yes = ['yes']
        return reply.return_value(V('(a{sas}v)', ({'': yes, 'Haakony Toolbox': yes}, V('s', ''))))
    if iface in (KEYS, SHOT):
        path = ROOT + '/request/' + sender[1:].replace('.', '_') + '/' + args[-1]['handle_token']
        reply.return_value(V('(o)', (path,)))
        if name == 'CreateSession':
            response = {'session_handle': V('s', SESSION)}
        elif name == 'Screenshot':
            response = {'uri': V('s', picture())}
        else:
            shortcuts.update({key: sender for key, _ in args[1]})
            granted = [(key, {'trigger_description': V('s', 'Press ' + options['preferred_trigger'])}) for key, options in args[1]]
            response = {'shortcuts': V('a(sa{sv})', granted)}
        return bus.emit_signal(sender, path, 'org.freedesktop.portal.Request', 'Response', V('(ua{sv})', (0, response)))
    methods.append(name)
    if name == 'RequestClipboard':
        reply.return_value(None)
    elif name == 'SelectionRead':
        read, write = os.pipe()
        os.write(write, 'Kundenummer 4471 fra portalen'.encode())
        os.close(write)
        files = Gio.UnixFDList.new()
        index = files.append(read)
        os.close(read)
        reply.return_value_with_unix_fd_list(V('(h)', (index,)), files)
    elif name == 'NotifyKeyboardKeysym':
        keys.append(list(args[-2:]))
        reply.return_value(None)
        if len(keys) >= 4 and keys[-1] == [65507, 0] or len(keys) >= 6:
            GLib.timeout_add(300, finish)
    else:
        token = args[-1]['handle_token']
        path = ROOT + '/request/' + sender[1:].replace('.', '_') + '/' + token
        reply.return_value(V('(o)', (path,)))
        response = {'CreateSession': {'session_handle': V('s', SESSION)}, 'SelectDevices': {},
                    'Start': {'devices': V('u', 1), 'clipboard_enabled': V('b', True)}}[name]
        bus.emit_signal(sender, path, 'org.freedesktop.portal.Request', 'Response', V('(ua{sv})', (0, response)))
        if name == 'Start':
            bus.emit_signal(sender, ROOT, CLIP, 'SelectionOwnerChanged',
                            V('(oa{sv})', (SESSION, {'mime_types': V('as', ['text/plain;charset=utf-8', 'UTF8_STRING'])})))


def finish():
    with open(out, 'w') as f:
        json.dump({'methods': methods, 'keys': keys}, f)
    return False


for interface in Gio.DBusNodeInfo.new_for_xml(XML).interfaces:
    bus.register_object(ROOT, interface, method, None, None)
bus.register_object('/org/freedesktop/impl/portal/PermissionStore', Gio.DBusNodeInfo.new_for_xml(STORE_XML).interfaces[0], method, None, None)
GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGUSR1, press, 'clipboard')
GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGUSR2, press, 'screenshot')
print('fake portal ready', flush=True)
loop.run()
