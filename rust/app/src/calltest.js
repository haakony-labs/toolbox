// --call-test: transcribes live sound for a set time through the real call path (Rust capture,
// phrases, the Whisper worker) and prints the transcript. Used with a virtual sound device.
window.addEventListener('DOMContentLoaded', () => (async () => {
  const report = (text, exit) => window.__TAURI_INTERNALS__.invoke('test_report', { text, exit })
  await window.ready
  if (window.__callTestPair) {
    // Pair the way an agent does: turn HelpDesk on, the address in its page, then Connect.
    let shown = ''
    api.helpdeskPairingEvent(code => { if (code) shown = code.code })
    const settled = async stage => {
      for (let i = 0; linkStage() !== stage && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 100))
      if (linkStage() !== stage || $('helpdeskChip').textContent !== stageWords[stage])
        throw Error('HelpDesk should be ' + stage + ', not ' + linkStage() + ' ' + linkProblem)
    }
    $('helpdeskEnabled').click()
    await settled('new')
    $('helpdeskTarget').value = window.__callTestPair
    await helpdeskConnect()
    await settled('connected')
    // Signed out, the panel beside the transcript offers Connect, which signs in at the known address.
    await $('helpdeskForget').onclick()
    await settled('new')
    tab('transcripts')
    if (!$('panelConnect').checkVisibility() || $('helpdeskOpen').checkVisibility()) throw Error('The panel should offer Connect while signed out')
    $('panelConnect').click()
    await settled('connected')
    if (!data.helpdesk?.enabled || !data.helpdesk.token) throw Error('Pairing did not save a key')
    await report('PAIRED ' + shown + ' ' + data.helpdesk.agent + ' ' + data.helpdesk.name + ' ' + data.helpdesk.url, false)
  }
  if (!data.settings.model) {
    // Download the model the way Speech settings do, from the test server in TOOLBOX_MODEL_BASE.
    let steps = 0
    api.progressEvent(() => steps++)
    await applyState(api.download('tiny'))
    await report('DOWNLOADED ' + data.settings.model.split(/[\\/]/).pop() + ' ' + steps + ' steps', false)
  }
  await api.devices()
  const test = await api.testDevice()
  if (!(test.seconds > 0) || !test.text.trim()) throw Error('Device test failed')
  await report('DEVICE TEST ' + test.device + ' ' + test.seconds.toFixed(1) + ' s', false)
  // The settings test, from its button: every model on every device, then the automatic picks.
  await refreshDevices()
  let running = 0
  api.benchmarkProgressEvent(() => running++)
  await $('testDevice').onclick()
  const timed = data.settings.benchmarks?.results || []
  const cells = $('testTable').querySelectorAll('td').length
  if (!running || !timed.some(r => r.speed > 0) || cells !== timed.length) throw Error('Model test failed: ' + JSON.stringify(timed))
  if (!data.settings.liveAuto || $('liveModel').value !== 'auto' || !data.settings.model) throw Error('The model is not chosen automatically')
  await report('MODEL TEST ' + timed.length + ' timed, live ' + $('liveModel').selectedOptions[0].text + ' | ' + $('computeDevice').selectedOptions[0].text +
    ' | finished ' + $('finalModel').selectedOptions[0].text, false)
  const second = data.models.find(m => m.id === 'base' && m.cached)
  if (second) {
    // Chosen by hand: one model for the live text, another for the finished sentences.
    $('liveModel').value = data.models.find(m => m.id === 'tiny').path
    await $('liveModel').onchange()
    $('finalModel').value = second.path
    await $('finalModel').onchange()
    if (data.settings.liveAuto || data.settings.finalAuto || data.final.model !== second.path || !data.accurate) throw Error('The models were not saved')
    await report('MODELS live ' + modelName(data.settings.model) + ', finished ' + modelName(data.final.model), false)
  }
  for (let i = 0; data.helpdesk?.enabled && linkStatus.state !== 'connected' && i < 100; i++)
    await new Promise(resolve => setTimeout(resolve, 100))
  if (data.helpdesk?.enabled) {
    // Check again: a new connection reads what HelpDesk allows afresh.
    await $('engineRefresh').onclick()
    for (let i = 0; linkStatus.state !== 'connected' && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 100))
    await report('REFRESHED ' + linkStatus.state, false)
  }
  $('speechMic').checked = true
  $('speechComputer').checked = true
  if (window.__callTestEngine) {
    // Phone calls transcribed by HelpDesk, chosen the way an agent does.
    const option = [...$('speechEngine').options].find(o => o.value === window.__callTestEngine)
    if (option.disabled || $('engineRow').hidden) throw Error('The engine is not offered: ' + option.textContent)
    $('speechEngine').value = window.__callTestEngine
    await saveSettings()
    await report('ENGINE ' + data.settings.speechEngine + ' ' + option.textContent + ' | ' + $('speechInfo').textContent, false)
  }
  if (data.helpdesk?.enabled) {
    // A meeting first: transcribed here, but HelpDesk hears nothing of it (checked in its log).
    if ($('callMode').hidden) throw Error('The phone call / meeting switch is not shown')
    $('callMode').querySelector('[data-mode=meeting]').click()
    $('saveAudio').checked = $('saveLive').checked = false
    await listen()
    await new Promise(resolve => setTimeout(resolve, 1500))
    if (route) throw Error('A meeting must not open the audio route')
    await stopSpeech()
    while (activity) await new Promise(resolve => setTimeout(resolve, 200))
    await report('MEETING ' + $('panelTitle').textContent + ' · ' + $('panelText').textContent, false)
    $('callMode').querySelector('[data-mode=call]').click()
  }
  $('saveAudio').checked = $('saveLive').checked = true
  await listen()
  if (activity !== 'transcribe') throw Error('Transcription did not start')
  if (window.__callTestEngine) await report('ROUTE ' + $('speechInfo').textContent, false)
  // Live text has to show while a sentence is still being spoken: call-test.sh checks how many did.
  const live = new Set()
  new MutationObserver(() => {
    for (const turn of liveTurns.querySelectorAll('[data-spoken]'))
      if (/\p{L}{2}/u.test(turn.querySelector('.utterance > div:last-child').textContent)) live.add(turn.dataset.spoken)
  }).observe(liveTurns, { childList: true })
  await report('LISTENING', false)
  const seconds = Number(new URLSearchParams(location.search).get('seconds')) || window.__callTestSeconds || 75
  await new Promise(resolve => setTimeout(resolve, seconds * 1000))
  if (window.__callTestEngine) await report('ROUTE ' + $('speechInfo').textContent, false)
  await stopSpeech()
  while (activity) await new Promise(resolve => setTimeout(resolve, 200))
  await report('LIVE TEXT in ' + live.size + ' sentences', false)
  const items = await api.list()
  await report('HELPDESK ' + linkStatus.state + ' ' + (linkStatus.agent || ''), false)
  await report('TRANSCRIPT\n' + $('text').value + '\nFILES ' + items.map(i => i.name.split('.').pop()).sort().join(','), true)
})().catch(error => window.__TAURI_INTERNALS__.invoke('test_report', { text: 'FAILED ' + (error?.message || error), exit: true })))
