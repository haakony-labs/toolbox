'use strict'
// Speech settings, Models and devices: which model and device does the live text, which does the
// finished lines, and the test that times every downloaded model on every device.
const modelNames = { tiny: 'Tiny', base: 'Base', small: 'Small', 'large-v3-turbo-q5_0': 'Large v3 Turbo', 'large-v3-q5_0': 'Large v3' }
// What each one is good for, in the order from fast to accurate.
const modelHints = { tiny: 'fastest, for trying things out', base: 'fast, with many mistakes', small: 'good on most PCs',
  'large-v3-turbo-q5_0': 'fast and accurate with a graphics card', 'large-v3-q5_0': 'most accurate, needs a fast graphics card' }
const megabytes = bytes => Math.round(bytes / 1e6) + ' MB'
const modelName = path => {
  const id = path.split(/[\\/]/).pop().replace(/^ggml-|\.bin$/g, '')
  return modelNames[id] || id
}
const deviceLabel = d => d.key === 'coreml' ? 'Core ML · Neural Engine eligible' : d.kind === 'cpu' ? 'CPU only' :
  (d.kind === 'npu' ? 'NPU' : d.kind === 'integrated' ? 'Integrated GPU' : 'GPU') + ' · ' + d.name
const shortDevice = kind => ({ npu: 'NPU', gpu: 'GPU', integrated: 'Integrated GPU', cpu: 'CPU' })[kind] || kind
const times = speed => (speed >= 10 ? Math.round(speed) : speed.toFixed(1)) + '×'
let progress = null

const testResults = () => data.settings.benchmarks?.results || []
const resultFor = (model, device) => testResults().find(r => r.model === model && r.device === device && r.speed)
const speedText = (model, device) => {
  const found = resultFor(model, device)
  return found ? ' · ' + times(found.speed) + ' real time' : ''
}

function fillModels(select, value, first) {
  const choices = data.models.filter(m => m.cached).map(m => m.path)
  // A .bin file chosen from elsewhere is listed too.
  for (const extra of [data.settings.model, data.settings.finalModel]) if (extra && !choices.includes(extra)) choices.push(extra)
  select.replaceChildren(...first, ...choices.map(path => new Option(modelName(path), path)))
  if (!choices.length) select.add(new Option('Download a model below', 'none'))
  select.value = value
  if (select.selectedIndex < 0) select.value = 'none'
  for (const option of select.options) if (option.value === 'none') option.disabled = true
}

function fillDevices(select, info, value) {
  const { devices, automatic } = info
  select.replaceChildren(new Option('Automatic · ' + automatic.name, 'auto'))
  for (const device of devices) {
    const duplicate = devices.some(other => other !== device && device.name === other.name)
    const option = new Option(deviceLabel(device) + (duplicate ? ' · ' + device.key : ''), device.id)
    option.disabled = !!device.issue
    option.title = device.issue || [device.backend, device.key].filter(Boolean).join(' · ')
    select.add(option)
  }
  if (!devices.some(d => d.kind === 'npu')) {
    const missing = new Option('NPU · Unavailable', '')
    missing.disabled = true
    select.add(missing)
  }
  if (!devices.some(d => d.id === value) && value !== 'auto') {
    const missing = new Option('Unavailable · ' + value, value)
    missing.disabled = true
    select.add(missing)
  }
  select.value = value
  select.title = select.selectedOptions[0]?.text || ''
}

function renderChoices() {
  const { settings, compute, recommended } = data
  const live = settings.model, finished = settings.finalModel || data.final.model
  const tested = !!recommended?.live
  fillModels($('liveModel'), settings.liveAuto ? 'auto' : live || 'none',
    [new Option('Automatic' + (settings.liveAuto && live ? ' · ' + modelName(live) : ''), 'auto')])
  fillModels($('finalModel'), settings.finalAuto ? 'auto' : finished,
    [new Option('Off', ''), new Option('Automatic' + (settings.finalAuto && data.final.model ? ' · ' + modelName(data.final.model) : ''), 'auto')])
  // The live model can't also be the one that corrects it.
  for (const option of $('finalModel').options) if (option.value && option.value === live) option.disabled = option.value !== $('finalModel').value
  if (!compute) {
    $('liveDetail').textContent = $('finalDetail').textContent = 'Looking for devices…'
    return
  }
  fillDevices($('computeDevice'), compute, settings.computeDevice)
  fillDevices($('finalDevice'), data.final.compute, settings.finalDevice)
  const { current, fallback } = compute
  const memory = current.bytes ? ' · ' + (current.bytes / 2 ** 30).toFixed(1) + ' GiB' + (current.kind === 'integrated' ? ' shared' : '') : ''
  $('liveDetail').textContent = settings.liveAuto && !tested ? 'Run the test below, and Toolbox chooses the model and device.' :
    fallback || usingCPU ? 'Using CPU because the selected device is unavailable.' :
    'The words you see while someone speaks. ' + (current.kind === 'cpu' ? 'CPU' + (compute.gpuIssue ? ' · ' + compute.gpuIssue : '') : current.name + ' · ' + current.backend + memory) +
      speedText(live, current.id)
  const device = data.final.compute.current
  $('finalDetail').textContent = data.final.model ? 'Each finished sentence is done again by ' + modelName(data.final.model) + ' on ' + device.name +
      speedText(data.final.model, device.id) + '. Stopping may take longer.' :
    settings.finalAuto ? tested ? 'Off: no larger model keeps up on this PC, so the live model does the finished sentences too.' : 'Run the test below, and Toolbox chooses the model and device.' :
    finished && finished === live ? 'Same model as the live text, so nothing is done twice.' : 'Off. The live model does the finished sentences too.'
}

