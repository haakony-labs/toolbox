'use strict'
const aliases = new Map()
api.speechWarningEvent(notify)
$('latest').onclick = () => {
  const node = $('text').hidden ? $('conversation') : $('text')
  node.scrollTo({ top: node.scrollHeight, behavior: 'smooth' })
}
$('text').onscroll = () => {
  const text = $('text')
  $('latest').hidden = text.scrollTop + text.clientHeight >= text.scrollHeight - 24
}
$('copyLine').onclick = async () => {
  const text = $('text')
  const line = text.value.slice(text.value.lastIndexOf('\n', text.selectionStart - 1) + 1).split('\n')[0]
  if (line) { await api.copyText(line); notify('Line copied') }
}
let stopSpeech, splitSpeech, savedTranscript = '', liveSession = false
window.addEventListener('beforeunload', event => {
  if ($('folderDialog').open || $('snippetDialog').open || unsavedCalls().length) {
    event.preventDefault()
    event.returnValue = false
  }
})

function updateCount() {
  const count = spokenText(displayedText()).replace(/^\[\d+:\d\d:\d\d\] [^:\n]{1,50}: /gm,'').match(/\S+/g)?.length || 0
  renderConversation()
  renderCalls()
  $('wordCount').textContent = count + (count === 1 ? ' word' : ' words') + (unsavedCall(shownCall) ? ' · Not saved' : '')
}
function openTranscript(text, options = {}) {
  if (activity) return stopFirst()
  beginConversation(options.title || 'New transcript', options)
  $('text').value = savedTranscript = text
  $('text').scrollTop = 0
  document.querySelector('main').scrollTop = 0
  updateCount()
  $('conversation').scrollTop = 0
  return true
}
// During a live session New starts the next call without stopping transcription.
$('newText').onclick = () => inDemo() ? notify('Stop the demo conversation first.') : activity === 'transcribe' ? splitSpeech?.() : openTranscript('')
$('text').oninput = updateCount
$('rename').onclick = () => {
  const names = [...new Set(Array.from($('text').value.matchAll(/^\[\d+:\d\d:\d\d\] ([^:\n]{1,50}): /gm), m => m[1]))]
  if (!names.length) return notify('No labelled speakers in this transcript.')
  $('speaker').replaceChildren(...names.map(name => new Option(name,name)))
  $('newName').value = ''
  $('renameDialog').showModal()
  $('newName').focus()
}
$('cancelRename').onclick = () => $('renameDialog').close()
$('renameForm').onsubmit = async e => {
  e.preventDefault()
  const name = $('newName').value.trim()
  if (!name) return
  const oldName = $('speaker').value
  if (activity === 'transcribe' || activity === 'practice') helpdeskRename(oldName, name)
  for (const [id, alias] of aliases) if (alias === oldName) aliases.set(id, name)
  aliases.set(oldName, name)
  $('text').value = $('text').value.replace(/^(\[\d+:\d\d:\d\d\] )([^:\n]{1,50}): /gm,
    (all, time, old) => old === $('speaker').value ? time + name + ': ' : all)
  $('renameDialog').close()
  updateCount()
  if (activity === 'transcribe' && liveSession && $('saveLive').checked) {
    const saved = $('text').value
    await api.replaceTranscript(saved)
    savedTranscript = saved
    updateCount()
  }
}
function timecode(seconds) {
  return [seconds / 3600, seconds / 60 % 60, seconds % 60].map(n => String(Math.floor(n)).padStart(2,'0')).join(':')
}
function echo(mic, system) {
  const words = text => text.toLowerCase().match(/[\p{L}\p{N}]+/gu) || []
  const local = words(mic)
  const remote = words(system)
  let overlap = 0
  for (const word of local) {
    const index = remote.indexOf(word)
    if (index !== -1) { overlap++; remote.splice(index, 1) }
  }
  return local.length >= 2 && overlap >= local.length * 0.6
}

