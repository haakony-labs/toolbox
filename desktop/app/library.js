'use strict'
let items = [], request = 0
const mediaUrl = name => (api.mediaBase || 'toolbox://media/') + encodeURIComponent(name)
// Call audio: webm from the Electron build, WAV from the Rust build.
const audioFile = name => /\.(weba|wav)$/.test(name)
const videoFile = name => /\.(webm|mp4)$/.test(name)
const fileSize = size => size < 1048576 ? Math.ceil(size / 1024) + ' KB' : (size / 1048576).toFixed(1) + ' MB'

async function refreshLibrary() {
  const version = ++request
  items = await api.list()
  if (version !== request) return
  if (!$('captures').hidden) renderMedia()
  if (!$('transcripts').hidden) renderTexts()
}

function fileActions(name, node) {
  node.append(button('Open ↗', () => api.open(name)), button('Reveal', () => api.reveal(name)),
    button('Trash', async () => {
      if (!confirm('Move ' + name + ' to the trash?')) return
      await api.trash(name)
      refreshLibrary()
    }))
}

function player(name, preview) {
  const node = element(videoFile(name) ? 'video' : 'img')
  if (videoFile(name)) {
    node.controls = preview
    node.preload = 'metadata'
    node.muted = !preview
  } else {
    node.alt = name
    node.loading = 'lazy'
  }
  node.src = mediaUrl(name)
  return node
}

$('closePreview').onclick = () => $('previewDialog').close()
$('previewDialog').onclose = () => $('preview').replaceChildren()
$('kind').onchange = renderMedia
function renderMedia() {
  const list = $('media')
  const filter = $('kind').value
  list.replaceChildren()
  for (const { name, size } of items) {
    if (name.endsWith('.txt') || audioFile(name) || (filter === 'video' ? !videoFile(name) : !name.endsWith(filter))) continue
    const card = element('article')
    const preview = button('', () => {
      $('preview').replaceChildren(player(name, true))
      $('previewDialog').showModal()
    })
    preview.title = 'Preview ' + name
    preview.append(player(name, false))
    const controls = element('div', '', 'tools')
    const [type, date, stamp] = name.split(' ')
    const details = [name.split('.').at(-1).toUpperCase(), fileSize(size), stamp?.slice(0,8).replaceAll('.',':')]
    card.append(preview, description(type + ' ' + date, details.join(' · ')), controls)
    if (name.endsWith('.png')) {
      const image = async () => new Blob([await api.readImage(name)], { type: 'image/png' })
      controls.append(button('Edit', async () => {
        if (await editor.discard()) {
          editor.open(await createImageBitmap(await image()))
          $('editor').scrollIntoView({ block: 'nearest' })
        }
      }), button('Copy', async () => {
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
  if (!list.childElementCount) list.append(element('div', 'No captures to show.', 'empty'))
}

async function trashAudio(name) {
  if (!confirm('Move the audio recording to the trash?')) return
  await api.trash(name)
  refreshLibrary()
}

let searchId = 0
$('transcriptSearch').oninput = renderTexts
async function renderTexts() {
  const id = ++searchId
  const words = $('transcriptSearch').value.toLowerCase().split(/\s+/).filter(Boolean)
  const list = $('texts')
  list.replaceChildren()
  for (const { name } of items.filter(i => i.name.endsWith('.txt'))) {
    const text = await api.readText(name).catch(() => null)
    if (id !== searchId) return
    if (text == null || !words.every(w => (name + ' ' + text).toLowerCase().includes(w))) continue
    const lines = text.trim().split('\n').filter(Boolean)
    const timed = lines.filter(line => /^\[\d+:\d\d:\d\d\]/.test(line))
    const speakers = new Set(timed.map(s => s.match(/^\[.+?\] ([^:]{1,50}): /)?.[1]).filter(Boolean))
    const subtitle = [timed.at(-1)?.slice(1,9), [...speakers].join(', '), timed[0]?.slice(11) || lines[0]].filter(Boolean).join(' · ')
    const row = element('div', '', 'row')
    row.append(description(name.slice(0,-4), subtitle), button('Read', () => openTranscript(text, { title: name.slice(0,-4), url: audio && mediaUrl(audio.name) })))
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
    row.append(description(name),player)
    fileActions(name,row)
    list.append(row)
  }
  if (!list.childElementCount) list.append(element('div', words.length ? 'No matching transcripts.' : 'No saved transcripts yet.', 'empty'))
}
