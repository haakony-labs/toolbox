'use strict'
const api = window.toolbox
const $ = id => document.getElementById(id)
let data = { settings: {} }, timer

function notify(message, duration = 3500) {
  clearTimeout(timer)
  $('toast').textContent = message
  $('toast').hidden = false
  timer = setTimeout(() => { $('toast').hidden = true }, duration)
}
window.addEventListener('unhandledrejection', event => notify(String(event.reason?.message || event.reason), 8000))
window.addEventListener('focus', async () => { data = await api.state() })
// Quitting closes this window twice (directly and through the main window): answer once.
let closing = false
api.actionEvent(async action => {
  if (action !== 'close' || closing) return
  closing = true
  try { await api.close(await editor.discard()) } finally { closing = false }
})
const ready = new Promise(resolve => document.addEventListener('DOMContentLoaded', resolve)).then(async () => {
  data = await api.state()
  editor.open(await createImageBitmap(new Blob([await api.image()], { type: 'image/png' })))
})
