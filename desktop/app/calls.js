'use strict'
// Conversations of this run. Starting or opening one adds a tab instead of replacing the editor,
// so no transcript is lost and nothing asks first. Unsaved ones are marked and checked at quit.
let callNumber = 1
let shownCall = { id: callNumber, title: 'New transcript', started: new Date(), text: '', saved: '', aliases: new Map(), options: {}, live: false }
const calls = [shownCall]

function captureCall() {
  if (!shownCall) return
  shownCall.text = $('text').value
  shownCall.saved = savedTranscript
  shownCall.aliases = new Map(aliases)
  shownCall.exportable = practiceExportable
}
const unsavedCall = call => call === shownCall ? $('text').value !== savedTranscript : call.text !== call.saved

// Start a new conversation in the editor. An empty, untouched one is reused rather than left behind.
function beginConversation(title, options = {}) {
  captureCall()
  const blank = shownCall && !shownCall.text.trim() && !shownCall.options.url && !shownCall.live
  if (!blank) {
    shownCall = { id: ++callNumber }
    calls.push(shownCall)
  } else if (shownCall.options.file) URL.revokeObjectURL(shownCall.options.url)
  Object.assign(shownCall, { title, started: new Date(), text: '', saved: '', aliases: new Map(), options, live: false })
  resetConversation(options)
  $('text').value = savedTranscript = ''
  renderCalls()
  return shownCall
}

function showCall(call) {
  if (call === shownCall) return
  if (activity) return notify('Finish the current session first.')
  captureCall()
  shownCall = call
  resetConversation(call.options)
  for (const [key, value] of call.aliases) aliases.set(key, value)
  $('text').value = call.text
  savedTranscript = call.saved
  practiceExportable = call.exportable
  $('text').scrollTop = 0
  updateCount()
  renderCalls()
}

async function closeCall(call) {
  if (activity && call === shownCall) return notify('Finish the current session first.')
  if (unsavedCall(call) && !await confirm('Discard the unsaved transcript "' + call.title + '"?')) return
  const index = calls.indexOf(call)
  calls.splice(index, 1)
  if (call.options.file) URL.revokeObjectURL(call.options.url)
  if (call !== shownCall) return renderCalls()
  shownCall = null
  const next = calls[Math.min(index, calls.length - 1)]
  if (next) showCall(next)
  else {
    beginConversation('New transcript')
    updateCount()
  }
}

function renderCalls() {
  $('calls').replaceChildren(...calls.toReversed().map(call => {
    const item = element('div', '', 'callTab')
    item.setAttribute('role', 'listitem')
    item.classList.toggle('current', call === shownCall)
    const open = button('', () => showCall(call))
    open.setAttribute('aria-pressed', String(call === shownCall))
    const time = call.started.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
    open.append(element('strong', call.title), element('small', time + (call.live ? ' · live' : unsavedCall(call) ? ' · unsaved' : '')))
    open.title = call.title + ' · ' + call.started.toLocaleString()
    const close = button('×', () => closeCall(call))
    close.className = 'quiet'
    close.setAttribute('aria-label', 'Close ' + call.title)
    close.disabled = !!activity && call === shownCall
    item.append(open, close)
    return item
  }))
}
const unsavedCalls = () => calls.filter(unsavedCall)
