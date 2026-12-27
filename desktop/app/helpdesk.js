'use strict'
// HelpDesk in the renderer: the switch that turns it on, connecting this PC, call events, the panel
// beside the transcript and the settings page. Everything marked data-helpdesk is hidden while the
// switch is off. Events are fire-and-forget, so transcription carries on locally when the link is down.
let linkStatus = { state: 'off' }, linkCall = false, phraseNumber = 0, shownBase
// Connecting: the code to approve in the browser, whether Connect is waiting for an answer, why it
// failed, whether the link has gone down since it last worked, and whether a call has said so.
let pairingCode = null, asking = false, linkProblem = '', linkDown = false, toldOffline = false
// Filled in until this PC has been connected once.
const suggestedAddress = 'helpdesk.minihost.no'
// Phone call or meeting: a meeting is transcribed here but nothing about it goes to HelpDesk, not
// even that it started. Remembered between starts, switchable any time.
let callMode = localStorage.getItem('callMode') === 'meeting' ? 'meeting' : 'call', lastStart = null
const channelOf = side => side === 'Me' ? 'agent' : 'caller'

// Where a phone call is transcribed: null for this PC, else what the Rust side opened
// ({ engine, label, model, error }). An error means this PC has taken over for now.
let route = null
const engineNames = { server: 'HelpDesk server', elevenlabs: 'ElevenLabs' }
const engineText = { server: 'the HelpDesk server', elevenlabs: 'ElevenLabs' }
const engineOf = () => data?.settings.speechEngine in engineNames ? data.settings.speechEngine : ''
// A meeting is never sent, and neither are practice calls and files, which don't ask for a route.
const wantsRoute = () => !!(api.native && engineOf() && (callMode === 'call' || inDemo()) && signedIn())
async function openRoute() {
  route = wantsRoute() ? await api.speechRoute(true) : null
  if (route?.error) notify('Transcribing on this PC: ' + route.error, 8000)
  renderTools()
}
function closeRoute() {
  route = null
  renderTools()
  return api.native ? api.speechRoute(false) : Promise.resolve()
}
if (api.native) api.speechRouteEvent(state => {
  if (!route) return
  route = state
  renderTools()
  notify(state.error ? 'Transcribing on this PC for now: ' + state.error : state.label + ' is transcribing again', 6000)
})
function routeText() {
  if (!route) return wantsRoute() ? 'Phone calls: ' + engineNames[engineOf()] + (engineOf() === 'elevenlabs' ? ' through HelpDesk' : '') : ''
  if (route.error) return 'This PC for now · ' + route.label + ' is not answering'
  return 'Audio goes to ' + route.label + (route.model ? ' · ' + route.model : '')
}

