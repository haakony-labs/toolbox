const path = require('node:path')
const { spawn } = require('node:child_process')
const { createInterface } = require('node:readline')
const { isPrivate } = require('./core.cjs')

function format(types, settings) {
  if (!settings.history || isPrivate(types)) return
  const files = types.find(t => ['text/uri-list', 'x-special/gnome-copied-files'].includes(t))
  if (files) return settings.keepFiles ? files : undefined
  if (types.includes('image/png')) return settings.keepImages ? 'image/png' : undefined
  return types.find(t => /^text\/plain(;charset=utf-8)?$/i.test(t)) || types.find(t => t === 'UTF8_STRING')
}

function portal(settings, observe, changed) {
  let current, keyboard = false, ready = false
  function stop() {
    current?.kill()
    current = null
    keyboard = ready = false
  }
  function start() {
    stop()
    if (!settings.history) throw Error('Enable clipboard history first.')
    const base = require('electron').app.isPackaged ? process.resourcesPath : path.dirname(__dirname)
    const child = current = spawn('/usr/bin/python3', ['-I', '-u', path.join(base, 'portal.py')])
    let sequence, types
    child.stdin.on('error', () => {})
    child.on('error', () => {})
    child.stderr.resume()
    child.on('close', () => {
      if (current !== child) return
      const message = ready ? 'Wayland clipboard session ended.' : 'Wayland clipboard access declined or unavailable.'
      stop()
      changed(message)
    })
    createInterface({ input: child.stdout }).on('line', line => {
      if (child !== current || !settings.history) return
      const msg = JSON.parse(line)
      if (msg.ready) { ready = true; keyboard = msg.keyboard; changed('Wayland clipboard connected.'); return }
      if (msg.pasteFailed) return changed('Paste permission unavailable. Press Ctrl+V.')
      if (msg.types) {
        sequence = msg.sequence
        types = msg.types
        const mime = format(types, settings)
        if (mime) child.stdin.write(JSON.stringify({ sequence, mime }) + '\n')
        return
      }
      if (!msg.content || msg.sequence !== sequence || msg.mime !== format(types, settings)) return
      const bytes = Buffer.from(msg.content, 'base64')
      if (bytes.length > 16 * 1024 * 1024) return
      if (msg.mime === 'image/png') return observe('image/png', bytes)
      const text = bytes.toString()
      if (['text/uri-list','x-special/gnome-copied-files'].includes(msg.mime)) {
        const urls = text.split(/\r?\n/).filter(x => x.startsWith('file:///'))
        if (urls.length) observe('files', urls.join('\n'))
      } else observe('text/plain', text)
    })
  }
  return {
    start, stop, status: () => ({ connected: ready, pending: !!current && !ready, keyboard }),
    target: () => keyboard && current,
    paste(target, moves) {
      if (target !== current || !keyboard) throw Error('Wayland access ended. Press Ctrl+V.')
      current.stdin.write(JSON.stringify({ paste: moves || 0 }) + '\n')
    }
  }
}
module.exports = { portal, format }
