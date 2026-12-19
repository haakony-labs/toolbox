"""Run under dbus-run-session. No real portal, clipboard, keys or desktop involved."""
import base64
import json
import os
import subprocess
import sys

from gi.repository import Gio, GLib

V = GLib.Variant
BUS = 'org.freedesktop.portal.Desktop'
ROOT = '/org/freedesktop/portal/desktop'
REMOTE = 'org.freedesktop.portal.RemoteDesktop'
CLIP = 'org.freedesktop.portal.Clipboard'
SESSION = ROOT + '/session/test'
bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
assert bus.call_sync('org.freedesktop.DBus', '/org/freedesktop/DBus', 'org.freedesktop.DBus', 'RequestName',
                     V('(su)', (BUS, 4)), None, Gio.DBusCallFlags.NONE, 2000, None).unpack()[0] == 1
methods = []
keys = []
loop = GLib.MainLoop()
passed = False


def method(_bus, sender, _path, _iface, name, params, reply):
    global passed
    args = params.unpack()
    methods.append(name)
    if name == 'RequestClipboard':
        assert args[0] == SESSION
        reply.return_value(None)
    elif name == 'SelectionRead':
        assert args == (SESSION, 'text/plain')
        read, write = os.pipe()
        os.write(write, b'Only a test')
        os.close(write)
        files = Gio.UnixFDList.new()
        index = files.append(read)
        os.close(read)
        reply.return_value_with_unix_fd_list(V('(h)', (index,)), files)
    elif name == 'NotifyKeyboardKeysym':
        keys.append(args[-2:])
        reply.return_value(None)
        if len(keys) == 6:
            assert keys == [(65507,1),(118,1),(118,0),(65507,0),(65361,1),(65361,0)]
            passed = True
            loop.quit()
    else:
        if name == 'SelectDevices':
            assert args[1]['types'] == 1
        token = args[-1]['handle_token']
        path = ROOT + '/request/' + sender[1:].replace('.','_') + '/' + token
        reply.return_value(V('(o)', (path,)))
        response = {'CreateSession': {'session_handle': V('s', SESSION)}, 'SelectDevices': {},
                    'Start': {'devices': V('u', 1), 'clipboard_enabled': V('b', True)}}[name]
        bus.emit_signal(sender, path, 'org.freedesktop.portal.Request', 'Response', V('(ua{sv})', (0,response)))
        if name == 'Start':
            bus.emit_signal(sender, ROOT, CLIP, 'SelectionOwnerChanged',
                            V('(oa{sv})', (SESSION, {'mime_types': V('as',['text/plain'])})))


for iface in (REMOTE, CLIP):
    with open('/usr/share/dbus-1/interfaces/' + iface + '.xml') as f:
        interface = Gio.DBusNodeInfo.new_for_xml(f.read()).interfaces[0]
    bus.register_object(ROOT, interface, method, None, None)


def message(_fd, _condition):
    line = os.read(child.stdout.fileno(), 16384)
    if not line:
        loop.quit()
        return False
    for entry in line.splitlines():
        data = json.loads(entry)
        if data.get('ready'):
            assert data['keyboard']
            continue
        if 'content' in data:
            assert base64.b64decode(data['content']) == b'Only a test'
            request = {'paste': 1}
        else:
            request = {'sequence': data['sequence'], 'mime': data['types'][0]}
        child.stdin.write((json.dumps(request) + '\n').encode())
        child.stdin.flush()
    return True


child = subprocess.Popen([sys.executable, '-I', '-u', 'portal.py'], stdout=subprocess.PIPE, stdin=subprocess.PIPE)
GLib.io_add_watch(child.stdout.fileno(), GLib.PRIORITY_DEFAULT, GLib.IO_IN | GLib.IO_HUP, message)
GLib.timeout_add_seconds(7, loop.quit)
try:
    loop.run()
    assert methods[:5] == ['CreateSession','SelectDevices','RequestClipboard','Start','SelectionRead'], methods
    assert passed, keys
    print('Portal session, MIME negotiation, FD read and simulated paste with cursor passed')
finally:
    child.stdin.close()
    child.wait(timeout=3)
