'use strict'
// The overlay on one frozen screen in the Rust build (snip.rs), like the Windows Snipping Tool:
// drag an area, click a window, Enter for the whole screen, Esc or a right-click to cancel.
const invoke = (call, area) => window.__TAURI_INTERNALS__.invoke('snip_call', { call, area: area || null })
const canvas = document.getElementById('screen')
const ctx = canvas.getContext('2d')
const ACCENT = '#0078d7', DRAG = 4, LOUPE_SOURCE = 17, LOUPE_ZOOM = 8
let info, base, width, height
let cursor = null, down = null, selection = null, hover = null, finished = false, queued = false

// Image pixels for a pointer position.
function point(event) {
  return [Math.round(Math.max(0, Math.min(width, event.clientX * width / innerWidth))),
    Math.round(Math.max(0, Math.min(height, event.clientY * height / innerHeight)))]
}
const scale = () => width / innerWidth

function finish(area) {
  if (finished) return
  finished = true
  invoke('done', area)
}

function windowAt([x, y]) {
  return info.windows.find(([wx, wy, ww, wh]) => x >= wx && y >= wy && x < wx + ww && y < wy + wh) || null
}

function label(text, x, y) {
  const s = scale()
  ctx.font = `${Math.round(13 * s)}px "Segoe UI", system-ui, sans-serif`
  const pad = 6 * s, w = ctx.measureText(text).width + pad * 2, h = 22 * s
  x = Math.max(0, Math.min(width - w, x))
  y = Math.max(0, Math.min(height - h, y))
  ctx.fillStyle = 'rgba(20, 20, 20, 0.85)'
  ctx.fillRect(x, y, w, h)
  ctx.fillStyle = '#fff'
  ctx.textBaseline = 'middle'
  ctx.fillText(text, x + pad, y + h / 2)
}

function loupe() {
  if (!cursor) return
  const s = scale(), size = LOUPE_SOURCE * LOUPE_ZOOM * s
  const half = Math.floor(LOUPE_SOURCE / 2)
  let x = cursor[0] + 24 * s, y = cursor[1] + 24 * s
  if (x + size > width) x = cursor[0] - 24 * s - size
  if (y + size + 24 * s > height) y = cursor[1] - 24 * s - size - 24 * s
  ctx.imageSmoothingEnabled = false
  ctx.drawImage(base, cursor[0] - half, cursor[1] - half, LOUPE_SOURCE, LOUPE_SOURCE, x, y, size, size)
  ctx.imageSmoothingEnabled = true
  ctx.strokeStyle = '#fff'
  ctx.lineWidth = 1 * s
  const cell = size / LOUPE_SOURCE
  ctx.strokeRect(x + half * cell, y + half * cell, cell, cell)
  ctx.strokeStyle = ACCENT
  ctx.lineWidth = 2 * s
  ctx.strokeRect(x, y, size, size)
  label(`${cursor[0]}, ${cursor[1]}`, x, y + size + 2 * s)
}

function draw() {
  queued = false
  if (!base) return
  const s = scale()
  ctx.drawImage(base, 0, 0)
  ctx.fillStyle = 'rgba(0, 0, 0, 0.45)'
  ctx.fillRect(0, 0, width, height)
  const area = selection || hover
  if (area) {
    const [x, y, w, h] = area
    ctx.drawImage(base, x, y, w, h, x, y, w, h)
    ctx.strokeStyle = ACCENT
    ctx.lineWidth = 2 * s
    ctx.strokeRect(x + s, y + s, w - 2 * s, h - 2 * s)
    label(`${w} × ${h}`, x, y > 30 * s ? y - 28 * s : y + h + 6 * s)
  }
  if (!down) {
    const what = info.purpose === 'record' ? 'Screen recording: ' : ''
    const text = what + 'Drag to choose an area, click a window, or press Enter for the whole screen. Esc cancels.'
    ctx.font = `${Math.round(13 * s)}px "Segoe UI", system-ui, sans-serif`
    label(text, (width - ctx.measureText(text).width) / 2 - 6 * s, 24 * s)
  }
  loupe()
}
const redraw = () => { if (!queued) { queued = true; requestAnimationFrame(draw) } }

canvas.onpointerdown = event => {
  if (finished) return
  if (event.button === 2) return finish(null)
  if (event.button !== 0) return
  canvas.setPointerCapture(event.pointerId)
  down = point(event)
  selection = null
  redraw()
}
canvas.onpointermove = event => {
  if (finished) return
  cursor = point(event)
  if (down) {
    const moved = Math.abs(cursor[0] - down[0]) > DRAG * scale() || Math.abs(cursor[1] - down[1]) > DRAG * scale()
    if (moved || selection) {
      const x = Math.min(down[0], cursor[0]), y = Math.min(down[1], cursor[1])
      selection = [x, y, Math.abs(cursor[0] - down[0]), Math.abs(cursor[1] - down[1])]
    }
  } else hover = windowAt(cursor)
  redraw()
}
canvas.onpointerup = event => {
  if (finished || !down || event.button !== 0) return
  const area = selection
  down = null
  if (area) {
    if (area[2] >= 2 && area[3] >= 2) return finish(area)
    selection = null
    return redraw()
  }
  // A click takes the window under the pointer, or the whole screen.
  finish(windowAt(point(event)) || [0, 0, width, height])
}
canvas.onpointerleave = () => { if (!down) { cursor = null; hover = null; redraw() } }
canvas.oncontextmenu = event => event.preventDefault()
addEventListener('keydown', event => {
  if (event.key === 'Escape') finish(null)
  else if (event.key === 'Enter') finish(selection || [0, 0, width, height])
})
addEventListener('resize', redraw)

;(async () => {
  try {
    info = await invoke('info')
    const bytes = new Uint8Array(await invoke('image'))
    const view = new DataView(bytes.buffer, bytes.byteOffset)
    width = view.getUint32(0, true)
    height = view.getUint32(4, true)
    base = document.createElement('canvas')
    base.width = canvas.width = width
    base.height = canvas.height = height
    base.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(bytes.buffer, bytes.byteOffset + 8, width * height * 4), width, height), 0, 0)
    window.focus()
    redraw()
  } catch {
    finish(null)
  }
})()
