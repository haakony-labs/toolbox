const { clipboard, ClipboardItem, nativeImage } = require('electron')
const { createHash } = require('node:crypto')
const { fileURLToPath } = require('node:url')
const { basename } = require('node:path')
const { History, isPrivate, expand } = require('./core.cjs')

const gnome = 'electron application/osclipboard;format="x-special/gnome-copied-files"'
const limit = 16 * 1024 * 1024
async function readItem() {
  const items = await clipboard.read()
  if (isPrivate(items.flatMap(item => item.types))) return
  return items[0]
}

async function read(settings) {
  const item = await readItem()
  if (!item) return []
  for (const type of ['text/uri-list', gnome, 'image/png', 'text/plain']) {
    if (!item.types.includes(type)) continue
    if (type === 'image/png' && !settings.keepImages) return []
    const blob = await item.getType(type)
    if (blob.size > limit) return []
    if (type === 'image/png') return [type, Buffer.from(await blob.arrayBuffer())]
    const text = await blob.text()
    if (type === 'text/plain') return [type, text]
    const urls = text.split(/\r?\n/).filter(s => s.startsWith('file:///'))
    if (urls.length) return settings.keepFiles ? ['files', urls.join('\n')] : []
  }
  return []
}

async function write(type, data) {
  if (type === 'text/plain') return clipboard.writeText(data)
  if (type === 'files') {
    // Always restore a copy, even when the original operation was Cut.
    const formats = { 'text/uri-list': data.replaceAll('\n', '\r\n') + '\r\n' }
    if (process.platform === 'linux') formats[gnome] = new Blob(['copy\n' + data])
    return clipboard.write([new ClipboardItem(formats)])
  }
  await clipboard.write([new ClipboardItem({ [type]: new Blob([data], { type }) })])
}

function monitor(settings, changed) {
  const history = new History()
  let busy = false, generation = 0
  let lastPng, imagePixels
  function observe(type, data) {
    if (!settings.history) return
    // Clipboard owners may re-encode the PNG. Compare decoded pixels, caching only hashes.
    if (type === 'image/png' && data?.length) {
      const digest = createHash('sha256').update(data).digest('hex')
      if (digest !== lastPng) {
        const image = nativeImage.createFromBuffer(data)
        const { width, height } = image.getSize()
        if (!width || !height) return
        imagePixels = createHash('sha256').update(width + 'x' + height).update(image.toBitmap()).digest()
        lastPng = digest
      }
    }
    if (history.observe(type, data, settings.capacity, type === 'image/png' ? imagePixels : data)) changed()
  }
  async function poll() {
    if (busy || !settings.history) return
    busy = true
    const current = generation
    try {
      const [type, data] = await read(settings)
      if (current === generation) observe(type, data)
    } catch {
      // The clipboard owner can disappear mid-read, especially on Wayland.
    } finally { busy = false }
  }
  async function put(type, data) {
    await write(type, data)
    generation++
    if (type === 'files' && !settings.keepFiles) return
    if (type === 'image/png' && !settings.keepImages) return
    if (data.length <= limit) observe(type, data)
  }
  return {
    poll, observe,
    clear() {
      generation++
      history.clear()
      changed()
    },
    trim() {
      generation++
      for (const { id, type } of history.items) {
        if ((type === 'files' && !settings.keepFiles) || (type === 'image/png' && !settings.keepImages)) history.remove(id)
      }
      history.items.splice(settings.capacity)
      changed()
    },
    remove(id) {
      history.remove(id)
      changed()
    },
    list() {
      return history.items.map(({ id, type, data }) => {
        if (type === 'text/plain') return { id, text: data }
        if (type === 'files') {
          const names = data.split('\n').map(url => {
            try { return basename(fileURLToPath(url)) } catch { return url }
          })
          return { id, files: true, text: names.length + (names.length === 1 ? ' file' : ' files') + ' · ' + names.join(', ') }
        }
        const image = nativeImage.createFromBuffer(data)
        const { width, height } = image.getSize()
        return { id, preview: image.resize(width > height * 2 ? { width: 112 } : { height: 56 }).toDataURL(), text: 'Image · ' + width + ' × ' + height }
      })
    },
    file: uri => put('files', uri),
    image: bytes => put('image/png', Buffer.from(bytes)),
    async copy(id) {
      const item = history.items.find(i => i.id === id)
      if (!item) throw Error('This copy is no longer available.')
      await put(item.type, item.data)
    },
    async snippet(template) {
      let value = ''
      if (/\{clipboard\}/i.test(template)) {
        const item = await readItem()
        if (item?.types.includes('text/plain')) value = await (await item.getType('text/plain')).text()
      }
      const caret = {}
      await put('text/plain', expand(template, value, new Date(), caret))
      return caret.back
    }
  }
}
module.exports = { monitor }
