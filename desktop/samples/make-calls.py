#!/usr/bin/env python3
"""Generate the sample calls in app/samples/wattn with ElevenLabs text to speech.

Usage: python3 make-calls.py [lineup | sample | all | CALL] [--out DIR]   (CALL is a name such as 05-wattmeter)
       python3 make-calls.py transcript WHISPER_CLI MODEL   (refreshes transcript.txt from call.wav)
Reads ELEVENLABS=<key> from desktop/.env. Replies are cached in .tts-cache so reruns cost nothing.
"""
import array, hashlib, json, pathlib, subprocess, sys, tempfile, urllib.request, wave

HERE = pathlib.Path(__file__).resolve().parent
DEMO = HERE.parent / 'app/samples/wattn'
CACHE = HERE / '.tts-cache'
MODEL = 'eleven_v4'

VOICES = {
  'kristine': 'MULNGIATG7qUsJ0Sjuhy',  # Kristine, Oslo, warm and calm
  'mia': 'uNsWM1StCcpydKYOjKyu',       # Mia Starset, Oslo, clear and friendly
  'celine': 'k5IgYJw2jfo6mO5HhagG',    # Celine, standard eastern Norwegian
  'erik': 'EpYEY8MWJrUGskHBoNMA',      # Erik, Oslo, conversational
  'oscar': 'Gqh3TI5fnEXr0nPRRqLt',     # Oscar, Oslo, young and relaxed
  'helge': 'vUmLiNBm6MDcy1NUHaVr',     # Helge, Oslo, calm
}
# Agent and customer voice for each recording.
CAST = {
  '01-regning': ('kristine', 'erik'),
  '02-hytte': ('helge', 'mia'),
  '03-faktura': ('celine', 'oscar'),
  '04-nyttaar': ('erik', 'kristine'),
  '05-wattmeter': ('erik', 'mia'),
  'call': ('kristine', 'oscar'),
}