// Record the same opted-in inputs that feed Whisper, with no playback through local speakers.
async function keepAudio(sound, fail) {
  if (sound.native) {
    await api.listenRecord(true)
    return () => api.listenRecord(false)
  }
  const mix = sound.context.createMediaStreamDestination()
  for (const {source} of sound.sources) source.connect(mix)
  const recording = new MediaRecorder(mix.stream, { mimeType: 'audio/webm;codecs=opus' })
  let writes = Promise.resolve()
  recording.ondataavailable = event => {
    if (event.data.size) writes = writes
      .then(async () => api.appendAudio(new Uint8Array(await event.data.arrayBuffer())))
      .catch(fail)
  }
  recording.onerror = e => fail(e.error)
  await api.beginAudio()
  const stopped = new Promise(resolve => { recording.onstop = resolve })
  recording.start(1000)
  return async () => {
    if (recording.state !== 'inactive') recording.stop()
    await stopped
    await writes
    release(mix.stream)
  }
}
$('saveAudio').onchange = () => {
  if ($('saveAudio').checked) {
    $('saveLive').checked = true
    notify('Audio and text will be saved for this session.')
  }
}
// Which sound is transcribed stays as it was chosen last.
const chosenSound = JSON.parse(localStorage.getItem('sound') || 'null')
if (chosenSound) {
  $('speechMic').checked = !!chosenSound.mic
  $('speechComputer').checked = !!chosenSound.computer
}
$('speechMic').onchange = $('speechComputer').onchange = () => {
  localStorage.setItem('sound', JSON.stringify({ mic: $('speechMic').checked, computer: $('speechComputer').checked }))
  renderSound()
}
$('hearCaller').onclick = () => {
  $('speechComputer').checked = true
  $('speechComputer').onchange()
  notify('Computer sound is on: the caller is transcribed too.')
}
// A phone call for HelpDesk with only one side of it chosen: say so before it starts, not after.
function renderSound() {
  const call = !!data?.helpdesk?.enabled && callMode === 'call' && !inDemo() && (data.mac || !data.settings.phone)
  const mic = $('speechMic').checked, computer = $('speechComputer').checked
  $('soundHint').hidden = !call || mic === computer || activity === 'practice' || activity === 'import'
  $('soundHintText').textContent = mic ? 'Only you are heard. The caller comes through the computer sound.' : 'Only the caller is heard. Turn on Microphone to be heard too.'
  $('hearCaller').hidden = !mic || !!activity
}
$('saveLive').addEventListener('change', () => {
  if (!$('saveLive').checked) $('saveAudio').checked = false
})

