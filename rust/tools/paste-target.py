"""A GTK text window that saves its text to a file on every change: the paste target for picker-test.sh."""
import sys, gi
gi.require_version('Gtk', '3.0')
from gi.repository import Gtk
out = sys.argv[1]
win = Gtk.Window(title='Editor')
win.set_default_size(500, 250)
win.move(50, 450)
view = Gtk.TextView()
buf = view.get_buffer()
def changed(b):
    with open(out, 'w') as f:
        f.write(b.get_text(b.get_start_iter(), b.get_end_iter(), True))
buf.connect('changed', changed)
win.add(view)
win.connect('destroy', Gtk.main_quit)
win.show_all()
Gtk.main()
