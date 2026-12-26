#!/bin/bash
# HelpDesk's demo conversation in the app: the question, start, noise, speech, stop and a lost link.
# Run from rust/ after building the app and the Whisper worker (debug):
#   TOOLBOX_ORT_LIB=<libonnxruntime> tools/demo-test.sh <ggml-tiny.bin> [folder for pictures]
# Needs pulseaudio, pactl/paplay, xvfb-run, dbus-run-session, python3 and, for pictures, ffmpeg.
set -euo pipefail
: "${TOOLBOX_ORT_LIB:?set it to the ONNX Runtime library, which the speech detector needs}"
work=$(mktemp -d)
trap 'pulseaudio --kill 2>/dev/null || true; rm -rf "$work"' EXIT
pulseaudio --kill 2>/dev/null || true
pulseaudio -D --exit-idle-time=-1 -n --load=module-native-protocol-unix \
  --load="module-null-sink sink_name=speakers" \
  --load="module-null-sink sink_name=micsink" \
  --load="module-remap-source source_name=headset master=micsink.monitor"
sleep 1
export PULSE_SERVER=unix:$(pactl info | sed -n 's/^Server String: //p')
pactl set-default-sink speakers
pactl set-default-source headset
python3 tools/split-practice.py ../desktop/app/samples/wattn/audio/01-regning.wav "$work/agent.wav" "$work/caller.wav"
export TOOLBOX_TEST_MODEL=$(realpath "$1") TOOLBOX_TEST_PAIR=127.0.0.1:8799 TOOLBOX_TEST_DEMO=1
timeout 240 xvfb-run -a -s "-screen 0 1160x810x24" dbus-run-session -- python3 tools/demo-test.py "$work" ${2:+"$2"}
