'use strict'
// HelpDesk link in the renderer: call events, the status chip and panel, and the settings page.
// Events are fire-and-forget, so transcription carries on locally when the link is down.
let linkStatus = { state: 'off' }, linkCall = false, phraseNumber = 0, pairingCode = null, shownBase
// Phone call or meeting: a meeting is transcribed here but nothing about it goes to HelpDesk, not
// even that it started. Remembered between starts, shown beside the link chip, switchable any time.
let callMode = localStorage.getItem('callMode') === 'meeting' ? 'meeting' : 'call', lastStart = null
const linkWords = { connected: 'tilkoblet', connecting: 'kobler til', disconnected: 'frakoblet', off: 'av' }
const channelOf = side => side === 'Me' ? 'agent' : 'caller'

// Where a phone call is transcribed: null for this PC, else what the Rust side opened
// ({ engine, label, model, error }). An error means this PC has taken over for now.
let route = null
const engineNames = { server: 'HelpDesk server', elevenlabs: 'ElevenLabs' }
const engineOf = () => data?.settings.speechEngine in engineNames ? data.settings.speechEngine : ''
// A meeting is never sent, and neither are practice calls and files, which don't ask for a route.
const wantsRoute = () => !!(api.native && engineOf() && callMode === 'call' && data.helpdesk?.enabled)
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
function helpdeskStart(labels, device) {
  lastStart = { labels, device }
  linkCall = !!data.helpdesk?.enabled && linkStatus.state !== 'off' && callMode === 'call'
  if (linkCall) helpdeskSend('start', { lang: data.settings.language, channels: [...new Set(labels.map(channelOf))], device })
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
  } else if (liveSession && lastStart) {
    openRoute().catch(failure)
    helpdeskStart(lastStart.labels, lastStart.device)
  }
  renderTools()
  renderLink()
  notify(mode === 'meeting' ? 'Meeting: nothing is sent to HelpDesk' : 'Phone call: the transcript goes to HelpDesk')
}
for (const choice of $('callMode').querySelectorAll('button')) choice.onclick = () => setCallMode(choice.dataset.mode)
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
  helpdeskSend('end')
}

function renderLink(status = linkStatus) {
  linkStatus = status
  const on = !!data?.helpdesk?.enabled
  const state = on ? status.state : 'off'
  const meeting = on && callMode === 'meeting'
  $('helpdeskChip').textContent = 'HelpDesk: ' + (meeting ? 'sendes ikke' : linkWords[state])
  $('helpdeskChip').dataset.state = meeting ? 'meeting' : state
  $('callMode').hidden = !on
  for (const choice of $('callMode').querySelectorAll('button'))
    choice.setAttribute('aria-checked', String(choice.dataset.mode === callMode))
  $('helpdeskChip').title = status.error || (status.pending ? status.pending + ' messages waiting' : '')
  $('helpdeskPanel').hidden = !on
  if (data?.helpdesk) renderEngines()
  $('helpdeskState').textContent = linkWords[state] + (status.error ? ' · ' + status.error : '')
  $('helpdeskCall').textContent = status.call || (meeting ? 'Møte: ingenting sendes' : 'Ingen samtale')
  $('helpdeskOpen').disabled = !status.screen
  $('pauseAI').checked = !!status.paused
  $('pauseAI').disabled = !status.call
  $('helpdeskPaused').hidden = !status.paused
  $('helpdeskStatus').textContent = !on ? 'Off. Nothing is sent.' : 'Link ' + linkWords[state] +
    (status.error ? ' · ' + status.error : '') + (status.pending ? ' · ' + status.pending + ' waiting' : '')
  if (data?.helpdesk) $('helpdeskWho').textContent = helpdeskWho(data.helpdesk, status)
}
function helpdeskWho(hd, status) {
  const agent = status.agent || hd.agent
  if (!hd.url) return 'Not connected yet'
  if (!hd.token) return 'No key saved for ' + hd.base
  const who = agent ? (hd.name && agent === hd.agent ? hd.name + ' (' + agent + ')' : agent) : 'the agent of this key'
  return (status.state === 'connected' ? 'Connected as ' : 'Linked as ') + who + ' · ' + hd.base
}
api.helpdeskEvent(renderLink)
$('helpdeskOpen').onclick = () => api.helpdeskOpen().catch(failure)
$('pauseAI').onchange = () => helpdeskSend('pause', { on: $('pauseAI').checked })