// `demo` is HelpDesk's demo conversation (demo.js): only the microphone, always in HelpDesk, never
// split into several calls and never saved by itself.
async function listen(demo = false) {
  if (activity === 'practice') return endPractice()
  if (stopSpeech) return stopSpeech()
  if (activity) return
  // A phone call transcribed by HelpDesk or ElevenLabs needs no model here.
  if (!demo && !canTranscribe()) return setUpSpeech()
  const phone = !data.mac && data.settings.phone
  if (!demo && !phone && !$('speechMic').checked && !$('speechComputer').checked) return notify('Turn on Microphone, Computer sound or both first.')
  if (!demo && !phone && !api.native && data.mac && $('speechComputer').checked && !data.settings.output &&
      !confirm('Choose a screen to share system audio. Toolbox will immediately stop the video track and transcribe audio only.')) return
  $('playback').pause()
  setActivity('starting')
  const saveAudio = !demo && $('saveAudio').checked
  const live = !demo && ($('saveLive').checked || saveAudio)
  let sound, finishAudio, call, problem = 'failed'
  function fail(err) {
    failure(err)
    stopSpeech?.()
  }
  try {
    if (demo) await api.helpdeskDemo(true)
    await openRoute()
    problem = 'no_model'
    if (route?.error && (!data.settings.model || !tools.speech))
      throw Error(route.error + ' There is no speech model on this PC to use instead.')
    if (!demo) await api.speech()
    const labels = demo ? ['Me'] : phone ? ['Me', 'Them'] : [$('speechMic').checked && 'Me', $('speechComputer').checked && 'Them'].filter(Boolean)
    problem = 'no_microphone'
    sound = api.native ? await nativeInputs(labels, phone, fail)
      : phone ? await inputs(true, true, fail, 16000, undefined, phone)
      : await inputs($('speechMic').checked, $('speechComputer').checked, fail, 16000)
    problem = 'failed'
    const {context, sources} = sound
    if (!sound.native) await context.audioWorklet.addModule('audio-worklet.js')
    const heading = () => 'Transcript ' + new Date().toLocaleString() + '\n\n'
    let header = heading()
    let file = live ? await api.startText(header) : ''
    if (saveAudio) finishAudio = await keepAudio(sound, fail)
    const name = () => demo ? 'Demo conversation' : !phone && !data.helpdesk?.enabled ? 'Live transcript' : callMode === 'meeting' ? 'Meeting' : 'Phone call'
    call = beginConversation(name())
    call.live = true
    call.file = file
    $('text').value = header
    // Nothing to lose in a demo: it doesn't count as unsaved, but Save still works.
    if (demo) practiceExportable = true
    savedTranscript = live || demo ? header : ''
    liveSession = true
    updateCount()
    const device = phone ? phone.label : sources.map(s => s.label === 'Me' ? 'Microphone' : 'Computer sound').join(' + ')
    helpdeskStart(sources.map(s => s.label), device, demo ? { demo: true, lang: 'no' } : undefined)
    // HelpDesk presents itself while the model loads. What is said meanwhile waits in nativeInputs.
    if (demo) await api.speech()
    if (!route && wantsRoute()) openRoute().catch(failure)  // Switched to Phone call while starting.
    let queue = Promise.resolve(), stopping = false, pending = 0, drafting = false, revision = 0
    // Sentence numbers tie live text to its final line. Finished sentences stay shown until their line lands.
    // newest is the latest audio of the phrase under way, waiting for the live model to be free.
    let phrase = 0, finalized = -1, liveText = [], newest = null
    const correcting = new Map()
    // Times are counted from the start of the current conversation; a new call restarts them.
    let callStart = 0, heard = 0, lastLineEnd = null
    // Adds a line to the saved transcript. A full disk or a folder that went away stops neither the
    // call nor the text on the screen: the file is written again as a whole with the next line.
    let behind = false
    async function keepText(entry) {
      const saved = $('text').value
      try {
        if (!file) call.file = file = await api.startText(saved)
        else if (behind) await api.replaceTranscript(saved)
        else await api.addLine(entry).catch(() => api.replaceTranscript(saved))
        savedTranscript = saved
        if (behind) notify('This transcript is saved again.')
        behind = false
      } catch (error) {
        if (!behind) failure('This transcript is not being saved now. ' + error.message + '. The transcription goes on, and Toolbox keeps trying.')
        behind = true
      }
    }
    async function nextCall(at) {
      helpdeskEnd()
      await finishAudio?.()
      finishAudio = null
      header = heading()
      behind = false
      if (live) file = await api.splitText(header).catch(() => '')
      if (saveAudio && file) finishAudio = await keepAudio(sound, fail)
      call.live = false
      call = beginConversation(name())
      call.live = true
      call.file = file
      $('text').value = header
      savedTranscript = file ? header : ''
      callStart = at
      lastLineEnd = null
      updateCount()
      renderCalls()
      helpdeskStart(sources.map(s => s.label), device)
    }
    // Nothing heard for a while is worth saying: the wrong microphone looks just like silence.
    listeningHint('Listening… The words show here as people speak.')
    let quiet = setTimeout(() => listeningHint('Nothing heard yet. Check the volume, and which microphone is chosen in Settings under Speech.'), 15_000)
    splitSpeech = () => {
      if (stopping) return
      queue = queue.then(() => nextCall(heard)).catch(fail)
      notify('New conversation started')
    }
    const node = sound.native ? null : new AudioWorkletNode(context, 'chunks', {
      numberOfInputs: sources.length, channelCount: 1, channelCountMode: 'explicit',
      processorOptions: { drafts: data.settings.drafts }
    })
    function showDraft() {
      const row = ({ side, line }, spoken) => ({ name: aliases.get(side) || side, line, spoken })
      showLive([...correcting.values()].flat().map(r => row(r)).concat(liveText.map(r => row(r, phrase))))
    }
    // Shows who is talking before there are words, and keeps the words there are.
    function hearing(samples) {
      const heard = samples.map(({ peak }, i) => peak > 0.01 && sources[i].label).filter(Boolean)
      const silent = heard.filter(side => !liveText.some(row => row.side === side))
      if (!silent.length) return
      liveText = liveText.concat(silent.map(side => ({ side, line: '…' })))
      showDraft()
    }
    function clearDraft() {
      revision++
      liveText = []
      newest = null
      showDraft()
      if (drafting) api.cancelDraft()
    }
    const rows = lines => Object.entries(lines).map(([side, { line }]) => ({ side, line }))
    async function recognize(samples, mode, version) {
      const lines = {}
      for (const [index, audio] of samples.entries()) {
        if (mode === 'draft' && (stopping || revision !== version)) return {}
        // A live phrase from the Rust build carries its peak instead of samples.
        const loud = audio.peak !== undefined ? audio.peak > 0.01 : audio.some(v => Math.abs(v) > 0.01)
        if (audio.length < 4000 || !loud) continue
        const line = (await api.speech(audio, mode === 'draft' || mode)).trim().replace(/\s+/g, ' ')
        if (line && !/^(thanks? for watching|thank you|takk for at du så på|please subscribe|\[silence\]|(undertekst(er)?|teksting|tekstet) av .*)[.! ]*$/i.test(line))
          lines[sources[index].label] = { line, audio }
      }
      if (lines.Me && lines.Them && echo(lines.Me.line, lines.Them.line)) delete lines.Me
      return lines
    }
    async function preview(samples, version, n) {
      drafting = true
      try {
        const lines = await recognize(samples, 'draft', version)
        if (revision !== version || stopping || !Object.keys(lines).length) return
        liveText = rows(lines)
        showDraft()
        for (const { side, line } of liveText) helpdeskDraft(side, line, n)
      } finally { drafting = false }
    }
    // One live pass at a time, always on the newest audio: a slow one is followed at once by the
    // words spoken meanwhile. With one model for both, finished sentences go first.
    function livePass() {
      if (!newest || stopping || drafting || (pending && !data.accurate)) return
      const samples = newest
      newest = null
      preview(samples, revision, phrase).catch(failure).finally(livePass)
    }
    // With a model for finished lines, the live model gives the whole sentence at once while that one corrects it.
    async function quick(samples, n) {
      const lines = rows(await recognize(samples, 'quick'))
      if (n <= finalized || !lines.length) return
      correcting.set(n, lines)
      showDraft()
      for (const { side, line } of lines) helpdeskDraft(side, line, n)
    }
    async function processPair(start, samples, n) {
      const lines = await recognize(samples, false)
      const pause = !demo && data.settings.splitAfter
      if (pause && lastLineEnd !== null && Object.keys(lines).length && (start - lastLineEnd) / 16000 >= pause)
        await nextCall(start)
      const text = $('text')
      for (const [side, {line, audio}] of Object.entries(lines)) {
        const id = await api.identify(side, audio)
        const position = text.scrollTop
        const bottom = position + text.clientHeight >= text.scrollHeight - 24
        const entry = '[' + timecode((start - callStart) / 16000) + '] ' + (aliases.get(id) || id) + ': ' + line + '\n'
        text.value += entry
        text.scrollTop = bottom ? text.scrollHeight : position
        helpdeskFinal(side, aliases.get(id) || id, (start - callStart) / 16000, (start + audio.length - callStart) / 16000, line, n)
        lastLineEnd = start + audio.length
        if (live) await keepText(entry)
        if (demo) savedTranscript = text.value
        updateCount()
      }
      finalized = n
      correcting.delete(n)
      showDraft()
    }
    function showQueue() {
      const info = $('speechInfo')
      if (!pending || (!stopping && pending < 2)) renderTools()
      else info.textContent = (stopping ? 'Finishing' : 'Transcribing') + ' · ' + pending +
        (pending === 1 ? ' phrase left' : ' phrases left')
    }
    let done
    const flushed = new Promise(resolve => { done = resolve })
    function receive(packet) {
      if (!packet) return done()
      const { samples, start, draft } = packet
      if (quiet && samples.some(({ peak }) => peak === undefined || peak > 0.01)) {
        clearTimeout(quiet)
        quiet = null
        listeningHint('Listening… The words show here as people speak.')
      }
      heard = Math.max(heard, start + samples[0].length)
      if (draft) {
        if (stopping) return
        if (sound.native) hearing(samples)
        // The first second is too little for words. Audio that leaves the PC goes once a second.
        const seconds = samples[0].length / 16000
        if (seconds < 1 || (route && !route.error && seconds % 1 > 0.25)) return
        newest = samples
        livePass()
        return
      }
      const n = phrase++
      const words = liveText.filter(({ line }) => line !== '…')
      if (words.length) correcting.set(n, words)
      clearDraft()
      if (data.accurate) quick(samples, n).catch(() => {})
      queue = queue.then(() => processPair(start, samples, n)).catch(fail).finally(() => { pending--; showQueue(); livePass() })
      pending++
      showQueue()
      if (pending > 12) fail(Error('Whisper fell behind. Finishing with the audio collected so far.'))
    }
    if (node) {
      node.port.onmessage = ({ data: packet }) => receive(packet)
      sources.forEach(({source}, index) => source.connect(node, 0, index))
      node.connect(context.destination)
    } else sound.listen(receive)
    stopSpeech = async () => {
      if (stopping) return
      stopping = true
      clearTimeout(quiet)
      listeningHint('')
      clearInterval(clockTimer)
      $('sessionState').textContent = 'Finishing…'
      if (demo) {
        setDemoStage('stopping')
        demoWanted = false
      }
      $('rename').disabled = true
      $('listen').disabled = $('stop').disabled = true
      $('listen').textContent = 'Finishing…'
      showQueue()
      try {
        clearDraft()
        if (node) {
          for (const {source} of sources) source.disconnect(node)
          node.port.postMessage('flush')
        } else sound.flush().catch(failure)
        await flushed
        node?.disconnect()
        await finishAudio?.()
        await sound.close()
        await queue
      } finally {
        correcting.clear()
        clearDraft()
        helpdeskEnd()
        await closeRoute()
        await api.finishText()
        call.live = false
        splitSpeech = null
        renderCalls()
        liveSession = false
        if (!demo) {
          $('saveAudio').checked = data.settings.saveSound
          $('saveLive').checked = data.settings.saveLive || data.settings.saveSound
        }
        stopSpeech = null
        $('stop').disabled = false
        setActivity('')
        if (demo) demoEnded()
        renderConversation()
        refreshLibrary()
      }
    }
    setActivity('transcribe')
    if (demo) demoStarted()
  } catch (err) {
    listeningHint('')
    helpdeskEnd()
    await closeRoute().catch(() => {})
    if (call) call.live = false
    splitSpeech = null
    await finishAudio?.()
    await sound?.close()
    await api.finishText()
    liveSession = false
    setActivity('')
    failure(err)
    if (demo) demoEnded(problem)
  }
}
$('listen').onclick = () => listen()
$('copyText').onclick = async () => {
  if (!$('text').value) return notify('The transcript is empty.')
  await api.copyText(displayedText())
  notify('Transcript copied')
}
$('saveText').onclick = async () => {
  if (!$('text').value) return notify('The transcript is empty.')
  if (!practiceExportable && savedTranscript === $('text').value) return notify('Already saved')
  await saveCall(shownCall)
  notify('Transcript saved')
  refreshLibrary()
}
