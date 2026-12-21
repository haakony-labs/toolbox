// The renderer half of the Electron smoke test (main.cjs), for the parts the Rust build has.
window.addEventListener('DOMContentLoaded', () => (async () => {
  await window.ready
  if (document.querySelectorAll('#snippets .row').length !== 3) throw Error('Missing snippets')
  for (const tab of document.querySelectorAll('nav button')) tab.click()
  if (document.querySelector('#settings').hidden) throw Error('Navigation failed')
  if (document.querySelectorAll('#keys button').length !== Object.keys(data.defaults).length) throw Error('Shortcut settings failed')
  for (const item of document.querySelectorAll('#settingsTabs button')) {
    item.click()
    if (document.getElementById(item.dataset.page + 'Page').hidden) throw Error('Settings navigation failed')
  }
  await applyState(api.editFolder(null, 'Work / Staff'))
  renderFolders()
  if (!$('folders').querySelector('option[value="Work / Staff"]')) throw Error('Nested folders failed')
  await api.devices()
  await applyState(api.state())
  if (!$('computeDevice').querySelector('option[value="cpu"]')) throw Error('CPU selection unavailable')
  $('computeDevice').value = 'cpu'
  $('cpuThreads').value = '1'
  $('language').value = 'no'
  await saveSettings()
  if (data.settings.computeDevice !== 'cpu' || data.settings.cpuThreads !== 1) throw Error('Hardware preferences failed')
  if (data.settings.language !== 'no') throw Error('Speech settings failed')
  const status = await api.helpdesk('pause', { on: true })
  if (status.state !== 'off') throw Error('HelpDesk link should be off')
})().then(() => '', error => String(error?.message || error) + (error?.stack ? ' at ' + error.stack : ''))
  .then(result => window.__TAURI_INTERNALS__.invoke('smoke_result', { result })))
