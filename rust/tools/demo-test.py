"""Plays HelpDesk and the person's voice for tools/demo-test.sh; app/src/demotest.js is the person."""
import json, os, subprocess, sys, time, urllib.request
from pathlib import Path

work = Path(sys.argv[1])
pictures = Path(sys.argv[2]) if len(sys.argv) > 2 else None
def start_helpdesk(log):
    (work / log).touch()
    return subprocess.Popen([sys.executable, 'tools/fake-helpdesk.py', work / log])


helpdesk_log = 'helpdesk.log'
helpdesk = start_helpdesk(helpdesk_log)
app = subprocess.Popen(['./target/debug/haakony-toolbox', '--call-test'], stdout=open(work / 'app.log', 'w'), stderr=subprocess.STDOUT)
NOISE = Path('crates/speakers/tests/fixtures/noise')


def frames():
    """What ToolBox has sent, without the pairing."""
    lines = (work / helpdesk_log).read_text().splitlines()
    return [m for m in map(json.loads, lines) if m['type'] != 'http']


def wait(what, ready, seconds=60):
    end = time.time() + seconds
    while not (found := ready()):
        if time.time() > end or app.poll() not in (None, 0):
            print((work / 'app.log').read_text()[-3000:], *frames(), sep='\n')
            sys.exit(f'FAILED: waited for {what}')
        time.sleep(0.05)
    return found


def step(name):
    def said():
        return [line for line in (work / 'app.log').read_text().splitlines() if line.startswith('STEP ' + name)]
    line = wait(name, said)[-1]
    print(line)
    return line


def send(kind):
    data = json.dumps({'type': kind}).encode()
    urllib.request.urlopen(urllib.request.Request('http://127.0.0.1:8799/test/send', data, method='POST'), timeout=5).read()


def count(kind):
    return len([m for m in frames() if m['type'] == kind])


def refused(number, reason):
    said = wait(f'answer {number}', lambda: (r := [m['reason'] for m in frames() if m['type'] == 'demo.refused'])[number - 1:] and r)
    assert said[number - 1] == reason, said


def play(file, seconds=None):
    command = ['paplay', '--device=micsink', str(file)]
    if seconds:
        command = ['timeout', str(seconds), *command]
    subprocess.run(command)


def picture(name):
    if pictures:
        time.sleep(0.4)
        pictures.mkdir(parents=True, exist_ok=True)
        subprocess.run(['ffmpeg', '-loglevel', 'error', '-y', '-f', 'x11grab', '-i', os.environ['DISPLAY'], '-frames:v', '1', pictures / name], check=True)


try:
    step('ready')
    send('demo.start')
    refused(1, 'asking')
    picture('question.png')
    refused(2, 'not_allowed')
    step('declined')

    send('demo.start')
    refused(3, 'asking')
    time.sleep(0.5)
    send('demo.stop')
    step('taken back')
    assert count('demo.refused') == 3 and count('call.start') == 0, 'taken back means no answer'

    asked = time.time()
    send('demo.start')
    send('demo.start')
    refused(4, 'asking')
    wait('the call', lambda: count('call.start') == 1)
    assert 'Demo conversation · Toolbox is listening' in step('running')
    print(f'call.start {time.time() - asked:.1f} s after the switch, 1 s of it for the answer')
    start = next(m for m in frames() if m['type'] == 'call.start')
    assert start['meta'] == {'lang': 'no', 'channels': ['agent'], 'device': 'Microphone', 'demo': True}, start

    for name in ['cough', 'breath', 'throat', 'keyboard', 'loudspeaker']:
        play(NOISE / f'{name}.wav')
        time.sleep(0.8)
    time.sleep(2)
    written = [m for m in frames() if m['type'].startswith('utterance')]
    assert not written, f'noise became words: {written}'
    play(work / 'agent.wav', 7)
    wait('the words', lambda: count('utterance.final'))
    picture('running.png')
    words = [m for m in frames() if m['type'] == 'utterance.final']
    assert words[0]['channel'] == 'agent' and 'velkommen' in words[0]['text'].lower(), words
    assert count('utterance.draft'), 'no live text'
    print('heard:', *(m['text'] for m in words))

    # Off and on again at once: the first ends, the next one starts without a question.
    again = time.time()
    send('demo.stop')
    send('demo.start')
    wait('the next call', lambda: count('call.start') == 2)
    print(f'the next demo started {time.time() - again:.1f} s after off and on')
    kinds = [m['type'] for m in frames()]
    assert kinds.index('call.end') < len(kinds) - 1 - kinds[::-1].index('call.start'), kinds
    assert count('demo.refused') == 4, 'the next one was refused'
    step('running again')
    send('demo.stop')
    wait('its end', lambda: count('call.end') == 2)

    step('ordinary')
    send('demo.start')
    refused(5, 'busy')
    send('demo.stop')
    step('ordinary done')
    assert count('call.start') == 2, 'a meeting is not sent'

    # HelpDesk restarts during a demo. The call it finds when ToolBox is back is over for HelpDesk.
    send('demo.start')
    step('before the restart')
    cut = [m for m in frames() if m['type'] == 'call.start'][-1]['call']
    helpdesk.kill()
    helpdesk.wait()
    time.sleep(1)
    helpdesk_log = 'helpdesk-restarted.log'
    helpdesk = start_helpdesk(helpdesk_log)
    hello = wait('ToolBox to come back', frames, 11)[0]
    assert hello['type'] == 'hello' and hello['resume']['call'] == cut, hello
    send('demo.stop')
    send('demo.start')
    step('alone')
    kinds = [(m['type'], m.get('call') == cut) for m in frames() if m['type'].startswith('call.')]
    assert kinds == [('call.end', True), ('call.start', False)], kinds
    helpdesk.kill()
    line = step('stopped after')
    assert 11 <= int(line.split()[3]) <= 16, line
    step('settings')
    picture('settings.png')
    assert app.wait(20) == 0
    log = (work / 'app.log').read_text()
    transcript = json.loads(next(line for line in log.splitlines() if line.startswith('TRANSCRIPT '))[11:])
    assert 'velkommen' in transcript.lower(), transcript
    print('demo test passed')
finally:
    helpdesk.kill()
    app.kill()
