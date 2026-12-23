#!/bin/bash
# What the app does through the desktop's portals on Wayland, against tools/fake-portal.py.
# The clipboard session: the portal announces a copy, the app reads it into the history through
# desktop/portal.py, the quick picker's shortcut and key 1 pick it, and the paste must go out as
# portal keys (Ctrl+V). A screenshot: its shortcut, an area dragged on the overlay, an editor
# window with that area, saved from there. The portal sends the shortcuts, as Wayland does not
# let an app see the keys. Runs on Xvfb with XDG_SESSION_TYPE=wayland, as the portals are all the
# app uses of Wayland here; a real GNOME has its own rules on top (see app/src/wayland.rs).
# Run from rust/ after building the app (debug). Needs Xvfb, openbox, xdotool, xclip and
# python3 with GTK 3 (PYTHON overrides the interpreter, for the tools and portal.py alike).
set -euo pipefail
python=${PYTHON:-/usr/bin/python3}
work=$(mktemp -d)
display=:$((80 + RANDOM % 9))
trap 'kill $(jobs -p) 2>/dev/null || true' EXIT
export DISPLAY=$display HOME=$work XDG_CONFIG_HOME=$work/.config
Xvfb "$display" -screen 0 1280x800x24 >/dev/null 2>&1 &
sleep 1
openbox >/dev/null 2>&1 &
mkdir -p "$XDG_CONFIG_HOME/Haakony Toolbox"
echo '{"history": true, "shortcuts": true, "enabled": {"clipboard": true, "screenshot": true}, "background": true}' \
  > "$XDG_CONFIG_HOME/Haakony Toolbox/settings.json"
"$python" tools/paste-target.py "$work/pasted.txt" &
editor=$!
dbus-run-session -- bash -c "
  '$python' tools/fake-portal.py '$work/portal.json' & echo \$! > '$work/portal.pid'
  sleep 1
  XDG_SESSION_TYPE=wayland TOOLBOX_TEST_PORTAL=1 TOOLBOX_PORTAL_PYTHON='$python' exec ./target/debug/haakony-toolbox --login
" > "$work/app.log" 2>&1 &
sleep 7
# The app must let paste through on Wayland once the portal gave it a keyboard.
timeout 10 xdotool search --sync --onlyvisible --pid "$editor" | head -1 | xargs xdotool windowactivate --sync
sleep 0.5
kill -USR1 "$(cat "$work/portal.pid")"
sleep 2
xdotool key 1
for _ in $(seq 1 20); do [ -s "$work/portal.json" ] && break; sleep 0.25; done
copied=$(xclip -o -selection clipboard 2>/dev/null || true)
result=$(cat "$work/portal.json" 2>/dev/null || true)
if [ "$copied" != 'Kundenummer 4471 fra portalen' ] || ! grep -q '\[\[65507, 1\], \[118, 1\], \[118, 0\], \[65507, 0\]' <<<"$result"; then
  echo "portal test failed: copied [$copied], portal saw [$result]"
  tail -20 "$work/app.log"
  exit 1
fi
echo "portal test passed: $result"

fail() { echo "screenshot test failed: $1"; tail -20 "$work/app.log"; exit 1; }
# Tried again, as the search stops at a window that closes under it.
window() {
  for _ in $(seq 1 40); do
    found=$(xdotool search --onlyvisible --name "$1" 2>/dev/null | head -1) || true
    [ -n "$found" ] && { echo "$found"; return; }
    sleep 0.25
  done
}
kill -USR2 "$(cat "$work/portal.pid")"
[ -n "$(window '^Screen capture$')" ] || fail "no overlay"
sleep 1
xdotool mousemove 300 200 mousedown 1 mousemove 400 300 mousemove 500 350 mouseup 1
editor=$(window '^Screenshot - Haakony Toolbox$')
[ -n "$editor" ] || fail "no editor window"
[ -z "$(xdotool search --onlyvisible --name '^Screen capture$' 2>/dev/null || true)" ] || fail "the overlay is still there"
sleep 1
xdotool windowactivate --sync "$editor" key ctrl+s
for _ in $(seq 1 20); do saved=$(find "$work/Documents" -name 'Screenshot*.png' 2>/dev/null || true); [ -n "$saved" ] && break; sleep 0.25; done
[ -n "$saved" ] || fail "not saved"
size=$("$python" -c 'import struct, sys; print(*struct.unpack(">II", open(sys.argv[1], "rb").read(24)[16:]))' "$saved")
[ "$size" = "200 150" ] || fail "the picture is $size"
[ ! -e "$work/portal.json.png" ] || fail "the desktop's own picture was left behind"
echo "screenshot test passed: $size"
