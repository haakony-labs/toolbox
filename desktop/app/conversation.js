'use strict'
// Keep the editable text as the single source of truth for display and export.
const callAudio = $('playback')
const timeline = $('conversation')
let practiceExportable = false
let bundledTranscript = false, followDemo = false, importing = false, selectedTurn, renderedText, recordedFile
function renderSession() {
  const live = activity === 'transcribe'
  $('listen').classList.toggle('recording', live)
  $('sessionState').classList.toggle('recording', live)
  if (!activity && bundledTranscript) {
    $('sessionState').textContent = callAudio.ended ? 'Demo complete' : callAudio.paused ? 'Demo paused' : 'Playing demo'
  } else if (!live) $('sessionState').textContent = activity === 'import' ? 'Transcribing file' :
    activity === 'starting' ? 'Starting…' : canTranscribe() ? 'Ready' : checkingTools ? 'Checking…' : $('downloadRow').hidden ? 'Set up speech first' : 'Downloading'
  $('sessionState').classList.toggle('needed', !activity && !bundledTranscript && !checkingTools && !canTranscribe())
  renderSetup()
  renderSound()
}
const hasModel = () => !!(data.settings.model && tools.speech)
// A phone call transcribed by HelpDesk or ElevenLabs needs no model here.
const canTranscribe = () => hasModel() || wantsRoute()
// Instead of "Ready to transcribe" while there is no speech model: what is missing, and one button
// that gets it. A graphics card manages the large Turbo model; everything else does well with Small.
const firstModel = () => data.models.find(m => m.id === (data.compute?.devices.some(d => d.kind === 'gpu' && !d.issue) ? 'large-v3-turbo-q5_0' : 'small'))
function renderSetup() {
  const missing = !checkingTools && !hasModel(), first = firstModel()
  $('ready').hidden = missing && !canTranscribe()
  $('firstModel').hidden = !$('ready').hidden
  if ($('firstModel').hidden) return
  const noProgram = !tools.speech, loading = !$('downloadRow').hidden
  $('setupTitle').textContent = noProgram ? 'Whisper is missing' : loading ? 'Downloading the speech model…' : 'Set up speech first'
  $('setupText').textContent = noProgram ? $('cliStatus').textContent + ' Then press Check again.' :
    loading ? 'You can use the rest of Toolbox meanwhile.' :
    'Toolbox needs a speech model to turn what is said into text. It is downloaded once and runs on this PC. ' +
      (first.id === 'small' ? 'Small is a good start on most PCs.' : modelName(first.path) + ' is fast and accurate with the graphics card in this PC.')
  $('setupStart').textContent = noProgram ? 'Check again' : 'Download ' + modelName(first.path) + ' · ' + megabytes(first.size)
  $('setupStart').hidden = $('setupOther').hidden = loading
  $('setupProgress').hidden = $('setupCancel').hidden = !loading
}
$('setupStart').onclick = () => tools.speech ? downloadModel(firstModel().id) : checkTools()
$('setupCancel').onclick = () => api.cancelDownload()
$('setupOther').onclick = () => $('setup').click()
// Something was started that needs a model.
function setUpSpeech() {
  tab('transcripts')
  if ($('text').value || !$('text').hidden) openTranscript('')
  renderSetup()
  // HelpDesk transcribes phone calls, but this needs a model on the PC.
  if ($('firstModel').hidden) $('setup').click()
  else if (!$('setupStart').hidden) $('setupStart').focus()
  notify('A speech model is needed first.')
}
function resetConversation({ title, url, demo, file } = {}) {
  aliases.clear()
  callAudio.pause()
  recordedFile = file
  practiceExportable = activity === 'practice'
  bundledTranscript = !!demo && !importing
  $('chapters').hidden = !bundledTranscript
  renderedText = selectedTurn = null
  if (url) callAudio.src = url
  else callAudio.removeAttribute('src')
  callAudio.load()
  $('recordingName').textContent = title || ''
  $('recordingName').title = title || ''
  $('recordingKind').textContent = demo ? 'Synthetic · Norwegian' : ''
  $('rerun').hidden = !demo && !file
  $('player').hidden = !url
  followDemo = bundledTranscript
  renderChapters()
  $('text').hidden = true
  renderSession()
}
async function loadDemo(play = false) {
  const text = await api.sampleCall()
  if (openTranscript(text, { title:'Wattn · Norgespris', url:'samples/wattn/call.wav', demo:true })) {
    tab('transcripts')
    if (play) await callAudio.play()
    $('recordingName').title = 'Whisper Large v3 · WeSpeaker · Unedited transcript'
  }
}
$('guided').onclick = () => { $('practiceDialog').close(); return loadDemo(true) }
$('libraryLink').onclick = () => { $('savedCalls').scrollIntoView(); $('transcriptSearch').focus() }
$('editText').onclick = $('pasteText').onclick = () => {
  if (bundledTranscript && $('text').hidden) {
    callAudio.pause()
    followDemo = false
    renderChapters()
  }
  $('text').hidden = !$('text').hidden
  updateCount()
  if (!$('text').hidden) $('text').focus()
}
function turn(line) {
  const match = line.match(/^\[(\d+):(\d\d):(\d\d)\] ([^:\n]{1,50}): (.*)$/)
  if (!match) return { text: line }
  const [, h, m, s, name, text] = match
  return { name, text, seconds: h * 3600 + m * 60 + Number(s), time: (Number(h) ? h + ':' : '') + m + ':' + s }
}
function displayedText() {
  if (!bundledTranscript || !followDemo || !$('text').hidden) return $('text').value
  const lines = $('text').value.split('\n')
  const next = lines.findIndex(line => turn(line).seconds > callAudio.currentTime)
  return lines.slice(0, next < 0 ? lines.length : next).join('\n')
}
function renderChapters() {
  for (const chapter of $('chapters').children) {
    const active = followDemo ? chapter.dataset.second === selectedTurn?.dataset.time : !chapter.dataset.second
    chapter.setAttribute('aria-pressed', active)
  }
}
function advanceDemo(jump = false) {
  if (!bundledTranscript || !$('text').hidden || importing) return
  if (!jump && displayedText() === renderedText) return
  updateCount()
  followPlayback(true, jump)
}
for (const chapter of $('chapters').children) chapter.onclick = () => {
  callAudio.pause()
  followDemo = !!chapter.dataset.second
  callAudio.currentTime = Number(chapter.dataset.second)
  advanceDemo(true)
}
function followPlayback(scroll, seek = false) {
  if ($('player').hidden) return
  const current = Array.from(timeline.querySelectorAll('[data-time]')).findLast(el => Number(el.dataset.time) <= callAudio.currentTime)
  if (current === selectedTurn && !seek) return
  selectedTurn?.classList.remove('speaking')
  selectedTurn = current
  renderChapters()
  current?.classList.add('speaking')
  if (scroll && current) {
    const top = current.offsetTop
    if (top < timeline.scrollTop || top + current.offsetHeight > timeline.scrollTop + timeline.clientHeight)
      timeline.scrollTop = top - timeline.clientHeight * 0.35
  }
}
callAudio.onpause = callAudio.onended = renderSession
callAudio.onplay = () => {
  renderSession()
  if (!bundledTranscript) return
  if (!$('text').hidden) $('editText').click()
  if (!followDemo) {
    followDemo = true
    advanceDemo(true)
  }
}
callAudio.ontimeupdate = () => {
  if (callAudio.seeking) return
  if (bundledTranscript) advanceDemo()
  else followPlayback(!callAudio.paused)
}
callAudio.onseeked = () => {
  if (bundledTranscript) advanceDemo()
  else followPlayback(true, true)
}
function atEnd(node) { return node.scrollTop + node.clientHeight >= node.scrollHeight - 24 }
timeline.onscroll = () => { if (!timeline.hidden) $('latest').hidden = atEnd(timeline) }

