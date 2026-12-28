'use strict'
const fields = ['cursor','center','minimized','history', 'capacity', 'background', 'shortcuts', 'language', 'drafts', 'speakers', 'saveSound',
  'login','keepImages','keepFiles','paste','fps','microphone','output','autoSave','shotDelay','autoMp4','saveLive','splitAfter','speechEngine']
const keyNames = { nextWindow: 'Next window of this app', previousWindow: 'Previous window of this app', clipboard: 'Quick picker', screenshot: 'Take screenshot', screenshotDelay: 'Take screenshot in 3 seconds', record: 'Start or stop recording', transcribe: 'Start or stop transcription' }
let tools = {}, checkingTools = true, binding, lastSound
const keyLabel = value => value.replace('CommandOrControl', data.mac ? 'Cmd' : 'Ctrl').replace('Alt', data.mac ? 'Option' : 'Alt')

function renderFolders() {
  const folders = data.folders.map(f => f.group).sort()
  const selected = $('folders').value
  $('folders').replaceChildren(new Option('All folders', ''), ...folders.map(name => new Option(name, name)))
  if (folders.includes(selected)) $('folders').value = selected
  $('folderNames').replaceChildren(...folders.map(name => new Option(name, name)))
  $('editFolder').hidden = !$('folders').value
  renderFolderStrip()

}
$('folders').onchange = () => { renderFolders(); renderClips() }
$('quick').onclick = () => api.quick()
function page(name) {
  document.querySelector('main').scrollTop = 0
  for (const node of document.querySelectorAll('#settingsTabs button')) {
    $(node.dataset.page + 'Page').hidden = name !== node.dataset.page
    node.classList.toggle('current', name === node.dataset.page)
    node.setAttribute('aria-pressed', String(name === node.dataset.page))
  }
}
for (const node of document.querySelectorAll('#settingsTabs button')) node.onclick = () => page(node.dataset.page)
page('general')
$('setup').onclick = () => { tab('settings'); page('speech') }

async function applyState(promise) {
  $('saveStatus').textContent = 'Saving…'
  try {
    data = await promise
    $('saveStatus').textContent = 'Changes saved'
  } catch (error) {
    $('saveStatus').textContent = 'Could not save changes'
    throw error
  } finally { renderSettings() }
  await refreshHistory()
}
// `choice` has what changed among the speech models; the rest is sent as it is.
async function saveSettings(keys = data.settings.keys, choice = {}) {
  const { liveAuto, finalAuto, model } = data.settings
  const update = { keys, enabled: data.settings.enabled,
    computeDevice: $('computeDevice').value || data.settings.computeDevice,
    finalDevice: $('finalDevice').value || data.settings.finalDevice,
    cpuThreads: $('cpuThreads').value || data.settings.cpuThreads,
    liveAuto, finalAuto, model, finalModel: data.settings.finalModel || data.final.model, ...choice }
  for (const id of fields) update[id] = $(id).type === 'checkbox' ? $(id).checked : $(id).value
  await applyState(api.settings(update))
}
for (const id of fields) $(id).onchange = () => saveSettings()

// Why a shortcut that is turned on is not active, or which other keys the desktop gave it.
function keyIssue(name) {
  const reason = data.unavailable?.[name] || ''
  if (data.shortcuts.includes(name)) return reason
  return 'not active' + (reason ? ': ' + reason[0].toLowerCase() + reason.slice(1) : '')
}