function lockChoices(locked) {
  const { settings, compute } = data
  $('liveModel').disabled = $('finalModel').disabled = locked || !data.models.some(m => m.cached) && !settings.model
  $('computeDevice').disabled = locked || !compute || (settings.liveAuto && !!data.recommended?.live)
  $('finalDevice').disabled = locked || !compute || !data.final.model || settings.finalAuto
}

$('liveModel').onchange = () => {
  const value = $('liveModel').value
  return saveSettings(undefined, value === 'auto' ? { liveAuto: true } : { liveAuto: false, model: value })
}
$('finalModel').onchange = () => {
  const value = $('finalModel').value
  return saveSettings(undefined, value === 'auto' ? { finalAuto: true } : { finalAuto: false, finalModel: value })
}
$('computeDevice').onchange = () => saveSettings(undefined, { liveAuto: false })
$('finalDevice').onchange = $('cpuThreads').onchange = () => saveSettings()

// One row per model, one column per device: how many times faster than speech it runs.
function renderTest() {
  const running = testing && progress
  const results = running ? progress.results || [] : testResults().filter(r => r.model === data.settings.model || data.models.some(m => m.cached && m.path === r.model))
  const models = [...new Set(results.map(r => r.model))]
  const devices = [...new Map(results.map(r => [r.device, r])).values()]
  const picks = running ? null : data.recommended
  const table = $('testTable')
  table.hidden = !results.length
  const head = element('tr')
  head.append(element('th', 'Model'), ...devices.map(d => {
    const cell = element('th', shortDevice(d.kind))
    if (d.kind !== 'cpu') cell.append(element('small', d.deviceName))
    return cell
  }))
  table.replaceChildren(head, ...models.map(model => {
    const row = element('tr')
    row.append(element('th', modelName(model)), ...devices.map(device => {
      const found = results.find(r => r.model === model && r.device === device.device)
      const cell = element('td', found?.speed ? times(found.speed) : '–')
      if (!found) return cell
      cell.title = found.error || '8 seconds of speech in ' + found.seconds + ' s, after ' + found.load + ' s to start'
      const { live, final } = data.speeds
      cell.className = !found.speed ? 'none' : found.speed >= live ? 'live' : found.speed >= final ? 'final' : 'slow'
      const missing = found.error?.startsWith('Needs the NPU files') && data.models.find(m => m.path === model && m.npuBytes)
      if (missing && !testing) {
        const get = button('Get NPU files · ' + megabytes(missing.npuBytes), () => getNpuFiles(missing.id))
        get.disabled = !!activity
        cell.replaceChildren(get)
      } else if (found.error) cell.append(element('small', found.error))
      else cell.append(element('small', found.speed >= live ? 'Live and sentences' : found.speed >= final ? 'Sentences' : 'Too slow'))
      if (picks?.live?.model === model && picks.live.device === found.device) cell.append(element('b', 'Best for live'))
      if (picks?.final?.model === model && picks.final.device === found.device) cell.append(element('b', 'Best for sentences'))
      return cell
    }))
    return row
  }))
  if (running) return
  const { live, final, } = data.speeds
  const untested = results.length ? data.models.filter(m => m.cached && !models.includes(m.path)).map(m => modelName(m.path)) : []
  $('testInfo').hidden = !results.length
  $('testInfo').textContent = 'How many times faster than speech each one runs. Live text needs ' + live + '×, finished sentences ' + final + '×.' +
    (untested.length ? ' Not tested yet: ' + untested.join(', ') + '.' : '')
  $('usePicks').hidden = !picks?.live || (data.settings.liveAuto && data.settings.finalAuto)
}
$('usePicks').onclick = () => saveSettings(undefined, { liveAuto: true, finalAuto: true })

async function getNpuFiles(id) {
  if (!await downloadModel('npu', id)) return
  notify('NPU files ready. Run the test again to time them.')
  refreshDevices()
}

function testStatus(title, detail) { $('testResult').replaceChildren(title, element('small', detail)) }
function renderTestStatus() {
  if (testing) return
  const at = data.settings.benchmarks?.at
  if (!data.models.some(m => m.cached) && !data.settings.model) testStatus('Test models', 'Download a model below first.')
  else testStatus('Test models', (at ? 'Last tested ' + new Date(at).toLocaleString() + '. ' : '') +
    'Times every downloaded model on every device with sample audio. The PC is busy for a few minutes; the first run on the NPU takes longest.')
}
api.benchmarkProgressEvent?.(value => {
  if (!testing) return
  progress = { ...progress, ...value }
  if (value.running) testStatus('Testing ' + (value.done + 1) + ' of ' + value.total + ' · ' + value.running.replace(/^\S+/, id => modelNames[id] || id),
    'You can cancel at any time. Earlier results are kept.')
  renderTest()
})
$('testDevice').onclick = async () => {
  if ($('testDevice').disabled) return
  if (testing) {
    cancellingTest = true
    lockHardware()
    return api.cancelDeviceTest()
  }
  testing = true
  progress = { results: [] }
  $('testDevice').textContent = 'Cancel test'
  testStatus('Starting the test…', 'You can cancel at any time. Earlier results are kept.')
  lockHardware()
  let ended = ''
  try {
    const { state, cancelled } = await api.benchmark()
    data = state
    if (cancelled) ended = 'Test cancelled.'
  } catch (error) {
    ended = 'Test failed: ' + error.message
  } finally {
    testing = cancellingTest = false
    progress = null
    $('testDevice').textContent = 'Test models'
    renderSettings()
    if (ended) notify(ended)
  }
}
