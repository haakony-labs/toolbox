#!/bin/bash
# The quick picker end to end on X11: two copies go into the history, Ctrl+Alt+V over a GTK
# text window opens the picker, key 2 picks the older copy, and it must be pasted there.
# Then Alt+F6 must move to the app's other window, and Alt+Shift+F6 back.
# Run from rust/ after building the app (debug). Needs Xvfb, openbox, xdotool, xprop, xclip and
# python3 with GTK 3 (PYTHON overrides the interpreter).
set -euo pipefail
python=${PYTHON:-python3}
work=$(mktemp -d)
display=:$((90 + RANDOM % 9))
trap 'kill $(jobs -p) 2>/dev/null || true' EXIT
export DISPLAY=$display HOME=$work XDG_CONFIG_HOME=$work/.config
Xvfb "$display" -screen 0 1280x800x24 >/dev/null 2>&1 &
sleep 1
openbox >/dev/null 2>&1 &
mkdir -p "$XDG_CONFIG_HOME/Haakony Toolbox"
echo '{"history": true, "shortcuts": true, "paste": true, "enabled": {"clipboard": true, "nextWindow": true, "previousWindow": true}, "background": true}' \
  > "$XDG_CONFIG_HOME/Haakony Toolbox/settings.json"
dbus-run-session -- ./target/debug/haakony-toolbox --login > "$work/app.log" 2>&1 &
"$python" tools/paste-target.py "$work/pasted.txt" &
editor=$!
"$python" tools/paste-target.py "$work/other.txt" &
other=$!
sleep 6
printf 'Kundenummer 4471' | xclip -selection clipboard
sleep 1.5
printf 'Hei, takk for at du ringte' | xclip -selection clipboard
sleep 1.5
xdotool search --sync --onlyvisible --pid "$editor" | head -1 | xargs xdotool windowactivate --sync
xdotool key ctrl+alt+v
sleep 2
xdotool key 2
for _ in $(seq 1 20); do [ -s "$work/pasted.txt" ] && break; sleep 0.25; done
pasted=$(cat "$work/pasted.txt" 2>/dev/null || true)
if [ "$pasted" != 'Kundenummer 4471' ]; then
  echo "picker test failed: pasted [$pasted]"
  tail -20 "$work/app.log"
  exit 1
fi
echo "picker test passed: pasted [$pasted]"

first=$(xdotool search --sync --onlyvisible --pid "$editor" | head -1)
second=$(xdotool search --sync --onlyvisible --pid "$other" | head -1)
xdotool windowactivate --sync "$first"
sleep 0.5
xdotool key alt+F6
sleep 1.5
now=$(xdotool getactivewindow)
xdotool key alt+shift+F6
sleep 1.5
back=$(xdotool getactivewindow)
if [ "$now" != "$second" ] || [ "$back" != "$first" ]; then
  echo "window switching failed: $first -> $now -> $back (other is $second)"
  tail -20 "$work/app.log"
  exit 1
fi
echo "window switching passed"