function renderKeys() {
  if (binding) return  // The button that listens for new keys would be replaced.
  $('keys').replaceChildren()
  for (const [name, value] of Object.entries(data.settings.keys)) {
    const row = element('div', null, 'row')
    const display = keyLabel(value)
    const control = button(display, () => {
      if (binding) return control.blur()
      binding = name
      control.textContent = 'Press the new keys…'
      control.focus()  // WebKit doesn't focus a clicked button, so its keys would go elsewhere.
      // The current shortcuts would otherwise swallow their own keys before this sees them.
      api.pauseShortcuts?.(true)
    })
    control.onblur = () => {
      if (binding) api.pauseShortcuts?.(false)
      binding = null
      control.textContent = display
    }
    control.title = 'Change the keys. Esc keeps them as they are.'
    control.setAttribute('aria-label', keyNames[name] + ': ' + display)
    control.onkeydown = event => {
      if (!binding || event.key === 'Tab') return
      event.preventDefault()
      if (event.key === 'Escape') return control.blur()
      const key = event.code.replace(/^(Key|Digit)/, '')
      const mods = [(data.mac ? event.metaKey : event.ctrlKey) && 'CommandOrControl', event.altKey && 'Alt',
        event.shiftKey && 'Shift', !data.mac && event.metaKey && 'Super'].filter(Boolean)
      const held = keyLabel(mods.join('+'))
      if (['Control', 'Alt', 'AltGraph', 'Shift', 'Meta', 'OS'].includes(event.key)) return control.textContent = held ? held + '+…' : 'Press the new keys…'
      if (!/^([A-Z0-9]|F[1-9]|F1[0-9]|F2[0-4])$/.test(key)) return control.textContent = 'Use a letter, digit or F key'
      if (!mods.length && !/^F(1[3-9]|2[0-4])$/.test(key)) return control.textContent = data.mac ? 'Hold Cmd or Option too' : 'Hold Ctrl or Alt too'
      control.blur()
      saveSettings({ ...data.settings.keys, [name]: [...mods, key].join('+') })
    }
    const toggle = element('input')
    toggle.type = 'checkbox'
    toggle.checked = data.settings.enabled[name]
    toggle.setAttribute('aria-label','Enable ' + keyNames[name])
    toggle.onchange = () => {
      data.settings.enabled[name] = toggle.checked
      saveSettings()
    }
    row.append(toggle, description(keyNames[name], toggle.checked && data.settings.shortcuts ? keyIssue(name).replace(/^n/, 'N') : ''), control)
    row.classList.toggle('off', !toggle.checked || !data.settings.shortcuts)
    $('keys').append(row)
  }
  $('resetKeys').disabled = Object.entries(data.defaults).every(([name, keys]) => data.settings.keys[name] === keys)
}
// The Captures page says which keys take a screenshot, and why they would not.
function renderShotKeys() {
  const { enabled, keys, shortcuts } = data.settings
  const needs = api.native && !checkingTools && !tools.ffmpeg
  $('recordHint').textContent = needs ? 'Recording needs FFmpeg, which is not installed on this PC.' :
    'Toolbox is minimized while it records. To stop, ' + (data.shortcuts.includes('record') ? 'press ' + keyLabel(keys.record) + ' or ' : '') + 'open Toolbox again.'
  $('recordHint').classList.toggle('warning', !!needs)
  if (!shortcuts) {
    const on = button('Turn on', () => { $('shortcuts').checked = true; saveSettings() })
    on.className = 'quiet'
    return $('shotKeys').replaceChildren('Global shortcuts are off. ', on)
  }
  const line = (name, what) => {
    const issue = keyIssue(name), active = data.shortcuts.includes(name)
    return keyLabel(keys[name]) + (active ? ' ' + what + (issue && ' (' + issue + ')') : ' is ' + issue) + '.'
  }
  $('shotKeys').textContent = [enabled.screenshot && line('screenshot', 'takes a screenshot'),
    enabled.screenshotDelay && line('screenshotDelay', 'takes one after 3 seconds')].filter(Boolean).join(' ')
}

$('resetKeys').onclick = async () => { if (await confirm('Set all shortcuts back to the standard keys?')) saveSettings(data.defaults) }
$('model').onclick = () => applyState(api.model())
$('config').onclick = () => api.folder('config')
$('openLog').onclick = () => api.folder('log')
// Set while a newer version waits for an answer: to install it, or not now.
let updateWaits = false
$('updateNow').onclick = () => api.answerUpdate(true)
$('updateLater').onclick = () => api.answerUpdate(false)
$('checkUpdate').onclick = async () => {
  if (updateWaits) return api.answerUpdate(true)
  $('checkUpdate').disabled = true
  $('updateStatus').textContent = 'Looking for a newer version…'
  try {
    const version = await api.checkUpdate()
    $('updateStatus').textContent = version ? 'Version ' + version + ' is available.' : 'You have the newest version.'
  } catch (error) {
    $('updateStatus').textContent = 'Could not check. Is this PC online?'
    $('updateStatus').title = String(error.message || error)
  } finally { $('checkUpdate').disabled = false }
}
// The app finds and installs the update (update.rs). This offers it and shows how far it is, without
// taking the keyboard from what the user is doing.
api.updateProgressEvent?.(({ version, state, percent }) => {
  const text = { available: 'Version ' + version + ' is out.', downloading: 'Downloading ' + version + ' · ' + percent + ' %',
    waiting: 'Version ' + version + ' is downloaded. Finish what is open or running, then you can install it.',
    ready: 'Version ' + version + ' is downloaded.', installing: 'Installing ' + version + '…' }[state]
  updateWaits = state === 'available' || state === 'ready'
  $('updateChoice').hidden = !updateWaits
  $('checkUpdate').textContent = updateWaits ? 'Install and restart' : 'Check for updates'
  $('updating').hidden = !text
  $('updating').textContent = text || ''
  if (text) $('updateStatus').textContent = text
  else if ($('updateStatus').textContent) $('updateStatus').textContent = 'Version ' + version + ' is available.'
  $('checkUpdate').disabled = !!text && !updateWaits
})
$('changeFolder').onclick = () => applyState(api.chooseFolder('library'))
api.preferencesEvent(state => applyState(state))

