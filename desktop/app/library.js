'use strict'
let items = [], request = 0
// With the time it was changed, so a picture that is saved again is not shown as it was before.
// Linux plays sound and video from an address of its own.
const mediaUrl = name => ((audioFile(name) || videoFile(name)) && data?.player || api.mediaBase || 'toolbox://media/') +
  encodeURIComponent(name) + '?' + Math.round(items.find(i => i.name === name)?.modified || 0)
// Call audio: webm from the Electron build, WAV from the Rust build.
const audioFile = name => /\.(weba|wav)$/.test(name)
const videoFile = name => /\.(webm|mp4)$/.test(name)
const fileSize = size => size < 1048576 ? Math.ceil(size / 1024) + ' KB' : (size / 1048576).toFixed(1) + ' MB'

api.libraryEvent?.(() => refreshLibrary())
async function refreshLibrary() {
  const version = ++request
  items = await api.list()
  if (version !== request) return
  const names = new Set(items.map(i => i.name))
  for (const name of known.keys()) if (!names.has(name)) known.delete(name)
  if (!$('captures').hidden) renderMedia()
  if (!$('transcripts').hidden) renderTexts()
}

// Files are named "Screenshot 2026-12-27 13.45.12.345.png". People get the date as they write it.
function dateOf(name) {
  const [, y, m, d, h, min, s] = name.match(/ (\d{4})-(\d\d)-(\d\d) (\d\d)\.(\d\d)\.(\d\d)/) || []
  return y ? new Date(y, m - 1, d, h, min, s).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : name.replace(/\.\w+$/, '')
}
function fileActions(name, node) {
  const reveal = button('Reveal', () => api.reveal(name)), trash = button('Trash', async () => {
    if (!await confirm('Move this ' + name.split(' ')[0].toLowerCase() + ' from ' + dateOf(name) + ' to the trash?')) return
    await api.trash(name)
    refreshLibrary()
  })
  reveal.title = 'Show the file in its folder'
  trash.title = 'Move to the trash'
  node.append(button('Open ↗', () => api.open(name)), reveal, trash)
}

function player(name, preview) {
  const node = element(videoFile(name) ? 'video' : 'img')
  if (videoFile(name)) {
    node.controls = preview
    node.preload = 'metadata'
    node.muted = !preview
    // An MP4 on a computer without the decoder for it, or a file that was cut off.
    node.onerror = () => node.replaceWith(element('span', preview ? 'This video can’t be played here. Close, then press Open to use another app.' : 'No preview', 'unplayable'))
  } else {
    node.alt = name
    node.loading = 'lazy'
  }
  if (videoFile(name) && !preview) {
    node.dataset.name = name
    inView.observe(node)
  } else node.src = mediaUrl(name)
  return node
}
// Images wait to load until they are near the window by themselves, videos don't.
const inView = new IntersectionObserver(entries => {
  for (const { target, isIntersecting } of entries) {
    if (!isIntersecting) continue
    inView.unobserve(target)
    target.src = mediaUrl(target.dataset.name)
  }
}, { rootMargin: '400px' })

