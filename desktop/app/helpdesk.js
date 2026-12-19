'use strict'
// HelpDesk link in the renderer: call events, the status chip and panel, and the settings page.
// Events are fire-and-forget, so transcription carries on locally when the link is down.
let linkStatus = { state: 'off' }, linkCall = false, phraseNumber = 0
const phraseIds = new Map()
const linkWords = { connected: 'tilkoblet', connecting: 'kobler til', disconnected: 'frakoblet', off: 'av' }
const channelOf = side => side === 'Me' ? 'agent' : 'caller'

function helpdeskSend(kind, payload) {
  return api.helpdesk(kind, payload).then(renderLink).catch(() => {})
}
function helpdeskStart(labels, device) {
  phraseIds.clear()
  linkCall = !!data.helpdesk?.enabled && linkStatus.state !== 'off'
  if (linkCall) helpdeskSend('start', { lang: data.settings.language, channels: [...new Set(labels.map(channelOf))], device })
}
const phraseId = side => phraseIds.get(side) || phraseIds.set(side, 'u' + ++phraseNumber).get(side)
function helpdeskDraft(side, text) {
  if (linkCall) helpdeskSend('draft', { id: phraseId(side), channel: channelOf(side), text })
}
function helpdeskFinal(side, speaker, t0, t1, text) {
  if (linkCall) helpdeskSend('final', { id: phraseId(side), channel: channelOf(side), speaker, t0, t1, text })
}
function helpdeskPhraseDone() { phraseIds.clear() }
function helpdeskRename(from, to) { if (linkCall) helpdeskSend('rename', { from, to }) }
function helpdeskEnd() {
  if (!linkCall) return
  linkCall = false
  helpdeskSend('end')
}

function renderLink(status = linkStatus) {
  linkStatus = status
  const on = !!data?.helpdesk?.enabled
  const state = on ? status.state : 'off'
  $('helpdeskChip').textContent = 'HelpDesk: ' + linkWords[state]
  $('helpdeskChip').dataset.state = state
  $('helpdeskChip').title = status.error || (status.pending ? status.pending + ' messages waiting' : '')
  $('helpdeskPanel').hidden = !on
  $('helpdeskState').textContent = linkWords[state] + (status.error ? ' · ' + status.error : '')
  $('helpdeskCall').textContent = status.call || 'Ingen samtale'
  $('helpdeskOpen').disabled = !status.screen
  $('pauseAI').checked = !!status.paused
  $('pauseAI').disabled = !status.call
  $('helpdeskPaused').hidden = !status.paused
  $('helpdeskStatus').textContent = !on ? 'Off. Nothing is sent.' : 'Link ' + linkWords[state] +
    (status.error ? ' · ' + status.error : '') + (status.pending ? ' · ' + status.pending + ' waiting' : '')
}
api.helpdeskEvent(renderLink)
$('helpdeskOpen').onclick = () => api.helpdeskOpen().catch(failure)
$('pauseAI').onchange = () => helpdeskSend('pause', { on: $('pauseAI').checked })

function renderHelpdeskSettings() {
  const hd = data.helpdesk
  for (const [id, key] of [['helpdeskUrl', 'url'], ['helpdeskAgent', 'agent']])
    if (document.activeElement !== $(id)) $(id).value = hd[key]
  $('helpdeskEnabled').checked = hd.enabled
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
  await applyState(api.helpdeskConfig({ enabled: $('helpdeskEnabled').checked, url: $('helpdeskUrl').value.trim(),
    agent: $('helpdeskAgent').value.trim() })).catch(error => { renderHelpdeskSettings(); failure(error) })
}
$('helpdeskEnabled').onchange = $('helpdeskUrl').onchange = $('helpdeskAgent').onchange = saveHelpdesk
$('helpdeskSaveToken').onclick = async () => {
  if (!$('helpdeskToken').value.trim()) return notify('Paste the agent token first.')
  await applyState(api.helpdeskToken($('helpdeskToken').value)).then(() => notify('Token saved')).catch(failure)
  $('helpdeskToken').value = ''
}
$('helpdeskForget').onclick = () => applyState(api.helpdeskToken('')).catch(failure)
$('helpdeskTest').onclick = async () => {
  $('helpdeskTest').disabled = true
  $('helpdeskTestResult').textContent = 'Connecting…'
  try {
    const { agent } = await api.helpdeskTest({ url: $('helpdeskUrl').value.trim(), agent: $('helpdeskAgent').value.trim(),
      token: $('helpdeskToken').value })
    $('helpdeskTestResult').textContent = 'Connected as ' + agent
  } catch (error) {
    $('helpdeskTestResult').textContent = String(error.message).replace(/^Error invoking remote method '[^']+': Error: /, '')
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
