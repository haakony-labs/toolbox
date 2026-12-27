'use strict'
const api = window.toolbox
const $ = id => document.getElementById(id)
let data, copies = [], editing, timer, activity = '', clockTimer

// A notice lies above everything, also an open dialog: showing it again brings it to the top.
function notify(message, duration = 3500, problem = false) {
  clearTimeout(timer)
  const toast = $('toast')
  toast.textContent = message
  toast.classList.toggle('problem', problem)
  toast.setAttribute('role', problem ? 'alert' : 'status')
  if (toast.matches(':popover-open')) toast.hidePopover()
  toast.hidden = false
  toast.showPopover()
  timer = setTimeout(hideToast, duration)
}
function hideToast() {
  clearTimeout(timer)
  if ($('toast').matches(':popover-open')) $('toast').hidePopover()
  $('toast').hidden = true
}
$('toast').onclick = hideToast

function failure(err) {
  const message = String(err.message || err).replace(/^Error invoking remote method '[^']+': Error: /, '')
  notify(message, Math.max(8000, message.length * 70), true)  // Long enough to read it.
}
window.addEventListener('unhandledrejection', event => failure(event.reason))

function element(tag, text, className) {
  const node = document.createElement(tag)
  if (text) node.textContent = text
  if (className) node.className = className
  return node
}

function button(label, click) {
  const node = element('button', label)
  node.onclick = click
  return node
}

function tab(id) {
  for (const section of document.querySelectorAll('main section')) section.hidden = section.id !== id
  for (const item of document.querySelectorAll('nav button')) {
    item.classList.toggle('current', item.dataset.tab === id)
    if (item.dataset.tab === id) item.setAttribute('aria-current', 'page')
    else item.removeAttribute('aria-current')
  }
  // Transcripts trades the menu labels for the conversation list; the icons still switch pages.
  document.body.classList.toggle('callsMode', id === 'transcripts')
  document.querySelector('main').scrollTop = 0
  if (id !== 'transcripts') {
    $('playback').pause()
    if (activity === 'practice') practiceAudio.pause()
  }
  if (id === 'clipboard') $('search').focus()
  if (id === 'captures' || id === 'transcripts') refreshLibrary()
}

// 1:05, or 1:02:05 once it has gone on for an hour.
const clock = seconds => timecode(seconds).replace(/^00:0?/, '')

// Reserve the session before awaiting permission dialogs or device initialization.
function setActivity(name) {
  activity = name
  if (!name && usingCPU) { usingCPU = false; renderTools() }
  lockHardware()
  api.activity(name)
  clearInterval(clockTimer)
  $('stop').hidden = !name || name === 'starting'
  $('shot').disabled = !!name && !api.native  // Toolbox takes its own screenshots, also during a call.
  for (const id of ['mic','computer','speechMic','speechComputer','region','fps','saveLive','saveAudio','clearSpeech','splitAfter','saveSound','language','drafts','speakerModel','forgetSpeaker','model','download','forget','phoneDevice','findPhones','speechEngine']) $(id).disabled = !!name
  $('speakers').disabled = !!name || !data.speakerReady
  $('record').disabled = !!name && name !== 'record'
  $('record').textContent = name === 'record' ? 'Stop recording' : 'Record screen'
  $('listen').disabled = !!name && name !== 'transcribe'
  $('listen').textContent = name === 'transcribe' ? 'Stop transcription' : 'Start transcription'
  $('text').readOnly = ['transcribe','import','practice'].includes(name)
  document.querySelector('.callTools').hidden = name === 'practice'
  $('practiceBar').hidden = name !== 'practice'
  if (name === 'practice') {
    $('listen').disabled = false
    $('listen').textContent = 'Stop sample'
  }
  for (const id of ['editText','demo','example','openAudio','rerun','pasteText','saveText'])
    $(id).disabled = !!name
  $('newText').disabled = !!name && name !== 'transcribe'
  $('newText').title = name === 'transcribe' ? 'Start the next conversation without stopping' : ''
  renderCalls()
  renderSession()
  if (!name || name === 'starting') return
  const start = Date.now()
  function tick() {
    const sec = Math.floor((Date.now() - start) / 1000)
    if (name === 'transcribe') $('sessionState').textContent = 'Live · ' + clock(sec)
    $('stop').textContent = '■ Stop  ' + clock(sec)
  }
  tick()
  clockTimer = setInterval(tick, 1000)
}