function helpdeskSend(kind, payload) {
  return api.helpdesk(kind, payload).then(renderLink).catch(() => {})
}
// `caller` is only for sample calls, { sample: true, number }, the made-up number of a demo customer,
// and for the demo conversation, { demo: true, lang }, which goes to HelpDesk in either mode.
function helpdeskStart(labels, device, caller) {
  lastStart = { labels, device, caller }
  linkCall = signedIn() && linkStatus.state !== 'off' && (callMode === 'call' || !!caller?.demo)
  if (callMode === 'call' && !toldOffline && ['new', 'refused', 'offline'].includes(linkStage())) {
    toldOffline = true
    notify('HelpDesk is offline. This call is transcribed here' + (linkCall ? ' and sent when HelpDesk is back.' : ' only.'), 8000)
  }
  if (linkCall) helpdeskSend('start', { lang: data.settings.language, channels: [...new Set(labels.map(channelOf))], device, ...caller })
}
function setCallMode(mode) {
  if (mode === callMode) return
  callMode = mode
  localStorage.setItem('callMode', mode)
  // Switching mid-transcription takes effect at once: a meeting ends the HelpDesk call, a phone
  // call starts one from here on.
  if (mode === 'meeting') {
    // At once and always, so a session that is just starting can't open it either.
    closeRoute().catch(failure)
    helpdeskEnd()
    stopDemo()
  } else joinCall()
  renderTools()
  renderLink()
  notify(mode === 'meeting' ? 'Meeting: nothing is sent to HelpDesk' : 'Phone call: the transcript goes to HelpDesk')
}
// Sends what is being transcribed from here on, after a switch to Phone call or a sign-in half way through.
function joinCall() {
  if (!liveSession || !lastStart || linkCall || callMode !== 'call' || !signedIn()) return
  if (activity === 'transcribe') openRoute().catch(failure)
  helpdeskStart(lastStart.labels, lastStart.device, lastStart.caller)
}
for (const choice of $('callMode').querySelectorAll('button')) choice.onclick = () => setCallMode(choice.dataset.mode)
$('callMode').onkeydown = event => {
  if (!/^Arrow/.test(event.key)) return
  event.preventDefault()
  setCallMode(callMode === 'call' ? 'meeting' : 'call')
  $('callMode').querySelector('[aria-checked=true]').focus()
}
// One id per sentence and side, so HelpDesk replaces exactly that sentence's live text with its final line.
const phraseId = (side, n) => 'p' + n + (side === 'Me' ? 'a' : 'c')
function helpdeskDraft(side, text, n) {
  if (linkCall) helpdeskSend('draft', { id: phraseId(side, n), channel: channelOf(side), text })
}
function helpdeskFinal(side, speaker, t0, t1, text, n = 'x' + ++phraseNumber) {
  if (linkCall) helpdeskSend('final', { id: phraseId(side, n), channel: channelOf(side), speaker, t0, t1, text })
}
function helpdeskRename(from, to) { if (linkCall) helpdeskSend('rename', { from, to }) }
function helpdeskEnd() {
  if (!liveSession) lastStart = null
  if (!linkCall) return
  linkCall = false
  return helpdeskSend('end')
}

