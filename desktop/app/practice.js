'use strict'
let practice
// Plays the decoded recording. A sound element is not used, because on Linux WebKit sometimes reads
// the file from the wrong place and refuses to play it.
const practiceAudio = {
  start(buffer) {
    const context = this.context = new AudioContext()
    const source = context.createBufferSource()
    source.buffer = buffer
    source.connect(context.destination)
    source.onended = () => {
      if (this.context !== context) return
      this.ended = true
      endPractice()
    }
    this.duration = buffer.duration
    this.ended = false
    this.from = context.currentTime
    context.onstatechange = updatePractice
    source.start(this.from)
  },
  get currentTime() { return this.ended ? this.duration : this.context ? Math.min(this.duration, this.context.currentTime - this.from) : 0 },
  get paused() { return this.context?.state !== 'running' },
  play() { return this.context?.resume() },
  pause() { return this.context?.suspend() },
  close() {
    this.context?.close()
    this.context = null
    this.ended = false
    this.duration = 0
  },
  context: null, from: 0, duration: 0, ended: false
}
function choosePractice() {
  if (activity) return notify('Finish the active session first.')
  $('practiceModel').textContent = data.settings.model && tools.speech
    ? 'Uses your speech models in Norwegian, as in a real call. Slower models may finish after playback.'
    : 'Select a multilingual Whisper model in Speech settings to start a sample call.'
  $('practiceDialog').showModal()
}
$('demo').onclick = $('example').onclick = choosePractice
$('closePractice').onclick = () => $('practiceDialog').close()
for (const choice of document.querySelectorAll('[data-call]')) {
  choice.onclick = () => {
    $('practiceDialog').close()
    const natural = $('naturalPace').checked
    return startPractice(choice.dataset.call + (natural ? '-natural' : ''),
      choice.children[1].firstChild.nodeValue + (natural ? ' · natural pace' : ''),
      choice.querySelector('.callerNumber').textContent)
  }
}
$('naturalPace').onchange = () => {
  for (const time of document.querySelectorAll('#callChoices time'))
    time.textContent = time.dataset[$('naturalPace').checked ? 'natural' : 'spaced']
}

function updatePractice() {
  if (!practice) return
  const { ending, stream } = practice
  const time = practiceAudio.currentTime
  if (!ending && stream) {
    stream.advance(time)
    livePractice(practice)
  }
  const { pending } = practice
  const total = practiceAudio.duration
  $('practiceProgress').value = total ? time / total : 0
  $('practiceTime').textContent = timecode(time).slice(3) + ' / ' + timecode(Math.round(total)).slice(3)
  $('practicePause').textContent = practiceAudio.paused ? 'Resume' : 'Pause'
  const status = !stream ? 'Loading audio' : ending ? 'Finishing' : practiceAudio.paused ? 'Paused' : 'Playing'
  const message = status + ' · Whisper · Norwegian' +
    (pending ? ' · ' + pending + (pending === 1 ? ' phrase' : ' phrases') + ' processing' : '')
  if ($('practiceStatus').textContent !== message) $('practiceStatus').textContent = message
}
$('practicePause').onclick = async () => {
  if (practiceAudio.paused) await practiceAudio.play()
  else await practiceAudio.pause()
  updatePractice()
}

// Rust has the recording that is playing, so a sentence is only a place in it, not its sound.
const practiceSound = ({ channel, from, to }) => ({ sample: { channel, from, to } })
const practiceSide = speaker => speaker === 'Customer' ? 'Them' : 'Me'
// The sentences not finished yet: those waiting for their final line, then the one being spoken.
function showPractice(session) {
  const row = ({ speaker, line }, spoken) => ({ name: aliases.get(speaker) || speaker, line, spoken })
  showLive([...session.waiting.values()].map(said => row(said)).concat(session.live ? row(session.live, session.phrase) : []))
}
// Live text for the sentence being spoken, as in a real call: a quick pass over what has played of
// it, again for every half second more. With one model for both, finished sentences go first.
function livePractice(session) {
  if (!session.call || session.failed || !data.settings.drafts) return
  const turn = session.stream.current()
  if (!turn) {
    // A sound too short to be a sentence came and went.
    if (session.live) {
      session.live = null
      showPractice(session)
    }
    return
  }
  const { speaker, from, to } = turn, length = to - from
  if (session.live?.speaker !== speaker) {
    session.live = { speaker, line: '…' }
    showPractice(session)
  }
  // The first second is too little for words.
  if (session.drafting || (session.pending && !data.accurate) || length < 16000 || length < session.drafted + 8000) return
  const n = session.phrase
  session.drafting = true
  session.drafted = length
  // Live text is disposable: the finished sentence reports any error.
  api.speech(practiceSound(turn), true).then(text => {
    const line = text.trim().replace(/\s+/g,' ')
    if (!line || session.phrase !== n || session.failed) return
    session.live = { speaker, line }
    showPractice(session)
    helpdeskDraft(practiceSide(speaker), line, n)
  }).catch(() => {}).finally(() => { session.drafting = false })
}