const initialsOf = name => name.split(/\s+/).slice(0,2).map(s => s.charAt(0)).join('').toLocaleUpperCase()
function speakerLine(line, colors) {
  const { name, text, time, seconds } = turn(line)
  if (!name) return element('p', text, 'plain')
  if (!colors.has(name)) colors.set(name, colors.size)
  const row = element('div', '', 'turn tint' + (colors.get(name) % 4))
  row.dataset.time = seconds
  const display = bundledTranscript && name === 'Person 1' ? 'Wattn support' :
    bundledTranscript && name === 'Person 2' ? 'Customer' : name
  const avatar = element('span', initialsOf(display), 'avatar')
  const speaker = button(display, () => {
    $('rename').click()
    if ($('renameDialog').open) $('speaker').value = name
  })
  speaker.dataset.name = name
  speaker.title = 'Rename ' + name
  speaker.className = 'speakerName'
  const stamp = $('player').hidden ? element('span',time) : button(time, () => {
    callAudio.currentTime = seconds
    if (bundledTranscript) {
      followDemo = true
      advanceDemo(true)
    } else followPlayback(true, true)
    callAudio.play().catch(failure)
  })
  stamp.className = 'stamp'
  if (!$('player').hidden) stamp.title = 'Play from ' + time
  const copy = button('Copy', async () => { await api.copyText(line); notify('Line copied') })
  copy.className = 'quiet copyTurn'
  const head = element('div','','turnHead')
  head.append(speaker, stamp, copy)
  const body = element('div','','utterance')
  body.append(head, element('div', text))
  row.append(avatar, body)
  return row
}
// Live text: the sentences not finished yet, as turns after the finished ones. While the
// transcript is open for editing they are in the line below it instead.
const liveTurns = element('div', '', 'liveTurns')
liveTurns.setAttribute('aria-live', 'off')
function listeningHint(text) {
  if (liveSession) liveTurns.dataset.hint = text
  else delete liveTurns.dataset.hint
}
function showLive(rows) {
  $('draft').textContent = rows.map(({ name, line }) => name + ' · ' + line).join('\n')
  const follow = atEnd(timeline)
  if (!liveTurns.isConnected) timeline.append(liveTurns)
  const names = [...new Set(Array.from(timeline.querySelectorAll('.speakerName'), node => node.dataset.name))]
  liveTurns.replaceChildren(...rows.map(({ name, line, spoken }) => {
    if (!names.includes(name)) names.push(name)
    const row = element('div', '', 'turn live tint' + (names.indexOf(name) % 4))
    // The number of the sentence, while it is still being spoken.
    if (spoken !== undefined) row.dataset.spoken = spoken
    const head = element('div', '', 'turnHead')
    head.append(element('span', name, 'liveName'), element('span', 'Live', 'stamp'))
    const body = element('div', '', 'utterance')
    body.append(head, element('div', line))
    row.append(element('span', initialsOf(name), 'avatar'), body)
    return row
  }))
  if (follow) timeline.scrollTop = timeline.scrollHeight
  if (!timeline.hidden) $('latest').hidden = atEnd(timeline)
}
function renderConversation() {
  const value = displayedText()
  const editing = !$('text').hidden
  $('copyLine').hidden = !editing
  $('editText').lastChild.nodeValue = editing ? 'Done' : 'Edit'
  $('rename').disabled = !/^\[\d+:\d\d:\d\d\] [^:\n]{1,50}: /m.test(value) || (activity === 'transcribe' && !liveSession)
  $('welcome').hidden = !!value || editing || importing || activity === 'practice'
  // A sample call shows its first sentence while it is spoken, before there is any text.
  timeline.hidden = editing || (!value && !importing && activity !== 'practice')
  $('latest').hidden = true
  if (editing) return
  if (value !== renderedText) {
    const append = renderedText && renderedText.endsWith('\n') && value.startsWith(renderedText)
    const follow = atEnd(timeline)
    const colors = new Map()
    if (!append) timeline.replaceChildren()
    else for (const speaker of timeline.querySelectorAll('.speakerName')) {
      if (!colors.has(speaker.dataset.name)) colors.set(speaker.dataset.name,colors.size)
    }
    const lines = (append ? value.slice(renderedText.length) : value).split('\n').filter(Boolean)
    timeline.append(...lines.map(line => speakerLine(line, colors)), liveTurns)
    renderedText = value
    if (follow && (liveSession || importing || (bundledTranscript && followDemo)))
      timeline.scrollTop = timeline.scrollHeight
    followPlayback(false)
  }
  if (!timeline.hidden) $('latest').hidden = atEnd(timeline)
}

