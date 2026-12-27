// The renderer half of the Electron smoke test (main.cjs), for the parts the Rust build has.
window.addEventListener('DOMContentLoaded', () => (async () => {
  // Steps go to stdout, so a hang in CI shows where it stopped.
  const step = text => window.__TAURI_INTERNALS__.invoke('test_report', { text: 'smoke: ' + text, exit: false })
  await step('page loaded')
  await window.ready
  await step('state loaded')
  if (document.querySelectorAll('#snippets .row').length !== 3) throw Error('Missing snippets')
  for (const tab of document.querySelectorAll('nav button')) tab.click()
  if (document.querySelector('#settings').hidden) throw Error('Navigation failed')
  if (document.querySelectorAll('#keys button').length !== Object.keys(data.defaults).length) throw Error('Shortcut settings failed')
  for (const item of document.querySelectorAll('#settingsTabs button')) {
    item.click()
    if (document.getElementById(item.dataset.page + 'Page').hidden) throw Error('Settings navigation failed')
  }
  // HelpDesk shows nowhere until it is turned on, and then asks to connect.
  const helpdesk = [...document.querySelectorAll('[data-helpdesk]')]
  const seen = () => helpdesk.filter(node => getComputedStyle(node).display !== 'none').length
  if (!helpdesk.length || seen()) throw Error('HelpDesk should be hidden while it is off')
  $('helpdeskEnabled').checked = true
  await saveHelpdesk()
  if (!data.helpdesk.enabled || $('helpdeskChip').textContent !== 'Offline' || $('panelConnect').hidden || $('addressRow').hidden)
    throw Error('HelpDesk should ask to connect')
  if (getComputedStyle($('helpdeskPanel')).display === 'none') throw Error('The HelpDesk panel should show')
  $('helpdeskEnabled').checked = false
  await saveHelpdesk()
  if (data.helpdesk.enabled || seen()) throw Error('HelpDesk should hide again')
  await applyState(api.editFolder(null, 'Work / Staff'))
  renderFolders()
  if (!$('folders').querySelector('option[value="Work / Staff"]')) throw Error('Nested folders failed')
  await step('settings pages')
  await api.tools()
  await step('tools')
  // The practice calls come from inside the app, not from the source tree.
  if (!(await api.sampleCall()).includes('\n')) throw Error('Practice transcript missing')
  const practice = await api.practiceAudio('01-regning')
  if (!(practice.byteLength > 100000)) throw Error('Practice audio missing')
  await step('practice call files')
  await api.devices()
  await step('compute devices')
  await applyState(api.state())
  if (!$('computeDevice').querySelector('option[value="cpu"]')) throw Error('CPU selection unavailable')
  $('computeDevice').value = 'cpu'
  $('cpuThreads').value = '1'
  $('language').value = 'no'
  await saveSettings()
  if (data.settings.computeDevice !== 'cpu' || data.settings.cpuThreads !== 1) throw Error('Hardware preferences failed')
  if (data.settings.language !== 'no') throw Error('Speech settings failed')
  await step('settings saved')
  // Clipboard history: a copy and a snippet that pastes the clipboard back.
  $('history').checked = true
  await saveSettings()
  let changed = 0
  api.changedEvent(() => changed++)
  await new Promise(resolve => setTimeout(resolve, 100))
  await api.copyText('Toolbox smoke')
  await new Promise(resolve => setTimeout(resolve, 300))
  if (!changed) throw Error('No changed event after a copy')
  if (await api.snippet('{clipboard}!{cursor}?') !== 1) throw Error('Snippet caret failed')
  const copies = (await api.history()).map(c => c.text)
  if (copies.join('|') !== 'Toolbox smoke!?|Toolbox smoke') throw Error('Clipboard history failed: ' + copies.join('|'))
  await step('clipboard history')
  // The quick picker opens. A pick does nothing while it is not focused (Xvfb); where it has focus
  // (macOS), an unknown copy is refused.
  await api.quick()
  const picked = await api.pick('x').then(() => '', e => String(e && e.message || e))
  if (picked && !picked.includes('no longer available')) throw Error('Quick pick failed: ' + picked)
  await api.dismiss()
  await step('quick picker')
  // Screenshots come from Rust. macOS needs Screen Recording access, which CI does not grant.
  if (!data.mac) {
    const sources = await api.screenSources()
    const png = await api.grabScreen(sources[0].id)
    if (!sources[0].image.startsWith('data:image/png') || png[1] !== 0x50 || png[2] !== 0x4e) throw Error('Screenshot failed')
    await step('screenshot ' + sources.length + ' sources')
    // A saved screenshot opens in an editor window of its own, shown once its picture is drawn.
    await api.editCapture(await api.saveImage(png))
    const editor = () => window.__TAURI__.webviewWindow.WebviewWindow.getByLabel('editor-1')
    for (let i = 0; !(await (await editor())?.isVisible()); i++) {
      if (i > 100) throw Error('No editor window')
      await new Promise(resolve => setTimeout(resolve, 100))
    }
    await step('editor window')
    if ((await api.tools()).ffmpeg) {
      const before = (await api.list()).length
      await api.startRecording({ source: sources[0].id, area: [0, 0, 64, 48], fps: 10, mic: false, computer: false })
      await api.pauseRecording(true)
      await new Promise(resolve => setTimeout(resolve, 300))
      await api.pauseRecording(false)
      await new Promise(resolve => setTimeout(resolve, 1500))
      const { name, problem } = await api.stopRecording()
      const items = await api.list()
      const item = items.find(i => i.name === name)
      if (problem || !/\.webm$/.test(name) || items.length !== before + 1 || !(item?.size > 0)) throw Error('Recording failed: ' + name + ' ' + problem)
      await step('screen recording ' + item.size + ' bytes')
    } else await step('screen recording skipped (no FFmpeg)')
  }
  const status = await api.helpdesk('pause', { on: true })
  if (status.state !== 'off') throw Error('HelpDesk link should be off')
})().then(() => '', error => String(error?.message || error) + (error?.stack ? ' at ' + error.stack : ''))
  .then(result => window.__TAURI_INTERNALS__.invoke('smoke_result', { result })))