function enqueuePractice(session, turn) {
  const { speaker, from, to } = turn, sound = practiceSound(turn)
  const n = session.phrase++
  if (session.live && session.live.line !== '…') session.waiting.set(n, session.live)
  session.live = null
  session.drafted = 0
  showPractice(session)
  if (session.drafting) api.cancelDraft()
  // With a model for finished sentences, the live one gives the whole sentence while that corrects it.
  if (data.accurate) api.speech(sound, 'quick').then(text => {
    const line = text.trim().replace(/\s+/g,' ')
    if (!line || n <= session.finished || session.failed) return
    session.waiting.set(n, { speaker, line })
    showPractice(session)
    helpdeskDraft(practiceSide(speaker), line, n)
  }).catch(() => {})
  session.pending++
  session.queue = session.queue.then(async () => {
    if (session.failed) return
    const line = (await api.speech(sound)).trim().replace(/\s+/g,' ')
    if (!line) return
    const name = aliases.get(speaker) || speaker
    helpdeskFinal(practiceSide(speaker), name, from / 16000, to / 16000, line, n)
    $('text').value += '[' + timecode(from / 16000) + '] ' + name + ': ' + line + '\n'
    if (!aliases.size) savedTranscript = $('text').value
    updateCount()
  }).catch(err => {
    session.failed = true
    failure(err)
    endPractice()
  }).finally(() => {
    session.pending--
    session.finished = n
    session.waiting.delete(n)
    showPractice(session)
  })
}

async function startPractice(id, name, number) {
  if (activity) return
  if (!data.settings.model || !tools.speech) {
    $('setup').click()
    return notify('Choose a multilingual Whisper model first.')
  }
  const session = practice = {
    pending: 0, queue: Promise.resolve(),
    // Sentence numbers tie live text to its final line; drafted is how much of this one has been read.
    phrase: 0, finished: -1, live: null, waiting: new Map(), drafting: false, drafted: 0
  }
  tab('transcripts')
  setActivity('practice')
  $('practiceName').textContent = name
  $('practicePause').disabled = true
  $('listen').disabled = $('stop').disabled = true
  updatePractice()
  try {
    callAudio.pause()
    await api.speech()
    const bytes = await api.practiceAudio(id)
    const offline = new OfflineAudioContext(2,1,16000)
    const buffer = await offline.decodeAudioData(bytes)
    session.stream = new PracticeStream(buffer, turn => enqueuePractice(session, turn))
    session.call = beginConversation('Sample · ' + name)
    session.call.live = true
    liveSession = true
    updateCount()
    helpdeskStart(['Me', 'Them'], 'Sample call · ' + name, { sample: true, number })
    practiceAudio.start(buffer)
    session.timer = setInterval(updatePractice, 100)
    $('listen').disabled = $('stop').disabled = $('practicePause').disabled = false
  } catch (err) {
    if (practice !== session || session.ending) return
    session.failed = true
    failure(err)
    await endPractice()
  }
}

async function endPractice() {
  const session = practice
  if (!session || session.ending) return
  session.ending = true
  clearInterval(session.timer)
  practiceAudio.pause()
  $('listen').disabled = $('stop').disabled = $('practicePause').disabled = true
  try {
    if (session.stream && !session.failed) {
      session.stream.advance(practiceAudio.currentTime)
      session.stream.flush()
    }
    updatePractice()
    await session.queue
    helpdeskEnd()
    await api.finishText()
  } finally {
    showLive([])
    if (session.call) session.call.live = false
    if (session.stream) liveSession = false
    practiceAudio.close()
    practice = null
    $('stop').disabled = false
    setActivity('')
    renderConversation()
    if (session.stream && !session.failed) notify('Sample transcription ready.')
  }
}
