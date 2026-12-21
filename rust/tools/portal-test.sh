#!/bin/bash
# The Wayland clipboard session against tools/fake-portal.py: the portal announces a copy, the
# app reads it into the history through desktop/portal.py, Ctrl+Alt+V and key 1 pick it, and the
# paste must go out as portal keys (Ctrl+V). Runs on Xvfb with XDG_SESSION_TYPE=wayland, as the
# portal is all the app uses of Wayland here.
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
echo '{"history": true, "shortcuts": true, "enabled": {"clipboard": true}, "background": true}' \
  > "$XDG_CONFIG_HOME/Haakony Toolbox/settings.json"
"$python" tools/paste-target.py "$work/pasted.txt" &
editor=$!
dbus-run-session -- bash -c "
  '$python' tools/fake-portal.py '$work/portal.json' &
  sleep 1
  XDG_SESSION_TYPE=wayland TOOLBOX_TEST_PORTAL=1 TOOLBOX_PORTAL_PYTHON='$python' exec ./target/debug/haakony-toolbox --login
" > "$work/app.log" 2>&1 &
sleep 7
# The app must let paste through on Wayland once the portal gave it a keyboard.
timeout 10 xdotool search --sync --onlyvisible --pid "$editor" | head -1 | xargs xdotool windowactivate --sync
sleep 0.5
xdotool key ctrl+alt+v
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
