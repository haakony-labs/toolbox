'use strict'
// The page of one screenshot editor window (editors.rs).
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

// The close button, the window's own close and quitting Toolbox all come here: ask once.
let closing = false
async function closeWindow() {
  if (closing) return
  closing = true
  try {
    data = await api.state()
    await api.editorClose(await editor.discard())
  } catch (error) {
    // Not saved, so not closed.
    await api.editorClose(false)
    throw error
  } finally { closing = false }
}
api.actionEvent(action => { if (action === 'close') closeWindow() })

window.addEventListener('DOMContentLoaded', async () => {
  editor.open(await createImageBitmap(new Blob([await api.editorImage()], { type: 'image/png' })))
  await api.editorReady()
})
