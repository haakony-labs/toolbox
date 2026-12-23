'use strict'
const practiceAudio = $('practiceAudio')
let practice
function choosePractice() {
  if (activity) return notify('Finish the active session first.')
  $('practiceModel').textContent = data.settings.model && tools.speech
    ? 'Uses your live Whisper model in Norwegian. Slower models may finish after playback.'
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
  if (!ending) stream?.advance(time)
  const { pending } = practice
  const total = Number.isFinite(practiceAudio.duration) ? practiceAudio.duration : 0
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
  else practiceAudio.pause()
  updatePractice()
}
practiceAudio.onplay = practiceAudio.onpause = updatePractice
practiceAudio.onended = () => endPractice()

function enqueuePractice(session, { start, speaker, pcm }) {
  session.pending++
  session.queue = session.queue.then(async () => {
    if (session.failed) return
    const line = (await api.speech(pcm)).trim().replace(/\s+/g,' ')
    if (!line) return
    const name = aliases.get(speaker) || speaker
    helpdeskFinal(speaker === 'Customer' ? 'Them' : 'Me', name, start, start + pcm.length / 16000, line)
    $('text').value += '[' + timecode(start) + '] ' + name + ': ' + line + '\n'
    if (!aliases.size) savedTranscript = $('text').value
    updateCount()
  }).catch(err => {
    session.failed = true
    failure(err)
    endPractice()
  }).finally(() => { session.pending-- })
}

async function startPractice(id, name, number) {
  if (activity) return
  if (!data.settings.model || !tools.speech) {
    $('setup').click()
    return notify('Choose a multilingual Whisper model first.')
  }
  const session = practice = { pending: 0, queue: Promise.resolve() }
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
    session.url = URL.createObjectURL(new Blob([bytes],{type:'audio/wav'}))
    const offline = new OfflineAudioContext(2,1,16000)
    const buffer = await offline.decodeAudioData(bytes)
    session.stream = new PracticeStream(buffer, turn => enqueuePractice(session, turn))
    session.call = beginConversation('Sample · ' + name)
    session.call.live = true
    liveSession = true
    updateCount()
    helpdeskStart(['Me', 'Them'], 'Sample call · ' + name, { sample: true, number })
    practiceAudio.src = session.url
    await practiceAudio.play()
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
    if (session.call) session.call.live = false
    if (session.stream) liveSession = false
    if (session.url) URL.revokeObjectURL(session.url)
    practiceAudio.removeAttribute('src')
    practiceAudio.load()
    practice = null
    $('stop').disabled = false
    setActivity('')
    renderConversation()
    if (session.stream && !session.failed) notify('Sample transcription ready.')
  }
}
