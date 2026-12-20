'use strict'
const api = window.toolbox
const $ = id => document.getElementById(id)
let data, copies = [], editing, timer, activity = '', clockTimer

function notify(message, duration = 3500) {
  clearTimeout(timer)
  $('toast').textContent = message
  $('toast').hidden = false
  timer = setTimeout(() => { $('toast').hidden = true }, duration)
}

function failure(err) {
  const message = String(err.message || err).replace(/^Error invoking remote method '[^']+': Error: /, '')
  notify(message, 8000)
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
  for (const item of document.querySelectorAll('nav button')) item.classList.toggle('current', item.dataset.tab === id)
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

// Reserve the session before awaiting permission dialogs or device initialization.
function setActivity(name) {
  activity = name
  if (!name && usingCPU) { usingCPU = false; renderTools() }
  lockHardware()
  api.activity(name)
  clearInterval(clockTimer)
  $('stop').hidden = !name || name === 'starting'
  $('shot').disabled = !!name && !data.snip
  for (const id of ['mic','computer','speechMic','speechComputer','region','fps','saveLive','saveAudio','clearSpeech','splitAfter','saveSound','language','drafts','speakerModel','largeModel','forgetSpeaker','model','download','forget','phoneDevice','findPhones']) $(id).disabled = !!name
  $('speakers').disabled = !!name || !data.speakerReady
  $('accuracy').disabled = !!name || !data.models.some(m => m.id === 'large-v3-q5_0' && m.cached)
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
    if (name === 'transcribe') $('sessionState').textContent = 'Live · ' + timecode(sec)
    $('stop').textContent = '■ Stop  ' + Math.floor(sec / 60) + ':' + String(sec % 60).padStart(2, '0')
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
  $('clear').disabled = !copies.length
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
    const empty = element('div', query ? 'No matching copies.' : 'Copy text or an image to get started.', 'empty')
    if (!data.settings.history) {
      empty.textContent = 'History is off. Keep recent copies in memory while Toolbox runs.'
      empty.append(button('Enable history', () => {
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
  if (!saved.childElementCount) saved.append(element('div', query ? 'No matching snippets.' : 'No snippets yet.', 'empty'))
}

function edit(item, text = '') {
  editing = item
  $('snippetTitle').textContent = item ? 'Edit snippet' : 'New snippet'
  $('name').value = item?.name || ''
  $('group').value = item?.group || $('folders').value
  $('body').value = item?.text || text
  $('delete').hidden = !item
  $('snippetDialog').showModal()
  $('name').focus()
}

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

function action(name) {
  if (document.querySelector('dialog[open]')) return
  if (name === 'busy') return notify('Stop the active session before quitting.')
  if (name === 'clipboard' || name === 'settings') return tab(name)
  tab(name === 'transcribe' ? 'transcripts' : 'captures')
  if (name === 'screenshotDelay') return $('shot').disabled || screenshot(true)
  $(name === 'transcribe' ? 'listen' : name === 'record' ? 'record' : 'shot').click()
}

for (const node of document.querySelectorAll('nav button')) {
  node.onclick = () => tab(node.dataset.tab)
  node.title = node.textContent.trim()
  node.setAttribute('aria-label', node.title)
}
for (const node of document.querySelectorAll('.folder')) node.onclick = () => api.folder(node.dataset.kind || 'library')
$('search').oninput = renderClips
$('search').onkeydown = e => {
  if (e.key === 'Enter') document.querySelector('#clipboard .row button')?.click()
}
$('add').onclick = () => edit(null)
$('clear').onclick = () => api.clear()
$('cancel').onclick = () => $('snippetDialog').close()
$('snippetDialog').onclose = () => { $('snippetForm').reset(); editing = null }
$('delete').onclick = () => { if (confirm('Delete this snippet?')) submit(null) }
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
  checkTools()
  renderSettings()
  renderFolders()
  await refreshHistory()
})

let currentFolder
function showFolder(folder) {
  currentFolder = folder
  $('folderTitle').textContent = folder ? 'Edit folder' : 'New folder'
  $('folderPath').value = folder?.group || ($('folders').value ? $('folders').value + ' / ' : '')
  $('deleteFolder').hidden = !folder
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
  const strip = $('folderStrip')
  strip.replaceChildren()
  if (!data.folders.length) return
  for (const folder of [{ group:'' }, ...data.folders]) {
    const chip = button(folder.group || 'All snippets', () => {
      $('folders').value = folder.group
      $('folders').onchange()
    })
    chip.classList.toggle('current', folder.group === $('folders').value)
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
}
