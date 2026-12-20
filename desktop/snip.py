"""Screenshots as on Windows: freeze every monitor through the Screenshot portal, then let the user pick
an area in snip_overlay.py. Prints one JSON line: ok, cancelled, permission, unavailable or error."""
import json
import os
import secrets
import sys

from gi.repository import Gio, GLib

APP_ID = 'haakony-toolbox'
BUS = 'org.freedesktop.portal.Desktop'
ROOT = '/org/freedesktop/portal/desktop'
STORE = ('org.freedesktop.impl.portal.PermissionStore', '/org/freedesktop/impl/portal/PermissionStore',
         'org.freedesktop.impl.portal.PermissionStore')
V = GLib.Variant


def emit(**message):
    print(json.dumps(message), flush=True)


class Portal:
    def __init__(self):
        # A private connection: GTK's own portal calls on the shared one would make Register too late.
        self.bus = Gio.DBusConnection.new_for_address_sync(
            Gio.dbus_address_get_for_bus_sync(Gio.BusType.SESSION, None),
            Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT | Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION, None, None)
        try:
            # Ask for Toolbox's own permission, not one shared by every unsandboxed app.
            self.call(BUS, ROOT, 'org.freedesktop.host.portal.Registry', 'Register', V('(sa{sv})', (APP_ID, {})))
            self.app = APP_ID
        except GLib.Error:
            self.app = ''  # no installed desktop file, as in the portable build

    def call(self, name, path, iface, method, args):
        return self.bus.call_sync(name, path, iface, method, args, None, Gio.DBusCallFlags.NONE, 10000, None).unpack()

    def permission(self):
        try:
            table = self.call(*STORE, 'Lookup', V('(ss)', ('screenshot', 'screenshot')))[0]
        except GLib.Error:
            return 'unset'
        return {'yes': 'yes', 'no': 'no'}.get((table.get(self.app) or [''])[0], 'unset')

    def forget(self):
        if self.app:
            try:
                self.call(*STORE, 'DeletePermission', V('(sss)', ('screenshot', 'screenshot', self.app)))
            except GLib.Error:
                pass

    def screenshot(self, timeout):
        token = 'toolbox' + secrets.token_hex(8)
        path = ROOT + '/request/' + self.bus.get_unique_name()[1:].replace('.', '_') + '/' + token
        loop, result = GLib.MainLoop(), []

        def response(*args):
            result.extend(args[-1].unpack())
            loop.quit()
        sub = self.bus.signal_subscribe(BUS, 'org.freedesktop.portal.Request', 'Response', path, None,
                                        Gio.DBusSignalFlags.NONE, response)
        timer = GLib.timeout_add_seconds(timeout, loop.quit)
        try:
            self.call(BUS, ROOT, 'org.freedesktop.portal.Screenshot', 'Screenshot',
                      V('(sa{sv})', ('', {'handle_token': V('s', token), 'interactive': V('b', False)})))
            loop.run()
        finally:
            self.bus.signal_unsubscribe(sub)
            if result:
                GLib.source_remove(timer)
        code, results = result or (2, {})
        return Gio.File.new_for_uri(results['uri']).get_path() if code == 0 and 'uri' in results else None


def main(args):
    """snip.py [--grant] OUTPUT.png. --grant asks GNOME for permission while Toolbox is in front."""
    grant = args[0] == '--grant'
    output = args[-1]
    portal = Portal()
    if grant and portal.permission() == 'no':
        portal.forget()
    elif not grant and portal.permission() != 'yes':
        return emit(permission=portal.permission(), app=portal.app)
    path = portal.screenshot(120 if grant else 20)  # the grant waits for the user's answer
    if not path and grant:
        return emit(permission=portal.permission(), app=portal.app)
    if not path:
        return emit(error='The desktop did not return a screenshot.')
    try:
        image = GdkPixbuf.Pixbuf.new_from_file(path)
    finally:
        os.remove(path)  # a new file the portal wrote for this request, usually in ~/Pictures
    if grant:
        return emit(permission=portal.permission(), app=portal.app)
    from snip_overlay import Snip
    app = Gtk.Application(flags=Gio.ApplicationFlags.NON_UNIQUE)
    app.connect('activate', lambda app: setattr(app, 'snip', Snip(app, image, output, emit)))
    app.run([])


if __name__ == '__main__':
    GLib.set_prgname(APP_ID)  # overlay windows belong to Toolbox in the dock and stacking order
    sys.dont_write_bytecode = True
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    try:
        import gi
        for name, version in (('Gtk', '4.0'), ('Gdk', '4.0'), ('Gsk', '4.0'), ('Graphene', '1.0'),
                              ('GdkPixbuf', '2.0'), ('Pango', '1.0')):
            gi.require_version(name, version)
        from gi.repository import GdkPixbuf, Gtk
    except (ImportError, ValueError) as error:
        emit(unavailable=str(error))
        sys.exit(3)
    try:
        main(sys.argv[1:])
    except GLib.Error as error:
        emit(error=error.message)
        sys.exit(1)