# Bracketed audio tags steer delivery and are not spoken.
CALLS = {
'01-regning': [
"[friendly] Hei, og velkommen til kundeservice. Hva kan jeg hjelpe deg med?",
"[frustrated] Jeg er ganske frustrert. Jeg valgte Norgespris, men regningen viser fortsatt spotpris.",
"Det skjønner jeg. Har du strøm og nettleie på samme faktura?",
"Ja, alt kommer fra dere. Hvor på regningen skal jeg se?",
"Se under nettleie. Der skal du finne oppgjøret for Norgespris.",
"[confused] Vent litt, nå ser jeg et tillegg. Jeg trodde jeg skulle få penger tilbake.",
"Hvis spotprisen er lavere enn Norgespris, blir det et tillegg.",
"Og hvis spotprisen er høyere, får jeg et fradrag i stedet?",
"Ja, det stemmer. Du beholder den vanlige strømavtalen din.",
"[relieved] Nå forstår jeg det. Takk for at du tok deg tid til å forklare."
],
'02-hytte': [
"[friendly] God dag, du snakker med kundeservice. Hva gjelder det?",
"Jeg har Norgespris hjemme. Gjelder det automatisk på hytta også?",
"Har du en egen strømmåler på hytta?",
"[hesitant] Ja, jeg har to målere. Jeg er litt usikker på hvilken jeg skal velge.",
"Du må bestille separat for hytta. Se etter adressen til hytta på Min side hos Elhub.",
"[concerned] Men i vinter brukte vi tolv hundre kilowattimer på en måned.",
"På hytta er grensen tusen kilowattimer i måneden i år.",
"Hvilken pris får jeg på de siste to hundre kilowattimene da?",
"De følger den vanlige strømavtalen din.",
"[happy] Så bra, da har jeg fått svar på det jeg lurte på. Takk for hjelpen!"
],
'03-faktura': [
"[friendly] Hei, du har kommet til kundeservice. Hvordan kan jeg hjelpe deg?",
"[worried] Jeg finner ikke fakturaen min. Jeg er bekymret for å få et gebyr.",
"[reassuring] Det forstår jeg. Har du prøvd å åpne fakturaen i appen?",
"Nei, jeg har bare lett i nettbanken. Hvor ellers kan jeg finne den?",
"Du kan også logge inn på Min side og se etter fakturaer der.",
"[relieved] Der var den! Nå ble jeg lettet. Kan jeg få den som eFaktura neste gang?",
"Ja, sjekk i nettbanken at du har sagt ja til å motta elektronisk faktura.",
"Kan jeg også få regningen betalt automatisk?",
"Du kan opprette AvtaleGiro i banken med KID-nummeret fra første faktura.",
"[cheerful] Kjempefint. Da tar jeg kontakt med banken i morgen."
],
'04-nyttaar': [
"[friendly] Hei og velkommen. Hva kan jeg hjelpe deg med i dag?",
"Jeg lurer på hva som skjer med Norgespris etter nyttår.",
"Tenker du på om ordningen fortsetter automatisk neste år?",
"Ja, akkurat. Jeg vil gjerne beholde Norgespris i januar.",
"Da må du bestille på nytt. Bestillingen åpner femte januar.",
"[worried] Jeg er litt bekymret. Jeg er bortreist helt til tiende januar.",
"[reassuring] Bestiller du senest fjortende januar, gjelder det fra første januar.",
"Så hvis jeg bestiller når jeg er tilbake, mister jeg ingen dager?",
"Det stemmer hvis du bestiller den tiende januar.",
"[happy] Da er jeg veldig fornøyd. Takk skal du ha!"
],
# Opens the guide «WattMeter viser ikke data» in HelpDesk. The caller's second line has a product word
# and a problem word, and the code has the shape the guide listens for. Its last digit, 4, gives the
# made-up answer that no data has come from the meter. The lines after it give the check time to finish.
'05-wattmeter': [
"[friendly] Hei, du har kommet til kundeservice. Hva kan jeg hjelpe deg med?",
"[puzzled] Hei! Jeg fikk et wattmeter i forrige uke, men det viser ingenting i appen.",
"Det skal vi finne ut av. Kan du lese opp koden som står bak på wattmeteret?",
"Ja, vent litt. Her står det W P A, to, tre, fire, C.",
"Takk. Et øyeblikk, så sjekker jeg det herfra.",
"Fint. Jeg har appen foran meg, og det er fortsatt helt tomt der.",
"Wattmeteret er på nett og har god dekning, men strømmåleren har ikke sendt noe ennå. Har Elvia bekreftet at HAN-porten er åpnet?",
"[confused] Nei, det har jeg ikke hørt noe om. Hva er HAN-porten?",
"Det er en kontakt på strømmåleren som sender forbruket ditt. Den er stengt til du ber nettselskapet om å åpne den.",
"Så jeg må be Elvia om det selv? Og hva gjør jeg med wattmeteret imens?",
"Ja, det gjør du på Min side hos Elvia. La wattmeteret stå tilkoblet i minst ti minutter, gjerne over natten.",
"[relieved] Så bra, da gjør jeg det med en gang. Tusen takk for hjelpen!"
],
'call': [
"[friendly] Hei, du har kommet til Wattn kundeservice. Hva kan jeg hjelpe deg med?",
"Hei! Jeg bestilte Norgespris i oktober. Hvorfor står det fortsatt spotpris på strømregningen min?",
"Har du både strøm og nettleie på den samme fakturaen?",
"Ja, det har jeg. Jeg ser bare på den delen som gjelder strøm.",
"Da kan du se under nettleie. Vi fakturerer fortsatt spotpris, og nettselskapet regner ut forskjellen.",
"[puzzled] Her står det et fradrag for Norgespris. Betyr det at jeg har betalt for mye?",
"Nei, når spotprisen er høyere enn Norgespris, får du et fradrag. Er den lavere, får du et tillegg.",
"Da skjønner jeg regningen. Men hva med hytta? Må jeg bestille der også?",
"Ja, du må velge måleren på hytta og bestille Norgespris separat på Min side hos Elhub.",
"Og hvor mye strøm kan jeg bruke på hytta til den prisen?",
"Grensen på hytta er tusen kilowattimer i måneden. Resten går på den vanlige strømavtalen din.",
"En siste ting. Fortsetter Norgespris automatisk etter nyttår?",
"Nei, du må bestille på nytt. For neste år åpner bestillingen femte januar.",
"Hva om jeg bestiller den tiende januar? Mister jeg de første dagene da?",
"[reassuring] Nei. Bestiller du senest fjortende januar, gjelder Norgespris fra første januar.",
"[warm] Da setter jeg en påminnelse. Tusen takk for hjelpen, og ha en fin dag!"
]}
SAY = {'Elhub': 'El-hub', 'Wattn': 'Vatt-n'}