async function windowKeys(change) {
  const result = await api.windowKeys(change)
  if (!result) return
  $('windowInfo').textContent = 'GNOME controls grouping and minimized windows. Current shortcuts · ' +
    (result.keys.join(' or ').replaceAll('Above_Tab','key above Tab').replaceAll('<','').replaceAll('>',' + ') || 'None')
  $('windowKeys').hidden = result.mixed
  $('windowKeys').textContent = result.enabled ? 'Remove Alt+F6' : 'Add Alt+F6'
  $('windowKeys').onclick = async () => {
    if (await confirm((result.enabled ? 'Remove' : 'Add') + ' Alt+F6 and Shift+Alt+F6 in GNOME keyboard settings? This applies even when Toolbox is closed.'))
      windowKeys(!result.enabled)
  }
}
let detecting = false, testing = false, cancellingTest = false, usingCPU = false

function lockHardware() {
  const locked = !!activity || detecting || testing || !$('downloadRow').hidden
  $('scanDevices').disabled = locked
  $('cpuThreads').disabled = locked || !data.compute
  for (const id of ['model','models','download','forget','clearSpeech','speakerModel','forgetSpeaker','npuFiles','usePicks'])
    $(id).disabled = !!activity || testing || !$('downloadRow').hidden
  $('testDevice').disabled = testing ? cancellingTest : locked || !data.compute || !data.settings.model && !data.models.some(m => m.cached)
  lockChoices(locked)
}

function renderHardware() {
  const info = data.compute
  renderChoices()
  renderTestStatus()
  renderTest()
  lockHardware()
  if (!info) return
  const { devices, current, maxThreads, defaultThreads } = info
  $('cpuThreads').replaceChildren(new Option('Automatic · ' + defaultThreads + ' threads', '0'),
    ...Array.from({ length: maxThreads }, (_, i) => new Option((i + 1) + (i ? ' threads' : ' thread'), String(i + 1))))
  $('cpuThreads').value = String(data.settings.cpuThreads)
  $('threadDetail').textContent = maxThreads + ' available. Lower this to leave more CPU time for other apps.'
  const neural = devices.filter(d => d.kind === 'npu')
  $('npuStatus').textContent = !neural.length ? 'NPU unavailable' : neural.every(d => d.issue) ? 'NPU setup' : 'NPU ready'
  $('npuStatus').classList.toggle('unavailable', !neural.length)
  const selected = devices.find(d => d.id === data.settings.computeDevice)
  $('npuDetail').textContent = current.key === 'coreml' ? 'The compiled encoder is installed for this model.' : selected?.issue || info.npuInfo
  // The Rust app can fetch the NPU encoder for the live model.
  $('npuFiles').hidden = !info.npuDownload
  $('npuFiles').textContent = 'Download NPU files (' + (info.npuDownload / 1e9).toFixed(1) + ' GB)'
}
async function refreshDevices() {
  if (detecting || activity || testing) return
  detecting = true
  $('scanDevices').textContent = 'Checking…'
  lockHardware()
  try {
    await api.devices()
    data = await api.state()
  } finally {
    detecting = false
    $('scanDevices').textContent = 'Refresh devices'
    renderTools()
  }
}
$('scanDevices').onclick = refreshDevices
api.cpuFallbackEvent(() => { usingCPU = true; renderTools() })
function renderTools() {
  renderHardware()
  renderShotKeys()
  $('cliRow').hidden = !!tools.speech
  $('cliStatus').textContent = tools.speech ? 'Ready' : api.native ? 'The speech program that comes with Toolbox was not found. Install Toolbox again.' : data.mac ? 'Install with brew install whisper.cpp' : 'Install whisper-cli or use a build with Whisper included.'
  $('ffmpegStatus').textContent = tools.ffmpeg ? 'Ready to export GIF and MP4' : 'Install FFmpeg for GIF and MP4 exports.'
  const ready = tools.speech && data.settings.model
  const outside = routeText()
  $('speechReady').textContent = ready ? 'Ready on this PC' : checkingTools ? 'Checking…' : 'Setup needed'
  $('speechReady').classList.toggle('warning', !ready && !checkingTools)
  $('speechInfo').textContent = outside && activity !== 'practice' ? outside : ready ? 'Whisper ' + modelName(data.settings.model) +
    ' · ' + ($('language').selectedOptions[0]?.text || 'Auto') +
    (usingCPU || data.compute?.fallback ? ' · CPU fallback' : data.compute ? ' · ' + data.compute.current.name : '') : checkingTools ? '' : 'No speech model yet'
  $('speechInfo').title = $('speechInfo').textContent
  renderSession()
  $('soundInfo').textContent = data.mac ? 'System audio requires macOS 14.2 or later and permission to capture. Select a virtual input as a fallback.' :
    tools.sound ? 'Default output works through PipeWire or PulseAudio. You can also select another audio input.' :
      'Install pulseaudio-utils for computer sound or choose another input.'
}
async function checkTools() {
  refreshDevices()
  $('minimizedRow').hidden = data.wayland
  // Where Toolbox freezes the screens itself, the overlay chooses the part to record anyway.
  $('regionLabel').hidden = !!(api.native && !data.wayland)
  $('windowInfo').textContent = data.wayland ? 'Use your desktop’s switch windows of an application shortcut.' :
    'Enable Next and Previous window above. Repeat within a second to cycle. ' + (data.mac ?
    'Requires Accessibility and Automation access. Cmd + the backtick key also works natively.' : 'Requires xdotool and xprop on X11.')
  if (data.wayland) windowKeys().catch(() => {})
  tools = await api.tools()
  checkingTools = false
  renderTools()
}
$('checkTools').onclick = $('checkSpeech').onclick = checkTools

