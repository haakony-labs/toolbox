'use strict'
// The page of one screenshot editor window (editors.rs).
const api = window.toolbox
const $ = id => document.getElementById(id)
let data = { settings: {} }, timer

function notify(message, duration = 3500, problem = false) {
  clearTimeout(timer)
  const toast = $('toast')
  toast.textContent = message
  toast.classList.toggle('problem', problem)
  if (toast.matches(':popover-open')) toast.hidePopover()
  toast.hidden = false
  toast.showPopover()
  timer = setTimeout(hideToast, duration)
}
function hideToast() {
  if ($('toast').matches(':popover-open')) $('toast').hidePopover()
  $('toast').hidden = true
}
$('toast').onclick = hideToast
window.addEventListener('unhandledrejection', event => notify(String(event.reason?.message || event.reason), 8000, true))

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
  data = await api.state()
  editor.open(await createImageBitmap(new Blob([await api.editorImage()], { type: 'image/png' })))
  await api.editorReady()
})