def key():
  for line in (HERE.parent / '.env').read_text().splitlines():
    if line.startswith('ELEVENLABS='):
      return line.split('=', 1)[1].strip()
  sys.exit('ELEVENLABS is missing from desktop/.env')


def plain(text):
  return text.split('] ', 1)[1] if text.startswith('[') else text


def speak(voice, text, rate, before='', after=''):
  for word, spoken in SAY.items():
    text = text.replace(word, spoken)
  body = {'text': text, 'model_id': MODEL, 'language_code': 'no', 'seed': 7,
          'voice_settings': {'stability': .45, 'similarity_boost': .8, 'style': .1, 'speed': 1},
          'previous_text': plain(before), 'next_text': plain(after)}
  blob = json.dumps(body, ensure_ascii=False, sort_keys=True)
  CACHE.mkdir(exist_ok=True)
  cached = CACHE / f'{hashlib.sha256(f"{voice}{rate}{blob}".encode()).hexdigest()[:20]}.pcm'
  if not cached.exists():
    request = urllib.request.Request(
      f'https://api.elevenlabs.io/v1/text-to-speech/{VOICES[voice]}?output_format=pcm_{rate}',
      blob.encode(), {'xi-api-key': key(), 'Content-Type': 'application/json'})
    with urllib.request.urlopen(request, timeout=120) as reply:
      cached.write_bytes(reply.read())
  pcm = array.array('h', cached.read_bytes())
  if sys.byteorder == 'big':
    pcm.byteswap()
  return trimmed(pcm, rate)


