'use strict'
const fields = ['cursor','center','minimized','history', 'capacity', 'background', 'shortcuts', 'language', 'drafts', 'speakers', 'accuracy', 'saveSound',
  'login','keepImages','keepFiles','paste','fps','microphone','output','autoSave','autoMp4','saveLive','splitAfter','speechEngine']
const keyNames = { nextWindow: 'Next window of this app', previousWindow: 'Previous window of this app', clipboard: 'Quick picker', screenshot: 'Take screenshot', record: 'Record screen', transcribe: 'Transcribe' }
let tools = {}, binding, lastSound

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
async function saveSettings(keys = data.settings.keys) {
  const update = { keys, enabled: data.settings.enabled,
    computeDevice: $('computeDevice').value || data.settings.computeDevice,
    cpuThreads: $('cpuThreads').value || data.settings.cpuThreads }
  for (const id of fields) update[id] = $(id).type === 'checkbox' ? $(id).checked : $(id).value
  await applyState(api.settings(update))
}
for (const id of fields) $(id).onchange = () => saveSettings()

function renderKeys() {
  $('keys').replaceChildren()
  for (const [name, value] of Object.entries(data.settings.keys)) {
    const row = element('div', null, 'row')
    const display = value.replace('CommandOrControl', data.mac ? 'Cmd' : 'Ctrl').replace('Alt',data.mac ? 'Option' : 'Alt')
    const control = button(display, () => {
      binding = name
      control.textContent = 'Press shortcut…'
      control.focus()  // WebKit doesn't focus a clicked button, so its keys would go elsewhere.
      // The current shortcuts would otherwise swallow their own keys before this sees them.
      api.pauseShortcuts?.(true)
    })
    control.onblur = () => {
      if (binding) api.pauseShortcuts?.(false)
      binding = null
      control.textContent = display
    }
    control.onkeydown = event => {
      if (!binding || event.key === 'Tab') return
      event.preventDefault()
      if (event.key === 'Escape') return control.blur()
      const key = event.code.replace(/^(Key|Digit)/, '')
      const mods = [(data.mac ? event.metaKey : event.ctrlKey) && 'CommandOrControl', event.altKey && 'Alt',
        event.shiftKey && 'Shift', !data.mac && event.metaKey && 'Super'].filter(Boolean)
      if (!mods.length && !/^F(1[3-9]|2[0-4])$/.test(key)) return
      if (!/^([A-Z0-9]|F[1-9]|F1[0-9]|F2[0-4])$/.test(key)) return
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
    row.append(toggle, description(keyNames[name], toggle.checked && data.settings.shortcuts && !data.shortcuts.includes(name) ?
      (data.unavailable?.[name] ? 'Unavailable: ' + data.unavailable[name].toLowerCase() : 'Unavailable') : ''), control)
    $('keys').append(row)
  }
}
$('resetKeys').onclick = () => saveSettings(data.defaults)
$('model').onclick = () => applyState(api.model())
$('config').onclick = () => api.folder('config')
$('changeFolder').onclick = () => applyState(api.chooseFolder('library'))
api.preferencesEvent(state => applyState(state))

async function windowKeys(change) {
  const result = await api.windowKeys(change)
  if (!result) return
  $('windowInfo').textContent = 'GNOME controls grouping and minimized windows. Current shortcuts · ' +
    (result.keys.join(' or ').replaceAll('Above_Tab','key above Tab').replaceAll('<','').replaceAll('>',' + ') || 'None')
  $('windowKeys').hidden = result.mixed
  $('windowKeys').textContent = result.enabled ? 'Remove Alt+F6' : 'Add Alt+F6'
  $('windowKeys').onclick = () => {
    if (confirm((result.enabled ? 'Remove' : 'Add') + ' Alt+F6 and Shift+Alt+F6 in GNOME keyboard settings? This applies even when Toolbox is closed.'))
      windowKeys(!result.enabled)
  }
}
let detecting = false, testing = false, cancellingTest = false, usingCPU = false, lastBenchmark

function lockHardware() {
  const locked = !!activity || detecting || testing || !$('downloadRow').hidden
  $('scanDevices').disabled = locked
  $('computeDevice').disabled = $('cpuThreads').disabled = locked || !data.compute
  for (const id of ['model','models','download','forget','clearSpeech','largeModel','speakerModel','forgetSpeaker'])
    $(id).disabled = !!activity || testing || !$('downloadRow').hidden
  $('testDevice').disabled = testing ? cancellingTest : locked || !data.settings.model || !data.compute || data.compute.fallback
}

function renderHardware() {
  const info = data.compute
  lockHardware()
  const prefs = data.settings
  const benchmark = [prefs.model, prefs.computeDevice, prefs.cpuThreads].join('|')
  if (benchmark !== lastBenchmark && !testing) {
    lastBenchmark = benchmark
    $('testResult').replaceChildren(prefs.model ? 'Test with 8 seconds of sample audio' : 'Choose a model below to run a test.',
      element('small', 'Runs locally without your microphone.'))
  }
  if (!info) {
    $('deviceDetail').textContent = 'Looking for devices…'
    return
  }
  const { devices, current, automatic, fallback, maxThreads, defaultThreads } = info
  const select = $('computeDevice')
  const label = d => d.key === 'coreml' ? 'Core ML · Neural Engine eligible' : d.kind === 'cpu' ? 'CPU only' :
    (d.kind === 'npu' ? 'NPU' : d.kind === 'integrated' ? 'Integrated GPU' : 'GPU') + ' · ' + d.name
  select.replaceChildren(new Option('Automatic · ' + automatic.name, 'auto'))
  for (const device of devices) {
    const duplicate = devices.some(other => other !== device && device.name === other.name)
    const option = new Option(label(device) + (duplicate ? ' · ' + device.key : ''), device.id)
    option.disabled = !!device.issue
    option.title = device.issue || [device.backend, device.key].filter(Boolean).join(' · ')
    select.add(option)
  }
  const neural = devices.filter(d => d.kind === 'npu')
  if (!neural.length) {
    const missing = new Option('NPU · Unavailable', '')
    missing.disabled = true
    select.add(missing)
  }
  if (!devices.some(d => d.id === prefs.computeDevice) && prefs.computeDevice !== 'auto') {
    const missing = new Option('Unavailable · ' + prefs.computeDevice, prefs.computeDevice)
    missing.disabled = true
    select.add(missing)
  }
  select.value = prefs.computeDevice
  select.title = select.selectedOptions[0]?.text || ''
  const memory = current.bytes ? ' · ' + (current.bytes / 2 ** 30).toFixed(1) + ' GiB' : ''
  $('deviceDetail').textContent = fallback || usingCPU ? 'Using CPU because the selected device is unavailable.' :
    current.kind === 'cpu' ? (info.gpuIssue || current.description) :
    current.key === 'coreml' ? info.npuInfo : current.name + ' · ' + current.backend + memory + (current.kind === 'integrated' && memory ? ' shared' : '')
  $('cpuThreads').replaceChildren(new Option('Automatic · ' + defaultThreads + ' threads', '0'),
    ...Array.from({ length: maxThreads }, (_, i) => new Option((i + 1) + (i ? ' threads' : ' thread'), String(i + 1))))
  $('cpuThreads').value = String(prefs.cpuThreads)
  $('threadDetail').textContent = maxThreads + ' available. Lower this to leave more CPU time for other apps.'
  $('npuStatus').textContent = !neural.length ? 'NPU unavailable' : neural.every(d => d.issue) ? 'NPU setup' : 'NPU ready'
  $('npuStatus').classList.toggle('unavailable', !neural.length)
  $('npuDetail').textContent = current.key === 'coreml' ? 'The compiled encoder is installed for this model.' : info.npuInfo
  const selected = devices.find(d => d.id === prefs.computeDevice)
  if (selected?.issue) $('npuDetail').textContent = selected.issue
  // The Rust app can fetch the NPU encoder for the chosen model.
  $('npuFiles').hidden = !info.npuDownload
  $('npuFiles').textContent = 'Download NPU files (' + (info.npuDownload / 1e9).toFixed(1) + ' GB)'
}
$('computeDevice').onchange = $('cpuThreads').onchange = () => saveSettings()
async function refreshDevices() {
  if (detecting || activity || testing) return
  detecting = true
  lastBenchmark = null
  $('scanDevices').textContent = 'Checking…'
  lockHardware()
  try {
    const info = await api.devices()
    data.compute = info
  } finally {
    detecting = false
    $('scanDevices').textContent = 'Refresh devices'
    renderTools()
  }
}
$('scanDevices').onclick = refreshDevices
$('testDevice').onclick = async () => {
  if ($('testDevice').disabled) return
  if (testing) {
    cancellingTest = true
    lockHardware()
    return api.cancelDeviceTest()
  }
  testing = true
  $('testDevice').textContent = 'Cancel test'
  lockHardware()
  const result = $('testResult')
  const npu = data.compute?.current?.kind === 'npu'
  result.replaceChildren(npu ? 'Preparing the NPU…' : 'Transcribing sample…', element('small', npu
    ? 'The first test on the NPU compiles the model for it, which can take a few minutes. Cancel test stops it.'
    : 'The first run can take longer while the model loads.'))
  try {
    const { device, seconds, text, cancelled } = await api.testDevice()
    if (cancelled || cancellingTest) {
      result.textContent = 'Test cancelled.'
      return
    }
    result.replaceChildren('8 s of audio in ' + seconds.toFixed(2) + ' s · ' + device,
      element('small', text))
  } catch (error) {
    if (cancellingTest) result.textContent = 'Test cancelled.'
    else result.replaceChildren('Device test failed', element('small', error.message.replace(/^Error invoking remote method '[^']+': Error: /, '')))
  } finally {
    testing = cancellingTest = false
    $('testDevice').textContent = 'Test device'
    renderHardware()
  }
}
api.cpuFallbackEvent(() => { usingCPU = true; renderTools() })
function renderTools() {
  renderHardware()
  $('cliStatus').textContent = tools.speech ? 'whisper-cli is ready' : data.mac ? 'Install with brew install whisper.cpp' : 'Install whisper-cli or use a build with Whisper included.'
  $('ffmpegStatus').textContent = tools.ffmpeg ? 'Ready to export GIF and MP4' : 'Install FFmpeg for GIF and MP4 exports.'
  const ready = tools.speech && data.settings.model
  const outside = routeText()
  $('speechReady').textContent = ready ? 'Ready on device' : 'Setup needed'
  $('speechReady').classList.toggle('warning', !ready)
  $('speechInfo').textContent = outside && activity !== 'practice' ? outside : ready ? 'Whisper · ' + data.settings.model.split('/').pop().replace(/^ggml-|\.bin$/g,'') +
    ' · ' + ($('language').selectedOptions[0]?.text || 'Auto') +
    (usingCPU || data.compute?.fallback ? ' · CPU fallback' : data.compute ? ' · ' + data.compute.current.name : '') : 'Choose a model in Speech settings'
  $('speechInfo').title = $('speechInfo').textContent
  renderSession()
  $('soundInfo').textContent = data.mac ? 'System audio requires macOS 14.2 or later and permission to capture. Select a virtual input as a fallback.' :
    tools.sound ? 'Default output works through PipeWire or PulseAudio. You can also select another audio input.' :
      'Install pulseaudio-utils for computer sound or choose another input.'
}
async function checkTools() {
  refreshDevices()
  $('minimizedRow').hidden = data.wayland
  // The Rust build always lets you drag an area on the frozen screen (except on Wayland).
  $('region').parentElement.hidden = !!(api.native && !data.wayland)
  $('windowInfo').textContent = data.wayland ? 'Use your desktop’s switch windows of an application shortcut.' :
    'Enable Next and Previous window above. Repeat within a second to cycle. ' + (data.mac ?
    'Requires Accessibility and Automation access. Cmd + the backtick key also works natively.' : 'Requires xdotool and xprop on X11.')
  if (data.wayland) windowKeys().catch(() => {})
  tools = await api.tools()
  renderTools()
}
$('checkTools').onclick = $('checkSpeech').onclick = checkTools

api.portalNoticeEvent(notify)
$('portal').onclick = () => applyState(api.waylandSession(!data.portal?.connected && !data.portal?.pending))
function renderSettings() {
  $('version').textContent = 'Desktop · ' + data.version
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
  $('login').disabled = !data.packaged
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
  $('shortcutHelp').textContent = 'Click a shortcut and press a modifier with a letter, digit or function key.' +
    (data.wayland ? ' Wayland may ask for approval. You can also bind --clipboard, --screenshot, --record or --transcribe in desktop settings.' : '')
  $('pasteHelp').textContent = 'Copy an entry, then paste with ' + (data.mac ? '⌘V.' : 'Ctrl+V.') +
    (data.portal?.connected ? ' Background clipboard connected.' : data.wayland ? ' Wayland may only share the latest copy when Toolbox has focus.' : '')
  $('root').textContent = data.root
  $('centerRow').hidden = data.wayland
  $('folderPaths').replaceChildren()
  for (const kind of ['Screenshot','Recording','Transcript']) {
    const row = element('div', '', 'row')
    row.append(description(kind + 's',settings.paths[kind] || 'Default library'),
      button('Choose folder', () => applyState(api.chooseFolder(kind))),
      button('Open ↗', () => api.folder(kind)))
    $('folderPaths').append(row)
  }
  $('resetPaths').disabled = !Object.keys(settings.paths).length
  const size = data.models.reduce((bytes,m) => bytes + (m.cached ? m.size : 0), data.speakerReady ? 29292449 : 0)
  $('spaceUsed').textContent = 'Downloaded speech models · ' + fileSize(size)
  $('clearSpeech').hidden = size === 0
  $('modelPath').textContent = settings.model || 'No model selected'
  const previous = $('models').value || data.models.find(m => settings.model.endsWith('ggml-' + m.id + '.bin'))?.id || 'base'
  $('models').replaceChildren(...data.models.map(m => new Option(
    m.id + ' · ' + Math.round(m.size / 1e6) + ' MB' + (m.cached ? ' · downloaded' : ''), m.id)))
  $('models').value = previous
  const large = data.models.some(m => m.id === 'large-v3-q5_0' && m.cached)
  $('largeModel').hidden = large
  $('speakerModel').hidden = data.speakerReady
  $('forgetSpeaker').hidden = !data.speakerReady
  $('speakers').disabled = !!activity || !data.speakerReady
  $('accuracy').disabled = !!activity || !large
  // Which device does the finished lines (Large skips the NPU), so live and final are both visible.
  $('accuracyInfo').textContent = 'Use slower Large v3 for finished lines' +
    (data.compute?.finalDevice ? ', on ' + data.compute.finalDevice : '') + '. Stopping may take longer.'
  $('models').onchange()
  renderTools()
  renderHelpdeskSettings()
}
$('models').onchange = () => {
  const cached = data.models.find(m => m.id === $('models').value)?.cached
  $('download').textContent = cached ? 'Use model' : 'Download'
  $('forget').hidden = !cached
}
$('forget').onclick = () => {
  if (confirm('Move this downloaded model to the trash?')) return applyState(api.forgetModel($('models').value))
}
$('resetPaths').onclick = () => applyState(api.chooseFolder('resetPaths'))
$('clearSpeech').onclick = () => {
  if (confirm('Move all downloaded Whisper and speaker models to the trash? Your transcripts and imported models are kept.'))
    return applyState(api.clearSpeech())
}
$('cancelDownload').onclick = () => api.cancelDownload()
api.progressEvent(value => { $('progress').value = value })
$('forgetSpeaker').onclick = () => {
  if (confirm('Move the speaker model to the trash?')) return applyState(api.forgetModel('speaker'))
}
$('download').onclick = () => downloadModel($('models').value)
$('speakerModel').onclick = () => downloadModel('speaker')
$('largeModel').onclick = () => downloadModel('large-v3-q5_0', true)
$('npuFiles').onclick = async () => {
  await downloadModel('npu')
  refreshDevices()
}
async function downloadModel(id, accuracy = false) {
  $('progress').value = 0
  $('downloadRow').hidden = false
  lockHardware()
  const controls = ['clearSpeech','download','models','speakerModel','largeModel','listen','forget','forgetSpeaker','npuFiles']
  for (const key of controls) $(key).disabled = true
  try {
    await applyState(api.download(id, accuracy))
    notify('Model verified and enabled')
  } finally {
    $('downloadRow').hidden = true
    lockHardware()
    for (const key of controls) $(key).disabled = false
  }
}