function description(title, subtitle) {
  const node = element('div', title, 'description')
  if (subtitle) node.append(element('small', subtitle))
  return node
}

async function copy(item, snippet) {
  if (snippet) await api.snippet(item.text)
  else await api.copy(item.id)
  notify('Copied. Paste with ' + (data.mac ? '⌘V' : 'Ctrl+V') + '.')
}

function renderClips() {
  const query = $('search').value.toLowerCase().trim()
  const matches = s => s.toLowerCase().includes(query)
  const history = $('copies')
  const saved = $('snippets')
  history.replaceChildren()
  saved.replaceChildren()
  $('clear').hidden = !copies.length
  for (const item of copies.filter(c => matches(c.text))) {
    const row = element('div', '', 'row')
    if (item.preview) {
      const img = element('img')
      img.src = item.preview
      img.alt = 'Clipboard preview'
      row.append(img)
    }
    row.append(description(item.text), button('Copy', () => copy(item)))
    if (!item.preview && !item.files) row.append(button('Save snippet', () => edit(null, item.text)))
    row.append(button('Remove', () => api.remove(item.id)))
    history.append(row)
  }
  if (!history.childElementCount) {
    const empty = element('div', query && copies.length ? 'No matching copies.' : 'Nothing copied yet. Copy text or a picture in any app, and it shows here.', 'empty')
    if (!data.settings.history) {
      empty.textContent = 'History is off. Turn it on to keep your recent copies in memory while Toolbox runs.'
      empty.append(button('Turn on', () => {
        $('history').checked = true
        return saveSettings()
      }))
    }
    history.append(empty)
  }
  for (const item of data.snippets.filter(s => (!$('folders').value || s.group === $('folders').value) && matches([s.group, s.name, s.text].join(' ')))) {
    const row = element('div', '', 'row')
    row.draggable = true
    row.ondragstart = event => dragItem(event, 'snippet', item)
    row.append(description(item.name, [item.group, item.text].filter(Boolean).join('  ·  ')),
      button('Copy', () => copy(item, true)), button('Edit', () => edit(item)))
    saved.append(row)
  }
  if (!saved.childElementCount) saved.append(element('div', query ? 'No matching snippets.' :
    $('folders').value ? 'No snippets in this folder.' : 'No snippets yet. Save a text you use often, and it is always a click away.', 'empty'))
}

function edit(item, text = '') {
  editing = item
  $('snippetTitle').textContent = item ? 'Edit snippet' : 'New snippet'
  $('name').value = item?.name || ''
  $('group').value = item?.group || $('folders').value
  $('body').value = item?.text || text
  $('delete').hidden = !item
  snippetBefore = snippetText()
  $('snippetDialog').showModal()
  $('name').focus()
}
// What was typed is only thrown away when the user says so.
let snippetBefore = ''
const snippetText = () => ['name', 'group', 'body'].map(id => $(id).value).join('\0')
async function leaveSnippet() {
  if (snippetText() === snippetBefore || await confirm('Discard what you typed in this snippet?')) $('snippetDialog').close()
}

// Toolbox neither quits nor restarts for an update while something half written is open here.
let folderBefore = '', typing = false
function tellTyping() {
  const now = ($('snippetDialog').open && snippetText() !== snippetBefore) || ($('folderDialog').open && $('folderPath').value !== folderBefore)
  if (now !== typing) api.typing?.(typing = now)
}
for (const id of ['snippetDialog', 'folderDialog']) for (const event of ['input', 'close']) $(id).addEventListener(event, tellTyping)

