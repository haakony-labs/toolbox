'use strict'
// The overlay on one frozen screen in the Rust build (snip.rs), like the Windows Snipping Tool:
// drag an area, click a window, Enter for the whole screen, Esc or a right-click to cancel.
// The picture is drawn once. What follows the pointer are small elements over it, so a large
// screen doesn't have to be drawn again for every move.
const invoke = (call, area) => window.__TAURI_INTERNALS__.invoke('snip_call', { call, area: area || null })
const $ = id => document.getElementById(id)
const canvas = $('screen'), shades = document.querySelectorAll('.shade'), loupe = $('loupe')
const DRAG = 4, LOUPE_SOURCE = 17, LOUPE_ZOOM = 8, LOUPE = LOUPE_SOURCE * LOUPE_ZOOM
let info, width, height
let cursor = null, down = null, selection = null, hover = null, finished = false, queued = false

// Image pixels for a pointer position, and how many of them one CSS pixel is.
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

function place(node, x, y, w, h) {
  node.style.transform = `translate(${x}px, ${y}px)`
  node.style.width = w + 'px'
  node.style.height = h + 'px'
}

// A label with its corner at x, y, kept on the screen.
function label(node, text, x, y) {
  node.textContent = text
  node.hidden = false
  node.style.transform = `translate(${Math.max(0, Math.min(innerWidth - node.offsetWidth, x))}px, ${Math.max(0, Math.min(innerHeight - 22, y))}px)`
}

// The magnifier, with the pixel under the pointer in the middle.
function drawLoupe() {
  loupe.hidden = $('at').hidden = !cursor
  if (!cursor) return
  const cx = cursor[0] / scale(), cy = cursor[1] / scale(), half = Math.floor(LOUPE_SOURCE / 2)
  let x = cx + 24, y = cy + 24
  if (x + LOUPE > innerWidth) x = cx - 24 - LOUPE
  if (y + LOUPE + 24 > innerHeight) y = cy - 48 - LOUPE
  const size = Math.round(LOUPE * devicePixelRatio), cell = size / LOUPE_SOURCE
  if (loupe.width !== size) loupe.width = loupe.height = size
  const ctx = loupe.getContext('2d')
  ctx.fillStyle = '#000'
  ctx.fillRect(0, 0, size, size)
  ctx.imageSmoothingEnabled = false
  ctx.drawImage(canvas, cursor[0] - half, cursor[1] - half, LOUPE_SOURCE, LOUPE_SOURCE, 0, 0, size, size)
  ctx.strokeStyle = '#fff'
  ctx.strokeRect(half * cell, half * cell, cell, cell)
  place(loupe, x, y, LOUPE, LOUPE)
  label($('at'), `${cursor[0]}, ${cursor[1]}`, x, y + LOUPE + 2)
}

function draw() {
  queued = false
  if (!innerWidth) return  // Not on the screen yet: a resize comes with it.
  const s = scale(), area = selection || hover
  $('area').hidden = $('size').hidden = !area
  // The shade is four pieces around the area, or one piece over it all.
  const [x, y, w, h] = area ? area.map(n => n / s) : [0, innerHeight, innerWidth, 0]
  place(shades[0], 0, 0, innerWidth, y)
  place(shades[1], 0, y + h, innerWidth, Math.max(0, innerHeight - y - h))
  place(shades[2], 0, y, x, h)
  place(shades[3], x + w, y, Math.max(0, innerWidth - x - w), h)
  if (area) {
    place($('area'), x, y, w, h)
    label($('size'), `${area[2]} × ${area[3]}`, x, y > 30 ? y - 28 : y + h + 6)
  }
  $('hint').hidden = !!down
  if (!down) {
    const what = info.purpose === 'record' ? 'Screen recording: drag' : 'Drag'
    const text = what + ' to choose an area, ' + (info.windows.length ? 'click a window, or press Enter' : 'or click') + ' for the whole screen. Esc cancels.'
    label($('hint'), text, (innerWidth - $('hint').offsetWidth) / 2, 24)
  }
  drawLoupe()
}
const redraw = () => { if (!queued && info) { queued = true; requestAnimationFrame(draw) } }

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
  if (!cursor) invoke('over')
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
function leave() { if (!down) { cursor = null; hover = null; redraw() } }
canvas.onpointerleave = leave
// WebKitGTK doesn't always say that the pointer left: another screen's overlay does.
window.__TAURI__.event.listen('snip-over', event => { if ('#' + event.payload !== location.hash) leave() })
canvas.oncontextmenu = event => event.preventDefault()
addEventListener('keydown', event => {
  if (finished) return
  if (event.key === 'Escape') finish(null)
  else if (event.key === 'Enter') {
    if (selection) return finish(selection)
    // The keyboard can be on another screen's overlay than the pointer: the pointer's counts.
    finished = true
    invoke('whole')
  }
})
addEventListener('resize', redraw)

;(async () => {
  try {
    const wanted = await invoke('info')
    const bytes = new Uint8Array(await invoke('image'))
    const view = new DataView(bytes.buffer, bytes.byteOffset)
    width = canvas.width = view.getUint32(0, true)
    height = canvas.height = view.getUint32(4, true)
    canvas.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(bytes.buffer, bytes.byteOffset + 8, width * height * 4), width, height), 0, 0)
    info = wanted
    window.focus()
    draw()
    await invoke('ready')
  } catch {
    finish(null)
  }
})()
