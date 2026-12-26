#!/bin/bash
# A live call through the Tauri app: PulseAudio null sinks stand in for the headset and the
# softphone, a practice call plays into them, and a stand-in HelpDesk receives the lines.
# Run from rust/ after building the app and the Whisper worker (debug):
#   tools/call-test.sh <ggml-tiny.bin> [seconds] [external]
# With "external" the call goes to HelpDesk for transcription (the fake-speech example), which dies
# after four answers, so the rest must come from the model on this PC.
# The app downloads the model from a local server and runs the device test before the call.
# Needs pulseaudio, pactl/paplay, xvfb-run, dbus-run-session and python3 with websockets.
set -euo pipefail
model=$1
seconds=${2:-72}
external=${3:-}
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
key=()
if [ -n "$external" ]; then
  whisper=target/debug/toolbox-whisper
  [ -x "$whisper" ] || whisper=target/release/toolbox-whisper
  ./target/debug/examples/fake-speech 8800 "$whisper" "$(realpath "$model")" "$work/speech.log" > "$work/speech.key" &
  speech=$!
  for _ in $(seq 1 60); do [ -s "$work/speech.key" ] && break; sleep 0.5; done
  key=("$(cat "$work/speech.key")")
  export TOOLBOX_TEST_ENGINE=server
fi
python3 tools/fake-helpdesk.py "$work/helpdesk.log" "${key[@]}" &
sleep 1

# The app downloads the model from a local copy, checking its size and SHA-256.
mkdir -p "$work/models" && ln -s "$(realpath "$model")" "$work/models/ggml-tiny.bin"
(cd "$work/models" && exec python3 -m http.server 8798 --bind 127.0.0.1 >/dev/null 2>&1) &
# The trace shows, at the end of the log, which call a hanging app is waiting for.
export TOOLBOX_TRACE=1
export TOOLBOX_MODEL_BASE=http://127.0.0.1:8798/ TOOLBOX_TEST_SECONDS=$seconds TOOLBOX_TEST_PAIR=127.0.0.1:8799
xvfb-run -a dbus-run-session -- ./target/debug/haakony-toolbox --call-test > "$work/app.log" 2>&1 &
app=$!
# A second model file for the finished sentences: the same weights under another name.
profile=
for _ in $(seq 1 240); do
  profile=$(ls -d /tmp/toolbox-test-*/speech/ggml-tiny.bin 2>/dev/null | head -1) && [ -n "$profile" ] && break
  sleep 0.1
done
[ -z "$profile" ] || cp "$profile" "$(dirname "$profile")/ggml-base.bin"
for _ in $(seq 1 240); do grep -q "LISTENING\|FAILED" "$work/app.log" && break; sleep 0.5; done
grep -q LISTENING "$work/app.log" || { tail -60 "$work/app.log"; exit 1; }
paplay --device=micsink "$work/agent.wav" &
paplay --device=speakers "$work/caller.wav" &
if [ -n "$external" ]; then
  for _ in $(seq 1 120); do [ "$(grep -c '"answered"' "$work/speech.log")" -ge 4 ] && break; sleep 0.5; done
  kill $speech
fi
wait $app
[ -z "$external" ] || { echo SPEECH; cat "$work/speech.log"; }
sed -n '/^PAIRED/p;/^ENGINE/p;/^ROUTE/p;/^DOWNLOADED/p;/^DEVICE TEST/p;/^MODEL TEST/p;/^MODELS/p;/^REFRESHED/p;/^LIVE TEXT/p;/^MEETING/p;/^HELPDESK/,$p' "$work/app.log"

