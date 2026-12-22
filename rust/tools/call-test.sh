#!/bin/bash
# A live call through the Tauri app: PulseAudio null sinks stand in for the headset and the
# softphone, a practice call plays into them, and a stand-in HelpDesk receives the lines.
# Run from rust/ after building the app and the Whisper worker (debug):
#   tools/call-test.sh <ggml-tiny.bin> [seconds]
# The app downloads the model from a local server and runs the device test before the call.
# Needs pulseaudio, pactl/paplay, xvfb-run, dbus-run-session and python3 with websockets.
set -euo pipefail
model=$1
seconds=${2:-72}
work=$(mktemp -d)
trap 'kill $(jobs -p) 2>/dev/null || true; pulseaudio --kill 2>/dev/null || true' EXIT

pulseaudio --kill 2>/dev/null || true
pulseaudio -D --exit-idle-time=-1 -n --load=module-native-protocol-unix \
  --load="module-null-sink sink_name=speakers sink_properties=device.description=Speakers" \
  --load="module-null-sink sink_name=micsink sink_properties=device.description=MicSink" \
  --load="module-remap-source source_name=headset master=micsink.monitor source_properties=device.description=Headset"
sleep 1
export PULSE_SERVER=unix:$(pactl info | sed -n 's/^Server String: //p')
pactl set-default-sink speakers
pactl set-default-source headset

python3 tools/split-practice.py ../desktop/app/samples/wattn/audio/01-regning.wav "$work/agent.wav" "$work/caller.wav"
python3 tools/fake-helpdesk.py "$work/helpdesk.log" &
sleep 1

# The app downloads the model from a local copy, checking its size and SHA-256.
mkdir -p "$work/models" && ln -s "$(realpath "$model")" "$work/models/ggml-tiny.bin"
(cd "$work/models" && exec python3 -m http.server 8798 --bind 127.0.0.1 >/dev/null 2>&1) &
export TOOLBOX_MODEL_BASE=http://127.0.0.1:8798/ TOOLBOX_TEST_SECONDS=$seconds TOOLBOX_TEST_PAIR=127.0.0.1:8799
xvfb-run -a dbus-run-session -- ./target/debug/haakony-toolbox --call-test > "$work/app.log" 2>&1 &
app=$!
for _ in $(seq 1 240); do grep -q "LISTENING\|FAILED" "$work/app.log" && break; sleep 0.5; done
grep -q LISTENING "$work/app.log" || { tail -30 "$work/app.log"; exit 1; }
paplay --device=micsink "$work/agent.wav" &
paplay --device=speakers "$work/caller.wav" &
wait $app
sed -n '/^PAIRED/p;/^DOWNLOADED/p;/^DEVICE TEST/p;/^MEETING/p;/^HELPDESK/,$p' "$work/app.log"

python3 - "$work/app.log" "$work/helpdesk.log" <<'PY'
import json, re, sys
app, helpdesk = open(sys.argv[1]).read(), [json.loads(l) for l in open(sys.argv[2])]
lines = re.findall(r'^\[\d\d:\d\d:\d\d\] (Me|Them): (.+)$', app, re.M)
assert len(lines) >= 4, 'too few transcript lines'
assert {'Me', 'Them'} <= {side for side, _ in lines}, 'agent and caller were not both heard'
assert 'velkommen' in lines[0][1].lower() and lines[0][0] == 'Me', 'the agent greeting should come first'
assert 'FILES txt,wav' in app, 'transcript and call audio should be saved'
assert re.search(r'^DOWNLOADED ggml-tiny\.bin 101 steps$', app, re.M), 'model download failed'
assert re.search(r'^DEVICE TEST CPU \d+\.\d s$', app, re.M), 'device test failed'
assert re.search(r'^PAIRED TEST-0001 jonas Jonas Test ws://127\.0\.0\.1:8799/ws/toolbox$', app, re.M), 'pairing failed'
paths = [m['path'] for m in helpdesk if m['type'] == 'http']
assert paths == ['/api/pair/start', '/api/pair/poll', '/api/pair/poll'], paths
helpdesk = [m for m in helpdesk if m['type'] != 'http']
assert helpdesk[0]['token'] == 'hd_' + 'test' * 8, 'the paired key should be used'
types = [m['type'] for m in helpdesk]
assert types[0] == 'hello' and 'call.start' in types and types[-1] == 'call.end', types
assert re.search(r'^MEETING HelpDesk: sendes ikke$', app, re.M), 'the meeting should show it is not sent'
assert types.count('call.start') == 1 and types.count('call.end') == 1, "the meeting must not reach HelpDesk"
finals = [m for m in helpdesk if m['type'] == 'utterance.final']
assert len(finals) == len(lines), (len(finals), len(lines))
assert {m['channel'] for m in finals} == {'agent', 'caller'}
print('call test passed:', len(lines), 'lines,', len(finals), 'sent to HelpDesk')
PY