// Where this PC stands with HelpDesk, in the order a new agent meets them.
const signedIn = () => !!(data?.helpdesk?.enabled && data.helpdesk.url && data.helpdesk.token)
function linkStage() {
  if (!data?.helpdesk?.enabled) return 'off'
  if (pairingCode) return 'pairing'
  if (asking) return 'connecting'
  if (!signedIn()) return 'new'
  if (linkStatus.refused) return 'refused'
  if (linkStatus.state === 'connected') return 'connected'
  return linkDown ? 'offline' : 'connecting'
}
const stageWords = { off: '', new: 'Offline', refused: 'Offline', offline: 'Offline', pairing: 'Waiting', connecting: 'Connecting', connected: 'Connected' }
const hostOf = base => base.replace(/^https?:\/\//, '')
function agentName() {
  const { agent, name } = data.helpdesk, now = linkStatus.agent || agent
  return name && now === agent ? name : now || 'your HelpDesk user'
}

function renderLink(status = linkStatus) {
  // Answers and events cross on their way here: an older status never replaces a newer one.
  if (status.revision < linkStatus.revision) status = linkStatus
  const wasRefused = linkStatus.refused
  linkStatus = status
  if (status.state === 'disconnected') linkDown = true
  else if (status.state !== 'connecting') linkDown = false
  const stage = linkStage()
  watchDemoLink(status.state === 'connected')
  document.body.classList.toggle('helpdeskOff', stage === 'off')
  if (status.refused && !wasRefused && stage === 'refused') notify('HelpDesk signed this PC out. Press Connect to sign in again.', 8000)
  if (stage === 'connected') {
    linkProblem = ''
    toldOffline = false
  }
  for (const chip of [$('helpdeskChip'), $('linkChip')]) {
    chip.textContent = stageWords[stage]
    chip.dataset.state = stage
  }
  for (const choice of $('callMode').querySelectorAll('button')) {
    choice.setAttribute('aria-checked', String(choice.dataset.mode === callMode))
    choice.tabIndex = choice.dataset.mode === callMode ? 0 : -1
  }
  if (stage === 'off') return
  renderPanel(stage)
  renderConnection(stage)
  renderEngines()
}
// The panel beside the transcript: what to do next, never more than the stage needs.
function renderPanel(stage) {
  const { call, screen, paused, pending } = linkStatus, demo = inDemo(), meeting = callMode === 'meeting' && !demo
  const later = 'Calls are transcribed here' + (meeting ? '.' : ' and sent when HelpDesk is back.')
  const [title, text] = {
    new: ['This PC is not connected', 'Connect it to get answers in HelpDesk while you talk. Until then, calls are only transcribed here.'],
    refused: ['You have been signed out', 'Sign in again to get answers in HelpDesk. Calls are transcribed here' + (meeting ? '.' : ' and sent once you have signed in.')],
    pairing: ['Approve this PC in your browser', 'Sign in if HelpDesk asks, check that the page shows this code, and approve.'],
    connecting: ['Connecting to HelpDesk…', ''],
    offline: ['HelpDesk is not answering', 'Toolbox keeps trying. ' + later],
    connected: demo ? ['Demo conversation', 'Toolbox is listening to your microphone. HelpDesk gets the words and answers aloud. Press Stop to end it.']
      : call ? ['This call is in HelpDesk', 'Answers, solutions and chat are there.']
      : meeting ? ['Meeting', 'Nothing is sent. Choose Phone call above to use HelpDesk.']
      : ['Ready for a call', 'Start transcription when you take a call. It shows up in HelpDesk as you talk.']
  }[stage]
  $('panelTitle').textContent = title
  $('panelTitle').title = call || ''
  $('panelText').textContent = text
  $('panelText').hidden = !text
  const problem = stage === 'connected' ? linkStatus.error : linkProblem
  $('panelProblem').textContent = problem
  $('panelProblem').hidden = !problem || stage === 'pairing' || stage === 'connecting'
  $('panelCode').value = pairingCode?.code || ''
  $('panelCode').hidden = $('panelCancel').hidden = stage !== 'pairing'
  $('panelPage').hidden = stage !== 'pairing' || !api.native
  $('panelConnect').hidden = stage !== 'new' && stage !== 'refused'
  $('panelRetry').hidden = stage !== 'offline' || !api.native
  $('helpdeskOpen').hidden = stage !== 'connected'
  $('helpdeskOpen').textContent = call ? 'Open this call' : screen ? 'Open the last call' : 'Open HelpDesk'
  $('pauseRow').hidden = stage !== 'connected' || !call || demo
  $('pauseAI').checked = !!paused
  $('helpdeskPaused').hidden = !paused || stage !== 'connected'
  $('panelPrivacy').hidden = !['connected', 'offline'].includes(stage) || meeting
  $('panelRetry').title = pending ? pending + ' messages wait to be sent' : ''
}
// The settings page: one line that says where things stand, and only the controls that help.
function renderConnection(stage) {
  const hd = data.helpdesk, host = hostOf(hd.base)
  const [title, text] = {
    new: ['This PC is not connected', 'Press Connect below. HelpDesk opens in your browser, where you sign in and approve this PC. You do this once.'],
    refused: ['You have been signed out', 'HelpDesk no longer accepts this PC. Press Connect below to sign in again.'],
    pairing: ['Approve this PC in your browser', 'Sign in if HelpDesk asks, check that the page shows the code below, and approve.'],
    connecting: ['Connecting to HelpDesk…', asking ? '' : host],
    offline: ['HelpDesk is not answering', host + ' · Toolbox keeps trying. Check your network, or the address below.'],
    connected: ['Signed in as ' + agentName(), host]
  }[stage]
  $('linkTitle').textContent = title
  $('linkText').textContent = text
  $('linkOpen').hidden = stage !== 'connected'
  $('linkRetry').hidden = stage !== 'offline' || !api.native
  $('helpdeskForget').hidden = !hd.token || !['connected', 'offline', 'connecting'].includes(stage) || asking
  $('helpdeskPairRow').hidden = stage !== 'pairing'
  $('linkPage').hidden = !api.native
  $('helpdeskCode').value = pairingCode?.code || ''
  $('addressRow').hidden = !['new', 'refused', 'offline'].includes(stage)
  const problem = stage === 'connected' ? linkStatus.error : linkProblem
  $('linkProblem').textContent = problem
  $('linkProblem').hidden = !problem || stage === 'pairing' || stage === 'connecting'
  $('helpdeskWarning').textContent = hd.warning
  $('helpdeskWarning').hidden = !hd.warning || !hd.token
  $('keyringWarning').hidden = !hd.token || hd.tokenMode === 'keyring'
}
api.helpdeskEvent(renderLink)
$('helpdeskOpen').onclick = $('linkOpen').onclick = () => api.helpdeskOpen().catch(failure)
$('pauseAI').onchange = () => helpdeskSend('pause', { on: $('pauseAI').checked })
$('panelSettings').onclick = () => { tab('settings'); page('helpdesk') }

const stays = ' Meetings, sample calls and files stay on this PC.'
const engineHelp = {
  '': 'Audio never leaves this PC.',
  server: 'During phone calls and demo conversations, audio is sent encrypted to your HelpDesk server, which doesn’t store it.' + stays,
  elevenlabs: 'During phone calls and demo conversations, audio is sent encrypted to HelpDesk and on to ElevenLabs, an outside company. ElevenLabs hears the call and may store it in the USA, depending on your company’s agreement.' + stays
}
// Every place that says where sound and text go, kept true for the chosen engine and mode.
function renderPrivacy() {
  const chosen = engineText[engineOf()]
  $('panelPrivacy').textContent = wantsRoute() ? 'Text is sent, and phone-call audio goes to ' + chosen + ' to be transcribed.' : 'Only text is sent, never audio.'
  $('introPrivacy').textContent = (callMode === 'meeting' && !inDemo()) || !signedIn() ? 'Audio and text stay on this PC.'
    : wantsRoute() ? 'In a phone call, audio goes to ' + chosen + ' and text to HelpDesk.' : 'Audio stays on this PC and text goes to HelpDesk.'
}
// Try again, or after an admin changed what HelpDesk allows: connect again and read its answer.
async function reconnect(event) {
  const pressed = event?.currentTarget || $('engineRefresh')
  pressed.disabled = true
  linkDown = false
  try { renderLink(await api.helpdeskRefresh()) } catch (error) { failure(error) } finally { pressed.disabled = false }
}
$('engineRefresh').onclick = $('panelRetry').onclick = $('linkRetry').onclick = reconnect
function renderEngines() {
  $('engineRow').hidden = $('demoRow').hidden = !api.native || !signedIn()
  const chosen = engineOf(), offered = linkStatus.engines || [], refused = linkStatus.audioRefused
  const connected = linkStatus.state === 'connected'
  for (const option of $('speechEngine').options) {
    const name = engineNames[option.value]
    if (!name) continue
    const missing = refused || (connected && !offered.includes(option.value)) ? 'not available' :
      !connected && option.value !== chosen ? 'HelpDesk is offline' : ''
    option.textContent = name + (missing ? ' · ' + missing : '')
    option.disabled = !!missing && option.value !== chosen
  }
  const problem = !chosen ? '' : refused || (connected && !offered.includes(chosen) ? 'An admin has switched this off in HelpDesk.' : '')
  $('engineHelp').textContent = engineHelp[chosen]
  renderPrivacy()
  $('engineProblem').textContent = problem && problem + ' Until then, calls are transcribed on this PC.'
  $('engineProblem').hidden = !problem
  const outside = signedIn() && chosen
  $('engineNote').textContent = 'Phone calls are transcribed ' + (chosen === 'server' ? 'on the HelpDesk server' : 'by ElevenLabs') + ', as chosen in HelpDesk settings. The models here do everything else, and take over when HelpDesk doesn’t answer.'
  $('engineNote').hidden = !outside
  $('sentInfo').textContent = 'The text of phone calls, sample calls and demo conversations while they run, with who speaks and when, and this PC’s name and sound device. Sample calls also send a made-up number that brings up a demo customer.' +
    (outside ? ' Phone-call audio too, encrypted so only HelpDesk can open it' + (chosen === 'server' ? '.' : ', and HelpDesk passes it on to ElevenLabs.') : '')
  $('keptInfo').textContent = (outside ? 'Meetings' : 'Audio, meetings') + ', files, screenshots, the clipboard and the number of a real caller.'
}

function renderHelpdeskSettings() {
  const hd = data.helpdesk
  // Refill the field only when the saved address changes, so a failed Connect keeps what was typed.
  if (hd.base !== shownBase && document.activeElement !== $('helpdeskTarget')) {
    shownBase = hd.base
    $('helpdeskTarget').value = hd.base || suggestedAddress
  }
  $('helpdeskEnabled').checked = hd.enabled
  $('helpdeskDemo').checked = !!hd.demo
  $('phoneRow').hidden = data.mac
  const phone = data.settings.phone
  if (phone && !Array.from($('phoneDevice').options).some(o => o.value === phone.id))
    $('phoneDevice').add(new Option(phone.label, phone.id))
  $('phoneDevice').value = phone?.id || ''
  $('phoneDevice').disabled = !!activity
  $('phoneInfo').textContent = phone ? 'Agent: ' + phone.input + ' · Caller: ' + phone.monitor
    : 'Off. Microphone is the agent and computer sound is the caller.'
  for (const id of ['speechMic', 'speechComputer']) $(id).closest('label').hidden = !!phone && !data.mac
  $('phoneChip').hidden = !phone || data.mac
  $('phoneChip').textContent = phone ? 'Phone · ' + phone.label : ''
  renderLink(hd.status)
  renderPrivacy()
}

// The call under way ends in HelpDesk before the link goes, and no more audio leaves this PC.
async function leaveCall() {
  stopDemo()
  closeRoute().catch(failure)
  await helpdeskEnd()
}
async function saveHelpdesk() {
  const enabled = $('helpdeskEnabled').checked
  linkProblem = ''
  if (!enabled) await leaveCall()
  try {
    await applyState(api.helpdeskConfig({ enabled }))
    joinCall()
  } catch (error) { renderHelpdeskSettings(); failure(error) }
  // Straight on to the next step: one press of Connect.
  if (linkStage() === 'new' && !$('helpdeskPage').hidden) $('helpdeskConnect').focus()
}
$('helpdeskEnabled').onchange = saveHelpdesk
const ipcMessage = error => String(error?.message || error).replace(/^Error invoking remote method '[^']+': Error: /, '')
function showPairing(code) {
  pairingCode = code
  renderLink()
}
api.helpdeskPairingEvent(showPairing)
async function helpdeskConnect(target = $('helpdeskTarget').value) {
  if (asking) return
  linkProblem = target.trim() ? '' : 'Enter the HelpDesk address first.'
  if (linkProblem) return renderLink()
  asking = true
  renderLink()
  try {
    const next = await api.helpdeskConnect(target.trim())
    asking = false
    if (!next) return
    linkDown = false
    await applyState(next)
    $('helpdeskTarget').value = shownBase = data.helpdesk.base
    if (data.helpdesk.agent) notify('Signed in to HelpDesk as ' + agentName())
    joinCall()
  } catch (error) { linkProblem = ipcMessage(error) } finally {
    asking = false
    showPairing(null)
  }
}
$('helpdeskConnect').onclick = () => helpdeskConnect()
$('helpdeskTarget').onkeydown = event => { if (event.key === 'Enter') helpdeskConnect() }
// From the panel: the known address signs in right away, a new PC first sees where it connects.
$('panelConnect').onclick = () => {
  if (data.helpdesk.base) return helpdeskConnect(data.helpdesk.base)
  $('panelSettings').click()
  $('helpdeskConnect').focus()
}
$('helpdeskCancel').onclick = $('panelCancel').onclick = () => api.helpdeskCancel()
$('linkPage').onclick = $('panelPage').onclick = () => api.helpdeskPairPage().catch(failure)
$('helpdeskForget').onclick = async () => {
  await leaveCall()
  await applyState(api.helpdeskToken('')).catch(failure)
}
$('findPhones').onclick = async () => {
  try {
    const devices = await api.phoneDevices()
    $('phoneDevice').replaceChildren(new Option('None', ''), ...devices.map(d => new Option(d.label, d.id)))
    renderHelpdeskSettings()
    notify(devices.length ? 'Found ' + devices.length + ' devices with sound in and out' : 'No device with both input and output found')
  } catch (error) { failure(error) }
}
$('phoneDevice').onchange = () => applyState(api.setPhone($('phoneDevice').value)).catch(failure)