async function submit(value) {
  data = await api.edit(editing, value)
  $('folders').value = ''
  renderFolders()
  $('snippetDialog').close()
  $('search').value = ''
  renderClips()
}

async function refreshHistory() {
  copies = await api.history()
  renderClips()
}

const underWay = { transcribe: 'the transcription', import: 'the transcription', practice: 'the sample call', record: 'the recording' }
const stopFirst = () => notify('Stop ' + (underWay[activity] || 'what is running') + ' first.')
function action(name) {
  if (name === 'leave') return askToLeave()
  if (name === 'busy') return stopFirst()
  if (name === 'typing') return notify('Save or cancel what you are writing first.')
  if (document.querySelector('dialog[open]')) return notify('Close the open dialog first.')
  if (name === 'clipboard' || name === 'settings') return tab(name)
  tab(name === 'transcribe' ? 'transcripts' : 'captures')
  $(name === 'transcribe' ? 'listen' : 'record').click()
}

// Quitting, or restarting for an update, with transcripts that were never saved (leave.rs asks).
function askToLeave() {
  const unsaved = unsavedCalls()
  if (!unsaved.length) return api.leave(true)
  if ($('leaveDialog').open) return
  tab('transcripts')
  const one = unsaved.length === 1
  $('leaveHeading').textContent = one ? 'Save this transcript before quitting?' : 'Save ' + unsaved.length + ' transcripts before quitting?'
  $('leaveNames').replaceChildren(...unsaved.map(call => element('li', call.title + ' · ' + timeOf(call.started))))
  $('leaveText').textContent = one ? 'It is lost if you quit without saving.' : 'They are lost if you quit without saving.'
  $('leaveSave').textContent = one ? 'Save and quit' : 'Save all and quit'
  $('leaveDialog').returnValue = ''
  $('leaveDialog').showModal()
}
$('leaveDialog').onclose = async () => {
  const choice = $('leaveDialog').returnValue
  if (choice !== 'save') return api.leave(choice === 'drop')
  try {
    for (const call of unsavedCalls()) await saveCall(call)
    await api.leave(true)
  } catch (error) {
    failure(error)
    await api.leave(false)
  }
}

const mac = navigator.platform.startsWith('Mac')
for (const [index, node] of document.querySelectorAll('nav button').entries()) {
  node.onclick = () => tab(node.dataset.tab)
  const name = node.textContent.trim()
  node.title = name + ' · ' + (mac ? '⌘' : 'Ctrl+') + (index + 1)
  node.setAttribute('aria-label', name)
}
// The keys most programs have: Ctrl+1 to 4 for the pages, Ctrl+F to search the page, Ctrl+S to save.
window.addEventListener('keydown', event => {
  if (!(mac ? event.metaKey : event.ctrlKey) || event.altKey || event.shiftKey || document.querySelector('dialog[open]')) return
  const key = event.key.toLowerCase(), page = document.querySelectorAll('nav button')[Number(key) - 1]
  const search = [$('search'), $('transcriptSearch')].find(field => field.checkVisibility())
  if (page) page.click()
  else if (key === 'f' && search) {
    search.scrollIntoView({ block: 'nearest' })
    search.select()
  } else if (key === 's' && !$('transcripts').hidden) $('saveText').click()
  else return
  event.preventDefault()
})
for (const node of document.querySelectorAll('.folder')) node.onclick = () => api.folder(node.dataset.kind || 'library')
$('search').oninput = renderClips
$('search').onkeydown = e => {
  if (e.key === 'Enter') document.querySelector('#clipboard .row button')?.click()
}
$('add').onclick = () => edit(null)
$('clear').onclick = async () => { if (await confirm('Remove all recent copies? Snippets stay.')) api.clear() }
$('cancel').onclick = leaveSnippet
$('snippetDialog').oncancel = event => { event.preventDefault(); leaveSnippet() }
$('snippetDialog').onclose = () => { $('snippetForm').reset(); editing = null }
$('delete').onclick = async () => { if (await confirm('Delete this snippet?')) submit(null) }
$('snippetForm').onsubmit = e => {
  e.preventDefault()
  if ($('name').value.trim()) submit({ name: $('name').value, group: $('group').value, text: $('body').value })
}
$('stop').onclick = () => activity === 'practice' ? endPractice() : activity === 'import' ? stopImport() : action(activity)
$('quit').onclick = () => api.quit()
api.changedEvent(() => { if (data) refreshHistory() })
api.actionEvent(name => window.ready.then(() => action(name)))
window.ready = new Promise(resolve => window.addEventListener('DOMContentLoaded', resolve)).then(() => api.state()).then(async state => {
  data = state
  showDamaged()
  checkTools()
  renderSettings()
  renderFolders()
  renderCalls()
  await refreshHistory()
})

