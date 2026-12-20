"""The overlay for snip.py: one fullscreen window per monitor over the frozen desktop, like CaptureOverlay.cs."""
import gi
gi.require_version('Gtk', '4.0')
from gi.repository import Gdk, GLib, Graphene, Gsk, Gtk, Pango

HELP = 'Drag to select  ·  Click: whole screen  ·  Esc or right-click: cancel'
DRAG = 4
LOUPE, ZOOM = 17, 8  # pixels shown in the magnifier (odd, so there is a centre pixel) and their size


# Keep each struct referenced: init() hands back a view of it, which dangles once a temporary is freed.
def rect(x, y, w, h):
    value = Graphene.Rect()
    value.init(x, y, w, h)
    return value


def rounded(box, radius):
    value = Gsk.RoundedRect()
    value.init_from_rect(box, radius)
    return value


def color(spec):
    value = Gdk.RGBA()
    value.parse(spec)
    return value


def outline(snap, box, width, paint):
    snap.append_border(rounded(box, 0), [width] * 4, [paint] * 4)


class Canvas(Gtk.Widget):
    """One monitor's part of the frozen desktop."""

    def __init__(self, snip, area):
        super().__init__()
        self.snip, self.area = snip, area
        self.set_cursor_from_name('crosshair')
        self.font = self.get_pango_context().get_font_description().copy()
        self.font.set_absolute_size(13 * Pango.SCALE)
        motion = Gtk.EventControllerMotion()
        motion.connect('motion', lambda _c, x, y: snip.hover(self, x, y))
        motion.connect('leave', lambda _c: snip.leave(self))
        drag = Gtk.GestureDrag(button=1)
        drag.connect('drag-begin', lambda _g, x, y: snip.begin(self, x, y))
        drag.connect('drag-update', lambda _g, dx, dy: snip.update(dx, dy))
        drag.connect('drag-end', lambda _g, dx, dy: snip.end(dx, dy))
        menu = Gtk.GestureClick(button=3)
        menu.connect('pressed', lambda *_: snip.cancel())
        for controller in (motion, drag, menu):
            self.add_controller(controller)

    def text(self, text):
        layout = self.create_pango_layout(text)
        layout.set_font_description(self.font)
        return layout

    def pill(self, snap, layout, box):
        snap.push_rounded_clip(rounded(box, 6))
        snap.append_color(self.snip.badge, box)
        snap.pop()
        w, h = layout.get_pixel_size()
        snap.save()
        point = Graphene.Point()
        point.init(box.get_x() + (box.get_width() - w) / 2, box.get_y() + (box.get_height() - h) / 2)
        snap.translate(point)
        snap.append_layout(layout, self.snip.white)
        snap.restore()

    def do_snapshot(self, snap):
        s, a = self.snip, self.area
        width, height = self.get_width(), self.get_height()
        desktop = rect(s.left - a.x, s.top - a.y, s.width, s.height)
        snap.append_texture(s.texture, desktop)
        snap.append_color(s.shade, rect(0, 0, width, height))
        if s.area:
            x, y, w, h = s.area
            box = rect(x - a.x, y - a.y, w, h)
            snap.push_clip(box)
            snap.append_texture(s.texture, desktop)
            snap.pop()
            outline(snap, box, 2, s.accent)
            label = self.text('{} × {}'.format(*s.pixels(s.area)[2:]))
            lw, lh = label.get_pixel_size()
            top = y - a.y - lh - 14
            self.pill(snap, label, rect(x - a.x, top if top >= 0 else y - a.y + 6, lw + 16, lh + 8))
        hint = self.text(HELP)
        hw, hh = hint.get_pixel_size()
        self.pill(snap, hint, rect((width - hw - 24) / 2, 48, hw + 24, hh + 12))  # below GNOME's top bar
        if s.cursor and s.under is self:
            self.magnifier(snap, s.cursor[0] - a.x, s.cursor[1] - a.y, width, height)

    def magnifier(self, snap, cx, cy, width, height):
        s, size, half = self.snip, LOUPE * ZOOM, LOUPE // 2
        ix, iy = s.pixel(cx + self.area.x, cy + self.area.y)
        label = self.text(f'{ix}, {iy}')
        lh = label.get_pixel_size()[1] + 4
        x, y = cx + 24, cy + 24
        if x + size > width:
            x = cx - 24 - size
        if y + size + lh + 4 > height:
            y = cy - 24 - size - lh - 4
        view = rect(x, y, size, size)
        snap.push_clip(view)
        snap.append_color(s.black, view)
        x0, y0 = max(0, ix - half), max(0, iy - half)
        x1, y1 = min(s.image.get_width(), ix + half + 1), min(s.image.get_height(), iy + half + 1)
        if x1 > x0 and y1 > y0:
            snap.append_scaled_texture(s.part(x0, y0, x1 - x0, y1 - y0), Gsk.ScalingFilter.NEAREST,
                                       rect(x + (x0 - ix + half) * ZOOM, y + (y0 - iy + half) * ZOOM,
                                            (x1 - x0) * ZOOM, (y1 - y0) * ZOOM))
        mid = half * ZOOM
        for bar in (rect(x, y + mid, mid, ZOOM), rect(x + mid + ZOOM, y + mid, mid, ZOOM),
                    rect(x + mid, y, ZOOM, mid), rect(x + mid, y + mid + ZOOM, ZOOM, mid)):
            snap.append_color(s.cross, bar)
        snap.pop()
        outline(snap, view, 1, s.white)
        outline(snap, rect(x + mid, y + mid, ZOOM, ZOOM), 1, s.white)
        self.pill(snap, label, rect(x, y + size + 4, size, lh))


