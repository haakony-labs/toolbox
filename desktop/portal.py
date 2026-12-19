"""Opt-in XDG clipboard session. Never request video, pointer or persistent access."""
import base64
import json
import os
import secrets
import select
import sys
import time

from gi.repository import Gio, GLib

BUS = 'org.freedesktop.portal.Desktop'
ROOT = '/org/freedesktop/portal/desktop'
REMOTE = 'org.freedesktop.portal.RemoteDesktop'
CLIP = 'org.freedesktop.portal.Clipboard'
LIMIT = 16 * 1024 * 1024
V = GLib.Variant


def emit(**message):
    print(json.dumps(message), flush=True)


def read_selection(fd):
    data = bytearray()
    deadline = time.monotonic() + 2
    with os.fdopen(fd, 'rb', buffering=0) as pipe:
        while len(data) <= LIMIT:
            wait = deadline - time.monotonic()
            if wait <= 0 or not select.select([pipe], [], [], wait)[0]:
                break
            chunk = pipe.read(65536)
            if not chunk:
                return data
            data.extend(chunk)


class Session:
    def __init__(self):
        self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        self.loop = GLib.MainLoop()
        self.handle = None
        self.sequence = 0
        self.types = []
        self.paste = False

    def call(self, iface, method, signature, *args):
        return self.bus.call_sync(BUS, ROOT, iface, method, V(signature, args),
                                  None, Gio.DBusCallFlags.NONE, 10000, None).unpack()

    def request(self, method, signature, *args, **options):
        token = 'toolbox' + secrets.token_hex(12)
        sender = self.bus.get_unique_name()[1:].replace('.', '_')
        path = ROOT + '/request/' + sender + '/' + token
        result = []
        def response(_bus, _name, _path, _iface, _member, payload):
            result.extend(payload.unpack())
            self.loop.quit()
        sub = self.bus.signal_subscribe(BUS, 'org.freedesktop.portal.Request', 'Response', path,
                                        None, Gio.DBusSignalFlags.NONE, response)
        options['handle_token'] = V('s', token)
        try:
            self.call(REMOTE, method, signature, *args, options)
            self.loop.run()
        finally:
            self.bus.signal_unsubscribe(sub)
        if not result or result[0]:
            raise RuntimeError('Permission declined')
        return result[1]

    def changed(self, _bus, _name, _path, _iface, _member, payload):
        handle, options = payload.unpack()
        if handle != self.handle:
            return
        self.sequence += 1
        self.types = options.get('mime_types', [])
        emit(sequence=self.sequence, types=self.types)

    def read(self, mime):
        result, files = self.bus.call_with_unix_fd_list_sync(
            BUS, ROOT, CLIP, 'SelectionRead', V('(os)', (self.handle, mime)), GLib.VariantType.new('(h)'),
            Gio.DBusCallFlags.NONE, 2000, None, None)
        data = read_selection(files.get(result.unpack()[0]))
        if data:
            emit(sequence=self.sequence, mime=mime, content=base64.b64encode(data).decode('ascii'))

    def send_paste(self, back):
        def key(symbol, down):
            self.call(REMOTE, 'NotifyKeyboardKeysym', '(oa{sv}iu)', self.handle, {}, symbol, down)
        key(0xffe3, 1)  # Control_L
        try:
            key(ord('v'), 1)
            key(ord('v'), 0)
        finally:
            key(0xffe3, 0)
        for _ in range(min(500, max(0, int(back)))):
            key(0xff51, 1)  # Left
            key(0xff51, 0)

    def command(self, _stream, _condition):
        line = sys.stdin.readline()
        if not line:
            self.loop.quit()
            return False
        msg = json.loads(line)
        try:
            if 'paste' in msg and self.paste:
                self.send_paste(msg['paste'])
            elif msg.get('sequence') == self.sequence and msg.get('mime') in self.types:
                self.read(msg['mime'])
        except (OSError, GLib.Error):
            if 'paste' in msg:
                emit(pasteFailed=True)
        return True

    def run(self):
        GLib.io_add_watch(sys.stdin, GLib.PRIORITY_DEFAULT, GLib.IO_IN | GLib.IO_HUP, self.command)
        self.handle = self.request('CreateSession', '(a{sv})', session_handle_token=V('s', 'tb' + secrets.token_hex(12)))['session_handle']
        self.bus.signal_subscribe(BUS, 'org.freedesktop.portal.Session', 'Closed', self.handle, None,
                                  Gio.DBusSignalFlags.NONE, lambda *_: self.loop.quit())
        self.bus.signal_subscribe(BUS, CLIP, 'SelectionOwnerChanged', ROOT, None,
                                  Gio.DBusSignalFlags.NONE, self.changed)
        self.request('SelectDevices', '(oa{sv})', self.handle, types=V('u', 1))
        self.call(CLIP, 'RequestClipboard', '(oa{sv})', self.handle, {})
        grants = self.request('Start', '(osa{sv})', self.handle, '')
        if not grants.get('clipboard_enabled'):
            raise RuntimeError('Clipboard permission required')
        self.paste = bool(grants.get('devices', 0) & 1)
        emit(ready=True, keyboard=self.paste)
        self.loop.run()


if __name__ == '__main__':
    try:
        Session().run()
    except (RuntimeError, GLib.Error, BrokenPipeError):
        sys.exit(1)