def trimmed(pcm, rate, target=4200, peak=30200):
  loud = [i for i, v in enumerate(pcm) if abs(v) > 220]
  # A click well after the last word is not speech: it would play as a phrase of its own.
  last = max((k for k in range(1, len(loud)) if loud[k] - loud[k - 1] > rate * .5), default=0)
  if last and loud[-1] - loud[last] < rate * .03:
    loud = loud[:last]
  part = pcm[max(0, loud[0] - rate // 20):loud[-1] + rate // 10]
  rms = (sum(v * v for v in part) / len(part)) ** .5
  gain = min(target / rms, peak / max(abs(v) for v in part))
  return [round(v * gain) for v in part]


def write(path, frames, rate, channels):
  data = array.array('h', frames)
  if sys.byteorder == 'big':
    data.byteswap()
  path.parent.mkdir(parents=True, exist_ok=True)
  with wave.open(str(path), 'wb') as f:
    f.setparams((channels, 2, rate, 0, 'NONE', 'not compressed'))
    f.writeframes(data.tobytes())
  print('wrote', path, round(len(frames) / channels / rate, 1), 's')


def practice(name, j, out, natural=False):
  """Stereo practice call: the agent leans left, the customer right, with 2 s or natural pauses."""
  rate, lines, cast = 16000, CALLS[name], CAST[name]
  gaps = [.45, .6, .4, .55, .5] if natural else [2.25, 2.55, 2.1, 2.35, 2.3]
  frames = [0] * round(rate * .6) * 2
  for i, line in enumerate(lines):
    a = speak(cast[i % 2], line, rate, lines[i - 1] if i else '', lines[i + 1] if i + 1 < len(lines) else '')
    left, right = (a, [v * .6 for v in a])[::1 if i % 2 == 0 else -1]
    frames += [round(s) for pair in zip(left, right) for s in pair]
    gap = 1.15 if i == len(lines) - 1 else gaps[(i + j) % 5]
    frames += [0] * round(rate * gap) * 2
  write(out / f"{name}{'-natural' if natural else ''}.wav", frames, rate, 2)


def replay(out=None):
  """Mono call for the prepared-transcript replay, plus its script. Returns each turn's span."""
  rate, lines, cast = 22050, CALLS['call'], CAST['call']
  frames, turns = [0] * round(rate * .35), []
  script = ['# Samtalemanus · Wattn og Norgespris', '',
            'Fiktiv øvingssamtale, 14. desember 2026. Dette er teksten til talesyntesen. '
            'Se transcript.txt for talegjenkjenningen.', '']
  for i, line in enumerate(lines):
    a = speak(cast[i % 2], line, rate, lines[i - 1] if i else '', lines[i + 1] if i + 1 < len(lines) else '')
    t = len(frames) // rate
    script += [f"**{t // 60:02d}:{t % 60:02d} · {['Wattn', 'Kunde'][i % 2]}**  ", plain(line), '']
    turns.append((len(frames) / rate, (len(frames) + len(a)) / rate))
    frames += [round(v * 3700 / 4200) for v in a] + [0] * round(rate * (.79 if i % 2 else .72))
  if out:
    write(out / 'call.wav', frames, rate, 1)
    (out / 'script.md').write_text('\n'.join(script))
  return turns


def transcript(whisper, model):
  """Transcribe call.wav like the app does and label each phrase with the voice speaking it."""
  turns = replay()
  with tempfile.TemporaryDirectory() as temp:
    subprocess.run([whisper, '-m', model, '-l', 'no', '-oj', '-of', f'{temp}/call', '-np',
                    '-f', str(DEMO / 'call.wav')], check=True, stdout=subprocess.DEVNULL)
    segments = json.loads(pathlib.Path(f'{temp}/call.json').read_text())['transcription']
  lines = []
  for segment in segments:
    start, end = segment['offsets']['from'] / 1000, segment['offsets']['to'] / 1000
    overlap = [min(end, b) - max(start, a) for a, b in turns]
    who = 1 + overlap.index(max(overlap)) % 2
    t = int(start)
    lines.append(f"[{t // 3600:02d}:{t // 60 % 60:02d}:{t % 60:02d}] Person {who}: {segment['text'].strip()}")
  (DEMO / 'transcript.txt').write_text('\n'.join(lines) + '\n')
  print('\n'.join(lines))


def lineup(out):
  """Each candidate voice says the same two lines, in VOICES order, a second apart."""
  rate, frames = 16000, []
  for voice in VOICES:
    for line in ["Hei, og velkommen til kundeservice. Hva kan jeg hjelpe deg med?",
                 "Jeg valgte Norgespris, men regningen viser fortsatt spotpris."]:
      frames += speak(voice, line, rate) + [0] * round(rate * .5)
    frames += [0] * rate
  write(out / 'voice-lineup.wav', frames, rate, 1)


if __name__ == '__main__':
  args = sys.argv[1:]
  out = pathlib.Path(args[args.index('--out') + 1]) if '--out' in args else None
  mode = args[0] if args and args[0] != '--out' else 'sample'
  if mode == 'lineup':
    lineup(out or HERE)
  elif mode == 'sample':
    practice('01-regning', 0, out or HERE)
  elif mode == 'all':
    for j, name in enumerate(n for n in CALLS if n != 'call'):
      for natural in (False, True):
        practice(name, j, out / 'audio' if out else DEMO / 'audio', natural)
    replay(out or DEMO)
  elif mode in CALLS and mode != 'call':
    for natural in (False, True):
      practice(mode, list(CALLS).index(mode), out or DEMO / 'audio', natural)
  elif mode == 'transcript':
    transcript(args[1], args[2])
  else:
    sys.exit(__doc__)