class Snip:
    def __init__(self, app, image, output, emit):
        self.app, self.image, self.output, self.emit = app, image, output, emit
        self.format = Gdk.MemoryFormat.R8G8B8A8 if image.get_has_alpha() else Gdk.MemoryFormat.R8G8B8
        self.texture = self.part(0, 0, image.get_width(), image.get_height())
        self.shade, self.badge = color('rgba(0,0,0,0.43)'), color('rgba(24,24,24,0.84)')
        self.accent, self.cross = color('#0078d7'), color('rgba(0,120,215,0.63)')
        self.white, self.black = color('white'), color('black')
        listed = Gdk.Display.get_default().get_monitors()
        monitors = [listed.get_item(i) for i in range(listed.get_n_items())]
        self.screens = [m.get_geometry() for m in monitors]
        self.left = min(r.x for r in self.screens)
        self.top = min(r.y for r in self.screens)
        self.width = max(r.x + r.width for r in self.screens) - self.left
        self.height = max(r.y + r.height for r in self.screens) - self.top
        self.cursor = self.under = self.start = self.area = None
        self.dragging = self.finished = self.focused = False
        self.views = []
        for monitor, area in zip(monitors, self.screens):
            window = Gtk.Window(application=app, decorated=False, title='Screenshot')
            canvas = Canvas(self, area)
            window.set_child(canvas)
            keys = Gtk.EventControllerKey()
            keys.connect('key-pressed', self.key)
            window.add_controller(keys)
            window.connect('notify::is-active', lambda *_: GLib.timeout_add(150, self.check_focus))
            window.fullscreen_on_monitor(monitor)
            window.present()
            self.views.append(canvas)

    def part(self, x, y, w, h):
        image = self.image if (w, h) == (self.image.get_width(), self.image.get_height()) else \
            self.image.new_subpixbuf(x, y, w, h).copy()
        return Gdk.MemoryTexture.new(w, h, self.format, image.read_pixel_bytes(), image.get_rowstride())

    def pixel(self, x, y):
        sx, sy = self.image.get_width() / self.width, self.image.get_height() / self.height
        return int((x - self.left) * sx), int((y - self.top) * sy)

    def pixels(self, area):
        x, y, w, h = area
        x0, y0 = self.pixel(x, y)
        x1, y1 = self.pixel(x + w, y + h)
        x0, y0 = max(0, x0), max(0, y0)
        x1, y1 = min(self.image.get_width(), x1), min(self.image.get_height(), y1)
        return x0, y0, max(0, x1 - x0), max(0, y1 - y0)

    def redraw(self):
        for view in self.views:
            view.queue_draw()

    def hover(self, view, x, y):
        if self.start is None:
            self.under, self.cursor = view, (view.area.x + x, view.area.y + y)
            self.redraw()

    def leave(self, view):
        if self.under is view and self.start is None:
            self.under = None
            self.redraw()

    def begin(self, view, x, y):
        self.under = view
        self.start = self.cursor = (view.area.x + x, view.area.y + y)
        self.dragging = False

    def update(self, dx, dy):
        if self.start is None:
            return
        x = min(max(self.start[0] + dx, self.left), self.left + self.width)
        y = min(max(self.start[1] + dy, self.top), self.top + self.height)
        self.cursor = (x, y)
        self.under = next((v for v in self.views if v.area.x <= x < v.area.x + v.area.width and
                           v.area.y <= y < v.area.y + v.area.height), self.under)
        self.dragging = self.dragging or abs(dx) > DRAG or abs(dy) > DRAG
        if self.dragging:
            self.area = (min(self.start[0], x), min(self.start[1], y), abs(x - self.start[0]), abs(y - self.start[1]))
        self.redraw()

    def end(self, dx, dy):
        if self.start is None:
            return
        self.update(dx, dy)
        start, self.start = self.start, None
        if not self.dragging:
            return self.finish(self.screen_at(*start))  # a click takes the whole screen
        self.dragging = False
        if all(n >= 2 for n in self.pixels(self.area)[2:]):
            return self.finish(self.area)
        self.area = None
        self.redraw()

    def screen_at(self, x, y):
        screen = next((r for r in self.screens if r.x <= x < r.x + r.width and r.y <= y < r.y + r.height),
                      self.screens[0])
        return (screen.x, screen.y, screen.width, screen.height)

    def key(self, _controller, keyval, _code, _state):
        if keyval == Gdk.KEY_Escape:
            self.cancel()
        elif keyval in (Gdk.KEY_Return, Gdk.KEY_KP_Enter, Gdk.KEY_space):
            self.finish(self.screen_at(*(self.cursor or (self.screens[0].x, self.screens[0].y))))
        else:
            return False
        return True

    def check_focus(self):
        # Switching away (Alt+Tab) gives up rather than leaving the overlay on top, as on Windows.
        if any(v.get_root().is_active() for v in self.views):
            self.focused = True
        elif self.focused:
            self.cancel()
        return False

    def close(self):
        self.finished = True
        for view in self.views:
            view.get_root().set_visible(False)

    def cancel(self):
        if not self.finished:
            self.close()
            self.emit(cancelled=True)
            self.app.quit()

    def finish(self, area):
        x, y, w, h = self.pixels(area)
        if self.finished or w < 1 or h < 1:
            return
        self.close()
        self.image.new_subpixbuf(x, y, w, h).savev(self.output, 'png', [], [])
        self.emit(ok=True, width=w, height=h)
        self.app.quit()
