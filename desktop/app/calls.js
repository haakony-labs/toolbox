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
// The first line of a transcript says when it was made. That alone is nothing to save.
const spokenText = text => text.replace(/^Transcript [^\n]*(\n+|$)/, '')
const unsavedCall = call => {
  const [text, saved] = call === shownCall ? [$('text').value, savedTranscript] : [call.text, call.saved]
  return text !== saved && !!spokenText(text).trim()
}
async function saveCall(call) {
  const text = call === shownCall ? $('text').value : call.text
  // Saved again, it stays the one file.
  call.file = await api.saveText(text, call.file)
  if (call === shownCall) {
    practiceExportable = false
    savedTranscript = text
    updateCount()
  } else {
    call.saved = text
    call.exportable = false
    renderCalls()
  }
}

// Start a new conversation in the editor. It takes the place of one where nothing was said.
function beginConversation(title, options = {}) {
  captureCall()
  const blank = shownCall && !spokenText(shownCall.text).trim() && !shownCall.options.url && !shownCall.live
  if (blank) calls.splice(calls.indexOf(shownCall), 1)
  shownCall = { id: ++callNumber }
  calls.push(shownCall)
  Object.assign(shownCall, { title, started: new Date(), text: '', saved: '', aliases: new Map(), options, live: false })
  resetConversation(options)
  $('text').value = savedTranscript = ''
  renderCalls()
  return shownCall
}

function showCall(call) {
  if (call === shownCall) return
  if (activity) return stopFirst()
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
  if (activity && call === shownCall) return stopFirst()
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

const timeOf = date => date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
let toldUnsaved = 0
function renderCalls() {
  const unsaved = unsavedCalls().length
  if (unsaved !== toldUnsaved) api.unsaved?.(toldUnsaved = unsaved)
  $('calls').replaceChildren(...calls.toReversed().map(call => {
    const item = element('div', '', 'callTab')
    item.setAttribute('role', 'listitem')
    item.classList.toggle('current', call === shownCall)
    const open = button('', () => showCall(call))
    open.setAttribute('aria-pressed', String(call === shownCall))
    open.append(element('strong', call.title), element('small', timeOf(call.started) + (call.live ? ' · live' : unsavedCall(call) ? ' · unsaved' : '')))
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