// Settings or snippets that could not be read at the start. The file is kept, so nothing is lost yet.
function showDamaged() {
  const { settings, snippets } = data.damaged || {}, kept = [settings, snippets].filter(Boolean)
  if (!kept.length) return
  $('damaged').firstElementChild.textContent = (settings && snippets ? 'Your settings and snippets' : settings ? 'Your settings' : 'Your snippets') +
    ' could not be read, so Toolbox starts with the standard ones. What was there is kept as ' + kept.map(name => '“' + name + '”').join(' and ') + '.'
  $('damaged').hidden = false
}
$('showDamaged').onclick = () => api.folder('config')
$('hideDamaged').onclick = () => { $('damaged').hidden = true }

let currentFolder
function showFolder(folder) {
  currentFolder = folder
  $('folderTitle').textContent = folder ? 'Edit folder' : 'New folder'
  $('folderPath').value = folder?.group || ($('folders').value ? $('folders').value + ' / ' : '')
  $('deleteFolder').hidden = !folder
  folderBefore = $('folderPath').value
  $('folderDialog').showModal()
  $('folderPath').focus()
}
$('addFolder').onclick = () => showFolder(null)
$('editFolder').onclick = () => showFolder(data.folders.find(f => f.group === $('folders').value))
$('cancelFolder').onclick = () => $('folderDialog').close()
async function saveFolder(name) {
  data = await api.editFolder(currentFolder,name)
  $('folderDialog').close()
  renderFolders()
  $('folders').value = name ? name.split('/').map(n => n.trim()).filter(Boolean).join(' / ') : ''
  $('folders').onchange()
}
$('folderForm').onsubmit = e => { e.preventDefault(); saveFolder($('folderPath').value) }
$('deleteFolder').onclick = () => saveFolder(null)

let dragged
function dragItem(event, kind, item) {
  dragged = { kind, item }
  event.dataTransfer.effectAllowed = 'move'
  event.dataTransfer.setData('application/x-toolbox-item',kind)
}
window.addEventListener('dragend', () => { dragged = null })
function renderFolderStrip() {
  const strip = $('folderStrip'), focused = strip.contains(document.activeElement)
  strip.replaceChildren()
  if (!data.folders.length) return
  for (const folder of [{ group:'' }, ...data.folders]) {
    const chip = button(folder.group || 'All snippets', () => {
      $('folders').value = folder.group
      $('folders').onchange()
    })
    chip.classList.toggle('current', folder.group === $('folders').value)
    chip.setAttribute('aria-pressed', String(folder.group === $('folders').value))
    chip.draggable = !!folder.group
    chip.ondragstart = e => dragItem(e,'folder',folder)
    chip.ondragover = event => { if (dragged) event.preventDefault() }
    chip.ondrop = async event => {
      if (!dragged) return
      event.preventDefault()
      const {kind, item} = dragged
      const group = folder.group
      if (kind === 'folder') {
        const name = [group,item.group.split(' / ').at(-1)].filter(Boolean).join(' / ')
        if (group === item.group || name === item.group) return
        data = await api.editFolder(item,name)
      } else data = await api.edit(item, { ...item, group })
      $('folders').value = group
      $('folders').onchange()
    }
    strip.append(chip)
  }
  if (focused) strip.querySelector('.current')?.focus()
}