const stays = ' Meetings, sample calls and files stay on this PC.'
const engineHelp = {
  '': 'Audio never leaves this PC.',
  server: 'During phone calls, audio is sent encrypted to your HelpDesk server, which doesn’t store it.' + stays,
  elevenlabs: 'During phone calls, audio is sent encrypted to HelpDesk and on to ElevenLabs, an outside company. ElevenLabs hears the call and may store it in the USA, depending on your company’s agreement.' + stays
}
// Every place that says where sound and text go, kept true for the chosen engine and mode.
function renderPrivacy() {
  const chosen = engineNames[engineOf()]
  $('panelPrivacy').textContent = callMode === 'meeting' ? 'Nothing is sent in a meeting.'
    : wantsRoute() ? 'Text is sent, and phone-call audio goes to ' + chosen + ' for transcription.' : 'Only text is sent, never audio.'
  $('introPrivacy').textContent = callMode === 'meeting' || !data.helpdesk?.enabled ? 'Audio and text stay on this device.'
    : wantsRoute() ? 'In a phone call, audio goes to ' + chosen + ' and text to HelpDesk.' : 'Audio stays on this device and text goes to HelpDesk.'
}
// After an admin changes what HelpDesk allows: connect again and read its answer.
$('engineRefresh').onclick = async () => {
  $('engineRefresh').disabled = true
  try { renderLink(await api.helpdeskRefresh()) } catch (error) { failure(error) } finally { $('engineRefresh').disabled = false }
}
function renderEngines() {
  $('engineHead').hidden = $('engineRow').hidden = !api.native
  $('engineRefresh').hidden = !data.helpdesk?.enabled
  const chosen = engineOf(), offered = linkStatus.engines || [], refused = linkStatus.audioRefused
  for (const option of $('speechEngine').options) {
    const name = engineNames[option.value]
    if (!name) continue
    const missing = !data.helpdesk.enabled ? 'HelpDesk is off' : refused || (linkStatus.state === 'connected' && !offered.includes(option.value))
      ? 'not available' : linkStatus.state !== 'connected' && option.value !== chosen ? 'HelpDesk is not connected' : ''
    option.textContent = name + (missing ? ' · ' + missing : '')
    option.disabled = !!missing && option.value !== chosen
  }
  const problem = !chosen ? '' : !data.helpdesk.enabled ? 'Turn on Send calls to HelpDesk first.' : refused ||
    (linkStatus.state === 'connected' && !offered.includes(chosen) ? 'An admin has switched this off in HelpDesk.' : '')
  $('engineHelp').textContent = engineHelp[chosen]
  renderPrivacy()
  $('engineProblem').textContent = problem && problem + ' Until then, calls are transcribed on this PC.'
  $('engineProblem').hidden = !problem
  $('sendInfo').textContent = 'While on, transcript text and call details go to the server below. ' +
    (chosen ? 'Phone-call audio goes to ' + engineNames[chosen] + ' for transcription, as chosen in Speech settings.' : 'Audio is not sent.')
  $('sentInfo').textContent = 'Sent: call start and end, live drafts, finished lines with channel, speaker and times, speaker renames and Pause AI' +
    (chosen ? ', and phone-call audio, sealed so only HelpDesk can open it. Never sent: meetings, ' : '. Never sent: audio, ') + 'files, API keys or the caller\'s number.'
}

function renderHelpdeskSettings() {
  const hd = data.helpdesk
  // Refill the field only when the saved address changes, so a failed Connect keeps what was typed.
  if (hd.base !== shownBase && document.activeElement !== $('helpdeskTarget')) $('helpdeskTarget').value = shownBase = hd.base
  $('helpdeskEnabled').checked = hd.enabled
  $('helpdeskEnabled').disabled = !hd.url
  renderEngines()
  $('helpdeskWarning').textContent = hd.warning
  $('helpdeskWarning').hidden = !hd.warning
  $('helpdeskTokenState').textContent = (hd.token ? 'Saved' : 'Not saved') + ' · ' + (hd.tokenMode === 'keyring'
    ? 'kept in the system keyring' : 'no keyring found, kept in memory until Toolbox quits')
  $('helpdeskForget').hidden = !hd.token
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
}

async function saveHelpdesk() {
  await applyState(api.helpdeskConfig({ enabled: $('helpdeskEnabled').checked }))
    .catch(error => { renderHelpdeskSettings(); failure(error) })
}
$('helpdeskEnabled').onchange = saveHelpdesk
const ipcMessage = error => String(error.message).replace(/^Error invoking remote method '[^']+': Error: /, '')
function showPairing(code) {
  pairingCode = code
  $('helpdeskPairRow').hidden = !code
  $('helpdeskCode').textContent = code?.code || ''
  $('helpdeskPairRow').title = code?.url || ''
  $('helpdeskConnect').disabled = !!code
}
api.helpdeskPairingEvent(showPairing)
async function helpdeskConnect() {
  const value = $('helpdeskTarget').value.trim()
  if ($('helpdeskConnect').disabled) return
  if (!value) return notify('Enter the HelpDesk address first.')
  $('helpdeskConnect').disabled = true
  try {
    const next = await api.helpdeskConnect(value)
    if (!next) return
    await applyState(next)
    $('helpdeskTarget').value = shownBase = data.helpdesk.base
    $('helpdeskTestResult').textContent = 'Test connects once with the saved address and key.'
    notify(data.helpdesk.agent ? 'Connected as ' + (data.helpdesk.name || data.helpdesk.agent) : 'Key saved. Connecting…')
  } catch (error) { failure(error) } finally { showPairing(null) }
}
$('helpdeskConnect').onclick = helpdeskConnect
$('helpdeskTarget').onkeydown = event => { if (event.key === 'Enter') helpdeskConnect() }
$('helpdeskCancel').onclick = () => api.helpdeskCancel()
$('helpdeskForget').onclick = () => applyState(api.helpdeskToken('')).catch(failure)
$('helpdeskTest').onclick = async () => {
  $('helpdeskTest').disabled = true
  $('helpdeskTestResult').textContent = 'Connecting…'
  try {
    const { agent } = await api.helpdeskTest()
    $('helpdeskTestResult').textContent = 'Connected as ' + agent
  } catch (error) {
    $('helpdeskTestResult').textContent = ipcMessage(error)
  } finally { $('helpdeskTest').disabled = false }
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
