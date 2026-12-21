"""A stand-in for the XDG RemoteDesktop and Clipboard portals, for tools/portal-test.sh.

Owns org.freedesktop.portal.Desktop on the session bus, grants a clipboard and keyboard
session, announces one text copy and records the keys a paste sends. Writes the method names
and keys it saw to the file given as the first argument when the paste arrives.
Based on desktop/test/portal.py.
"""
import json
import os
import sys

from gi.repository import Gio, GLib

V = GLib.Variant
BUS = 'org.freedesktop.portal.Desktop'
ROOT = '/org/freedesktop/portal/desktop'
REMOTE = 'org.freedesktop.portal.RemoteDesktop'
CLIP = 'org.freedesktop.portal.Clipboard'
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
</node>'''

out = sys.argv[1]
bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
assert bus.call_sync('org.freedesktop.DBus', '/org/freedesktop/DBus', 'org.freedesktop.DBus', 'RequestName',
                     V('(su)', (BUS, 4)), None, Gio.DBusCallFlags.NONE, 2000, None).unpack()[0] == 1
methods, keys = [], []
loop = GLib.MainLoop()


def method(_bus, sender, _path, _iface, name, params, reply):
    args = params.unpack()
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
print('fake portal ready', flush=True)
loop.run()