// Decode imported audio locally. Only one phrase at a time crosses the IPC bridge.
$('openAudio').onclick = () => $('audioFile').click()
$('audioFile').onchange = () => {
  const file = $('audioFile').files[0]
  $('audioFile').value = ''
  if (file) importCall(file)
}
$('rerun').onclick = () => importCall(recordedFile)
let stopDecoding
function stopImport() {
  importing = false
  stopDecoding?.()
  $('sessionState').textContent = 'Finishing phrase…'
  $('stop').disabled = true
}
// The sound of a file, or null when Stop was pressed. The web view never answers for an empty file.
async function decode(bytes, name) {
  if (!bytes.byteLength) throw Error('“' + name + '” is empty.')
  const stopped = new Promise(resolve => { stopDecoding = () => resolve(null) })
  try {
    return await Promise.race([new OfflineAudioContext(1, 1, 16000).decodeAudioData(bytes), stopped])
  } catch {
    throw Error('Toolbox found no sound it can read in “' + name + '”.')
  } finally { stopDecoding = null }
}
async function importCall(file) {
  if (activity) return
  if (!hasModel()) return setUpSpeech()
  if (file && file.size > 128 * 1024 * 1024) return notify('Choose an audio clip under 128 MB.')
  importing = true
  setActivity('import')
  callAudio.pause()
  try {
    const bytes = file ? await file.arrayBuffer() : await api.sampleAudio()
    const buffer = await decode(bytes, file ? file.name : 'Wattn · Norgespris')
    if (!buffer) return
    const audio = new Float32Array(buffer.length)
    for (let c = 0; c < buffer.numberOfChannels; c++) {
      const channel = buffer.getChannelData(c)
      for (let i = 0; i < channel.length; i++) audio[i] += channel[i] / buffer.numberOfChannels
    }
    await api.speech()
    if (!importing) return
    beginConversation(file ? file.name : 'Wattn · Norgespris', file ? { title:file.name, file, url:URL.createObjectURL(file) } :
      { title:'Wattn · Norgespris', url:'samples/wattn/call.wav', demo:true })
    updateCount()
    for (const { start, samples:[samples] } of audioPhrases(audio)) {
      if (!importing) break
      if (samples.length < 4000) continue
      $('sessionState').textContent = 'Transcribing · ' + Math.floor(start * 100 / audio.length) + '%'
      const line = (await api.speech(samples)).trim().replace(/\s+/g, ' ')
      if (!line) continue
      const id = data.settings.speakers ? await api.identify('Them',samples) : 'Speaker'
      $('text').value += '[' + timecode(start / 16000) + '] ' + (aliases.get(id) || id) + ': ' + line + '\n'
      updateCount()
    }
    notify(!importing ? 'Stopped transcription' : $('text').value ? 'Transcript ready to review' : 'No speech detected.')
  } catch (err) {
    failure(err)
  } finally {
    importing = false
    await api.finishText().catch(failure)
    $('stop').disabled = false
    setActivity('')
    renderConversation()
  }
}