$('closePreview').onclick = () => $('previewDialog').close()
$('previewDialog').onclose = () => $('preview').replaceChildren()
$('kind').onchange = renderMedia
function renderMedia() {
  const list = $('media')
  const filter = $('kind').value
  inView.disconnect()
  list.replaceChildren()
  for (const { name, size } of items) {
    if (name.endsWith('.txt') || audioFile(name) || (filter === 'video' ? !videoFile(name) : !name.endsWith(filter))) continue
    const card = element('article')
    const preview = button('', () => {
      $('preview').replaceChildren(player(name, true))
      $('previewDialog').showModal()
    })
    preview.title = 'Show larger'
    preview.setAttribute('aria-label', 'Show ' + name + ' larger')
    preview.append(player(name, false))
    const controls = element('div', '', 'tools')
    const details = [name.split(' ')[0], name.split('.').at(-1).toUpperCase(), fileSize(size)]
    card.append(preview, description(dateOf(name), details.join(' · ')), controls)
    if (name.endsWith('.png')) {
      const image = async () => new Blob([await api.readImage(name)], { type: 'image/png' })
      controls.append(button('Edit', () => api.editCapture(name)), button('Copy', async () => {
        await api.copyImage(new Uint8Array(await (await image()).arrayBuffer()))
        notify('Image copied')
      }))
    }
    if (name.endsWith('.webm')) {
      for (const format of ['gif','mp4']) controls.append(button(format.toUpperCase(), async event => {
        const control = event.currentTarget
        control.disabled = true
        notify('Converting…')
        try {
          await api.convert(name, format)
          await refreshLibrary()
          notify('Export saved')
        } finally { control.disabled = false }
      }))
    }
    if (!name.endsWith('.png')) controls.append(button('Copy file', async () => {
      await api.copyFile(name)
      notify('File copied')
    }))
    fileActions(name, controls)
    list.append(card)
  }
  if (!list.childElementCount) list.append(element('div', !filter ? 'No captures yet. Screenshots and recordings you save show here.' :
    'No ' + $('kind').selectedOptions[0].text.replace(/^[SV]/, s => s.toLowerCase()) + ' yet.', 'empty'))
}

async function trashAudio(name) {
  if (!await confirm('Move the audio recording to the trash?')) return
  await api.trash(name)
  refreshLibrary()
}

// The transcripts as read before, so a search doesn't read every file again for each letter typed.
const known = new Map()
async function transcript({ name, size, modified }) {
  const version = size + ' ' + modified, before = known.get(name)
  if (before?.version === version) return before
  const text = await api.readText(name).catch(() => null)
  if (text == null) return null
  const said = text.split('\n').map(turn).filter(line => line.name)
  const speakers = new Set(said.map(line => line.name))
  const subtitle = said.length ? [clock(said.at(-1).seconds), [...speakers].join(', '), said[0].text].filter(Boolean).join(' · ') :
    spokenText(text).trim().split('\n')[0] || 'Nothing was said'
  const found = { version, text, subtitle, search: (name + ' ' + dateOf(name) + ' ' + text).toLowerCase() }
  known.set(name, found)
  return found
}
let searchId = 0
$('transcriptSearch').oninput = renderTexts
async function renderTexts() {
  const id = ++searchId
  const words = $('transcriptSearch').value.toLowerCase().split(/\s+/).filter(Boolean)
  const texts = items.filter(i => i.name.endsWith('.txt')), read = await Promise.all(texts.map(transcript))
  if (id !== searchId) return
  // Filled apart, so the list doesn't blink empty in between.
  const list = document.createDocumentFragment()
  for (const [index, { name }] of texts.entries()) {
    if (!read[index] || !words.every(w => read[index].search.includes(w))) continue
    const { text, subtitle } = read[index]
    const row = element('div', '', 'row')
    row.append(description(dateOf(name), subtitle), button('Read', () => openTranscript(text, { title: dateOf(name), url: audio && mediaUrl(audio.name) })))
    fileActions(name, row)
    const audio = items.find(i => audioFile(i.name) && i.name.replace(/\.\w+$/, '.txt') === name)
    if (audio) {
      const player = element('audio')
      player.controls = true
      player.preload = 'none'
      player.src = mediaUrl(audio.name)
      row.append(player, button('Trash audio', () => trashAudio(audio.name)))
    }
    list.append(row)
  }
  // Files deleted or moved outside Toolbox can leave a standalone audio recording.
  for (const { name } of items.filter(i => audioFile(i.name))) {
    if (items.some(i => i.name === name.replace(/\.\w+$/, '.txt')) || !words.every(w => name.toLowerCase().includes(w))) continue
    const row = element('div', '', 'row')
    const player = element('audio')
    player.controls = true
    player.src = mediaUrl(name)
    row.append(description(dateOf(name), 'Only the sound is left'),player)
    fileActions(name,row)
    list.append(row)
  }
  $('transcriptSearch').hidden = !words.length && !list.childElementCount
  if (!list.childElementCount) list.append(element('div', words.length ? 'No matching transcripts.' :
    'No saved transcripts yet. Press Save on a transcript, or turn on Save text before you start.', 'empty'))
  $('texts').replaceChildren(list)
}