python3 - "$work/app.log" "$work/helpdesk.log" ${external:+"$work/speech.log"} <<'PY'
import json, re, sys
app, helpdesk = open(sys.argv[1]).read(), [json.loads(l) for l in open(sys.argv[2])]
speech = [json.loads(l) for l in open(sys.argv[3])] if len(sys.argv) > 3 else None
lines = re.findall(r'^\[\d\d:\d\d:\d\d\] (Me|Them): (.+)$', app, re.M)
assert len(lines) >= 4, 'too few transcript lines'
assert {'Me', 'Them'} <= {side for side, _ in lines}, 'agent and caller were not both heard'
assert 'velkommen' in lines[0][1].lower() and lines[0][0] == 'Me', 'the agent greeting should come first'
assert 'FILES txt,wav' in app, 'transcript and call audio should be saved'
assert re.search(r'^DOWNLOADED ggml-tiny\.bin 101 steps$', app, re.M), 'model download failed'
assert re.search(r'^DEVICE TEST CPU \d+\.\d s$', app, re.M), 'device test failed'
assert re.search(r'^MODEL TEST \d+ timed, live Automatic · (Tiny|Base) \| ', app, re.M), 'the model test should pick the model'
assert re.search(r'^MODELS live Tiny, finished Base$', app, re.M), 'live and finished sentences should have their own model'
assert re.search(r'^REFRESHED connected$', app, re.M), 'HelpDesk should be connected after Check again'
live = int(re.search(r'^LIVE TEXT in (\d+) sentences$', app, re.M).group(1))
# A busy GitHub machine recognizes slowly: the same build got live text in 9 sentences and then in 4.
# So this checks that live text works, not how fast it is; the count is in the output above.
assert live >= 2, f'live text while speaking in only {live} of {len(lines)} sentences'
assert re.search(r'^PAIRED TEST-0001 jonas Jonas Test ws://127\.0\.0\.1:8799/ws/toolbox$', app, re.M), 'pairing failed'
paths = [m['path'] for m in helpdesk if m['type'] == 'http']
audio = paths.count('/ws/speech')
paths = [p for p in paths if p != '/ws/speech']
# Once from the settings page and, after signing out, once from the panel (approved on its first poll).
assert paths == ['/api/pair/start', '/api/pair/poll', '/api/pair/poll', '/api/pair/start', '/api/pair/poll'], paths
helpdesk = [m for m in helpdesk if m['type'] != 'http']
assert helpdesk[0]['token'] == 'hd_' + 'test' * 8, 'the paired key should be used'
types = [m['type'] for m in helpdesk]
assert types[0] == 'hello' and 'call.start' in types and types[-1] == 'call.end', types
assert re.search(r'^MEETING Meeting · Nothing is sent\.', app, re.M), 'the meeting should show it is not sent'
assert types.count('call.start') == 1 and types.count('call.end') == 1, "the meeting must not reach HelpDesk"
start, = [m['meta'] for m in helpdesk if m['type'] == 'call.start']
assert 'number' not in start and 'sample' not in start, 'only sample calls carry a number'
finals = [m for m in helpdesk if m['type'] == 'utterance.final']
assert len(finals) == len(lines), (len(finals), len(lines))
assert {m['channel'] for m in finals} == {'agent', 'caller'}
if speech is None:
    assert audio == 0, 'no audio may leave the PC'
else:
    hellos = [m for m in speech if m['type'] == 'hello']
    assert len(hellos) == 1, 'only the phone call opens the audio connection, not the meeting'
    assert hellos[0]['token'] == 'hd_' + 'test' * 8 and hellos[0]['engine'] == 'server', hellos[0]
    # The audio connection comes after the meeting's end: nothing of it is in the log before.
    sent = [m for m in speech if m['type'] == 'answered']
    assert {m['side'] for m in sent} == {'agent', 'caller'}, 'both sides should be sent'
    assert len(sent) >= 4 and len(lines) > len(sent), (len(sent), 'phrases outside', len(lines), 'lines')
    routes = re.findall(r'^ROUTE (.+)$', app, re.M)
    assert routes == ['Audio goes to HelpDesk server · tiny', 'This PC for now · HelpDesk server is not answering'], routes
    print(len(sent), 'phrases transcribed by HelpDesk before it went away')
print('call test passed:', len(lines), 'lines,', len(finals), 'sent to HelpDesk')
PY