const icons = {
  wave:'M3 10v4m4-9v14m5-16v18m5-14v10m4-7v4',
  copy:'M9 9h12v12H9zM5 15H3V3h12v2',
  edit:'M3 21l5-1 13-13-4-4L4 16zM14 6l4 4',
  folder:'M2 6a2 2 0 0 1 2-2h5l3 3h8a2 2 0 0 1 2 2v10H2zM2 10h20',
  open:'M4 15v5h16v-5M12 16V3M6 9l6-6 6 6',
  play:'M7 4v16l13-8z',
  save:'M4 3h13l4 4v14H3V3h1Zm3 0v6h9V3M8 21v-7h8v7',
  headset:'M3 16v-5a9 9 0 0 1 18 0v6a5 5 0 0 1-5 5h-3M3 12h4v6H3zm14 0h4v6h-4z',
  settings:'M3 7h4m6 0h8M3 17h8m6 0h4M7 7a3 3 0 1 0 6 0 3 3 0 0 0-6 0M11 17a3 3 0 1 0 6 0 3 3 0 0 0-6 0',
  keys:'M2 5h20v14H2zM6 9h.1M10 9h.1M14 9h.1M18 9h.1M6 12h.1M10 12h.1M14 12h.1M18 12h.1M8 15h8',
  clip:'M8 5H5v16h14V5h-3M8 3h8v5H8zM9 12h6M9 16h4',
  camera:'M3 7h4l2-3h6l2 3h4v13H3zM8.5 13a3.5 3.5 0 1 0 7 0 3.5 3.5 0 0 0-7 0',
  plus:'M12 4v16M4 12h16'
}
for (const node of document.querySelectorAll('[data-icon]')) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg','svg')
  const path = document.createElementNS(svg.namespaceURI,'path')
  svg.setAttribute('viewBox','0 0 24 24')
  svg.setAttribute('aria-hidden','true')
  path.setAttribute('d', icons[node.dataset.icon])
  svg.append(path)
  node.prepend(svg)
}