api.portalNoticeEvent(notify)
$('portal').onclick = () => applyState(api.waylandSession(!data.portal?.connected && !data.portal?.pending))
function renderSettings() {
  $('version').textContent = 'Version ' + data.version
  $('versionNow').textContent = 'Version ' + data.version
  const settings = data.settings
  for (const id of fields) {
    const field = $(id)
    if (id === 'output' && !field.options.length) field.add(new Option('System output', ''))
    if ((id === 'microphone' || id === 'output') && settings[id] && !Array.from(field.options).some(o => o.value === settings[id]))
      field.add(new Option('Saved device', settings[id]))
    field[field.type === 'checkbox' ? 'checked' : 'value'] = settings[id]
  }
  if (lastSound !== settings.saveSound) $('saveAudio').checked = lastSound = settings.saveSound
  if ($('saveAudio').checked) $('saveLive').checked = true
  renderShotKeys()
  $('login').disabled = !data.packaged
  $('versionRow').hidden = !api.native
  if (!data.packaged) $('loginHelp').textContent = 'Available in a packaged build.'
  $('waylandRow').hidden = !data.wayland
  $('portal').disabled = !settings.history
  $('portal').textContent = data.portal?.connected ? 'Disconnect' : data.portal?.pending ? 'Cancel' : 'Connect'
  $('portalStatus').textContent = data.portal?.connected ? 'Connected until you disconnect or quit.' :
    'Enable history first. The desktop portal will request keyboard and clipboard access for this session. No screen sharing.'
  $('paste').disabled = data.wayland && !data.portal?.keyboard
  $('pasteInfo').textContent = data.wayland ? data.portal?.keyboard ?
    'For this session only. Pastes into whichever window has focus when the picker closes. Wayland cannot verify the target.' :
    'Requires an approved clipboard session with keyboard access.' : data.mac ?
    'Requires Automation and Accessibility permission. Only when opening the picker from another app.' :
    'Requires xdotool. Only when opening the picker from another app.'
  renderKeys()
  $('shortcutHelp').textContent = 'Click a shortcut, then press the new keys: ' + (data.mac ? 'Cmd or Option' : 'Ctrl or Alt') + ' with a letter, digit or function key.' +
    (data.wayland ? ' GNOME asks once for approval, and again for a changed shortcut. If you said no, turn global shortcuts off and on to be asked again. You can change or remove them in GNOME Settings under Apps, Haakony Toolbox. Another desktop can start haakony-toolbox with --clipboard, --screenshot, --screenshotDelay, --record or --transcribe.' : '')
  $('pasteHelp').textContent = 'Copy an entry, then paste with ' + (data.mac ? '⌘V.' : 'Ctrl+V.') +
    (data.portal?.connected ? ' Background clipboard connected.' : data.wayland ? ' Wayland may only share the latest copy when Toolbox has focus.' : '')
  $('root').textContent = data.root
  $('centerRow').hidden = data.wayland
  $('folderPaths').replaceChildren()
  for (const kind of ['Screenshot','Recording','Transcript']) {
    const row = element('div', '', 'row')
    row.append(description(kind + 's', settings.paths[kind] || 'In the library folder'),
      button('Choose folder', () => applyState(api.chooseFolder(kind))),
      button('Open ↗', () => api.folder(kind)))
    $('folderPaths').append(row)
  }
  $('resetPaths').disabled = !Object.keys(settings.paths).length
  const size = data.models.reduce((bytes,m) => bytes + (m.cached ? m.size : 0), data.speakerReady ? 29292449 : 0)
  $('spaceUsed').textContent = size ? 'Downloaded so far · ' + fileSize(size) : 'Larger models make fewer mistakes, and need a faster PC.'
  $('clearSpeech').hidden = size === 0
  const own = settings.model && !data.models.some(m => m.path === settings.model)
  $('modelPath').textContent = own ? settings.model : 'A Whisper .bin file you have from somewhere else. It is used for the live text.'
  $('languageHelp').textContent = settings.language === 'auto' ? 'Choosing the language you speak is faster, and Norwegian is not mistaken for Swedish or Danish.' : ''
  const previous = $('models').value || data.models.find(m => settings.model.endsWith('ggml-' + m.id + '.bin'))?.id || firstModel().id
  $('models').replaceChildren(...data.models.toSorted((a, b) => a.size - b.size).map(m => new Option(
    modelName(m.path) + ' · ' + megabytes(m.size) + ' · ' + (m.cached ? 'downloaded' : modelHints[m.id]), m.id)))
  $('models').value = previous
  $('speakerModel').hidden = data.speakerReady
  $('forgetSpeaker').hidden = !data.speakerReady
  $('speakers').disabled = !!activity || !data.speakerReady
  $('models').onchange()
  renderTools()
  renderHelpdeskSettings()
}
$('models').onchange = () => {
  const cached = data.models.find(m => m.id === $('models').value)?.cached
  $('download').hidden = !!cached
  $('forget').hidden = !cached
}
$('forget').onclick = async () => {
  if (await confirm('Move this downloaded model to the trash?')) return applyState(api.forgetModel($('models').value))
}
$('resetPaths').onclick = () => applyState(api.chooseFolder('resetPaths'))
$('clearSpeech').onclick = async () => {
  if (await confirm('Move all downloaded Whisper and speaker models to the trash? Your transcripts and imported models are kept.'))
    return applyState(api.clearSpeech())
}
$('cancelDownload').onclick = () => api.cancelDownload()
api.progressEvent(value => { $('progress').value = $('setupProgress').value = value })
$('forgetSpeaker').onclick = async () => {
  if (await confirm('Move the speaker model to the trash?')) return applyState(api.forgetModel('speaker'))
}
$('download').onclick = () => downloadModel($('models').value)
$('speakerModel').onclick = () => downloadModel('speaker')
$('npuFiles').onclick = () => getNpuFiles()
// True once it is there, false when the user cancelled.
async function downloadModel(id, forModel) {
  $('progress').value = $('setupProgress').value = 0
  $('downloadRow').hidden = false
  $('downloadName').textContent = id === 'npu' ? 'NPU files' : id === 'speaker' ? 'Speaker model' : modelName(data.models.find(m => m.id === id).path)
  lockHardware()
  renderSession()
  const controls = ['clearSpeech','download','models','speakerModel','listen','forget','forgetSpeaker','npuFiles']
  for (const key of controls) $(key).disabled = true
  try {
    // Not saved settings, so a failure is not theirs.
    const state = await api.download(id, forModel)
    await applyState(state)
    notify(id === 'speaker' ? 'Speakers are told apart from now on.' : $('downloadName').textContent + ' is downloaded and ready.')
    return true
  } catch (error) {
    if (!/cancelled/i.test(error)) throw error
    notify('Download cancelled')
    return false
  } finally {
    $('downloadRow').hidden = true
    lockHardware()
    for (const key of controls) $(key).disabled = false
    renderSession()
  }
}
