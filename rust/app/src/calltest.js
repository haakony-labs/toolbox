// --call-test: transcribes live sound for a set time through the real call path (Rust capture,
// phrases, the Whisper worker) and prints the transcript. Used with a virtual sound device.
window.addEventListener('DOMContentLoaded', () => (async () => {
  const report = (text, exit) => window.__TAURI_INTERNALS__.invoke('test_report', { text, exit })
  await window.ready
  if (window.__callTestPair) {
    // Pair the way an agent does: the address in the HelpDesk page, then Connect.
    let shown = ''
    api.helpdeskPairingEvent(code => { if (code) shown = code.code })
    $('helpdeskTarget').value = window.__callTestPair
    await helpdeskConnect()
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
  for (let i = 0; data.helpdesk?.enabled && linkStatus.state !== 'connected' && i < 100; i++)
    await new Promise(resolve => setTimeout(resolve, 100))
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
    await report('MEETING ' + $('helpdeskChip').textContent, false)
    $('callMode').querySelector('[data-mode=call]').click()
  }
  $('saveAudio').checked = $('saveLive').checked = true
  await listen()
  if (activity !== 'transcribe') throw Error('Transcription did not start')
  if (window.__callTestEngine) await report('ROUTE ' + $('speechInfo').textContent, false)
  await report('LISTENING', false)
  const seconds = Number(new URLSearchParams(location.search).get('seconds')) || window.__callTestSeconds || 75
  await new Promise(resolve => setTimeout(resolve, seconds * 1000))
  if (window.__callTestEngine) await report('ROUTE ' + $('speechInfo').textContent, false)
  await stopSpeech()
  while (activity) await new Promise(resolve => setTimeout(resolve, 200))
  const items = await api.list()
  await report('HELPDESK ' + linkStatus.state + ' ' + (linkStatus.agent || ''), false)
  await report('TRANSCRIPT\n' + $('text').value + '\nFILES ' + items.map(i => i.name.split('.').pop()).sort().join(','), true)
})().catch(error => window.__TAURI_INTERNALS__.invoke('test_report', { text: 'FAILED ' + (error?.message || error), exit: true })))
