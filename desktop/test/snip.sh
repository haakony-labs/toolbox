#!/usr/bin/env bash
# Runs test/snip.cjs in a throwaway headless GNOME session with two monitors, so nothing opens on your screens.
set -euo pipefail
cd "$(dirname "$0")/.."
home=$(mktemp -d)
trap 'rm -rf "$home"' EXIT
export HOME=$home XDG_CONFIG_HOME=$home/.config XDG_DATA_HOME=$home/.local/share XDG_CACHE_HOME=$home/.cache
mkdir -p "$home/Pictures"
exec dbus-run-session -- bash -c '
  display=toolbox-test-$$
  gsettings set org.gnome.shell welcome-dialog-last-shown-version 999
  gnome-shell --headless --wayland --no-x11 --wayland-display "$display" \
    --virtual-monitor 1280x800 --virtual-monitor 1024x768 > "$HOME/shell.log" 2>&1 &
  shell=$!
  for _ in $(seq 60); do
    grep -q "GNOME Shell started" "$HOME/shell.log" && break
    sleep 0.5
  done
  export WAYLAND_DISPLAY=$display XDG_CURRENT_DESKTOP=GNOME XDG_SESSION_TYPE=wayland
  unset DISPLAY
  dbus-update-activation-environment WAYLAND_DISPLAY XDG_CURRENT_DESKTOP XDG_SESSION_TYPE HOME \
    XDG_CONFIG_HOME XDG_DATA_HOME XDG_CACHE_HOME
  gdbus call --session --dest org.gnome.Shell --object-path /org/gnome/Shell \
    --method org.freedesktop.DBus.Properties.Set org.gnome.Shell OverviewActive "<false>" > /dev/null
  status=0
  node_modules/.bin/electron --ozone-platform=wayland test/snip.cjs || status=$?
  kill $shell
  exit $status'
