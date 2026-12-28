#!/bin/bash
# Plays a sample call in the app from its button and checks that the words show while they are spoken,
# and that a stand-in HelpDesk gets them too.
# Run from rust/ after building the app and the Whisper worker (debug):
#   tools/sample-test.sh <ggml-tiny.bin> [call]
# Needs pulseaudio, xvfb-run, dbus-run-session and python3.
set -euo pipefail
work=$(mktemp -d)
trap 'kill $(jobs -p) 2>/dev/null || true; pulseaudio --kill 2>/dev/null || true; rm -f "$work/ggml-base.bin"' EXIT
pulseaudio --kill 2>/dev/null || true
pulseaudio -D --exit-idle-time=-1 -n --load=module-native-protocol-unix --load="module-null-sink sink_name=speakers"
sleep 1
export PULSE_SERVER=unix:$(pactl info | sed -n 's/^Server String: //p')
# A second model file for the finished sentences: the same weights under another name.
cp "$1" "$work/ggml-base.bin"
python3 tools/fake-helpdesk.py "$work/helpdesk.log" &
export TOOLBOX_TEST_PAIR=127.0.0.1:8799 TOOLBOX_TEST_MODEL=$(realpath "$1") TOOLBOX_TEST_FINAL_MODEL=$work/ggml-base.bin TOOLBOX_TEST_SAMPLE=${2:-01-regning}
timeout 240 xvfb-run -a dbus-run-session -- ./target/debug/haakony-toolbox --call-test > "$work/app.log" 2>&1 || { tail -30 "$work/app.log"; exit 1; }
sed -n '/^TRANSCRIPT/,$p' "$work/app.log"

python3 - "$work/app.log" "$work/helpdesk.log" "$TOOLBOX_TEST_SAMPLE" <<'PY'
import json, re, runpy, sys
app = open(sys.argv[1]).read()
lines = re.findall(r'^\[\d\d:\d\d:\d\d\] (?:Wattn support|Customer): (.+)$', app, re.M)
turns = len(runpy.run_path('../desktop/samples/make-calls.py')['CALLS'][sys.argv[3]])
assert len(lines) == turns, f'{len(lines)} finished sentences, not {turns}'
screens = [json.loads(s) for s in re.findall(r'^SCREEN (.+)$', app, re.M)]
assert screens and screens[0]['at'] < 4, 'nothing on screen while the first sentence is spoken'
# Live turns are marked with *. A turn's place in the list is its sentence. "…" is not words yet.
live = {}
for screen in screens:
    for n, text in enumerate(screen['turns']):
        if text[0] == '*' and re.search(r'[a-zæøå]{2}', text, re.I):
            live.setdefault(n, []).append((round(screen['at'], 1), text[1:]))
for n, seen in sorted(live.items()):
    print(f'sentence {n + 1}: {len(seen)} live texts while spoken, from {seen[0][0]} s:', ' | '.join(text for _, text in seen[:3])[:150])
# Few on a busy machine, as in call-test.sh.
assert len(live) >= 2, f'live text while spoken in only {len(live)} of {len(lines)} sentences'
assert not any(t[:1] in ('*', '~') for t in screens[-1]['turns']), 'live text left behind after the call'
helpdesk = [json.loads(l) for l in open(sys.argv[2])]
start, = [m['meta'] for m in helpdesk if m['type'] == 'call.start']
page = open('../desktop/app/index.html').read()
number = re.search(f'data-call="{sys.argv[3]}".*?callerNumber">([^<]+)', page)[1]
assert start.get('sample') is True and start.get('number') == number, start
finals = {m['id'] for m in helpdesk if m['type'] == 'utterance.final'}
drafts = {m['id'] for m in helpdesk if m['type'] == 'utterance.draft'}
assert len(finals) == len(lines) and drafts and drafts <= finals, (sorted(drafts), sorted(finals))
print(f'sample test passed: live text in {len(live)} of {len(lines)} sentences')
PY
