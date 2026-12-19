'use strict'
const editor = (() => {
  const canvas = $('canvas'), ctx = canvas.getContext('2d')
  const tool = $('tool')
  let original, state, saved, past, future, anchor, draft, selected = -1
  const replace = (i, mark) => state.marks.map((old, index) => index === i ? mark : old)

  function bounds(mark) {
    const { x,y,endX,endY,size } = mark
    if (mark.kind === 'Step') return [x-5*size,y-5*size,10*size,10*size]
    if (mark.kind === 'Text') {
      ctx.font = 'bold ' + size*6 + 'px system-ui'
      const lines = mark.text.split('\n')
      return [x,y-6*size,Math.max(...lines.map(line => ctx.measureText(line).width)),lines.length*7*size]
    }
    return [Math.min(x,endX),Math.min(y,endY),Math.abs(endX-x),Math.abs(endY-y)]
  }

  function hit(mark, point) {
    const margin = Math.max(6, mark.size * 2)
    if (mark.kind === 'Arrow') {
      const dx = mark.endX-mark.x, dy = mark.endY-mark.y
      const px = point.x-mark.x, py = point.y-mark.y
      const progress = (dx*px + dy*py) / (dx*dx + dy*dy || 1)
      const t = Math.max(0, Math.min(1,progress))
      return Math.hypot(px-t*dx, py-t*dy) <= margin
    }
    const [x,y,w,h] = bounds(mark)
    return point.x >= x-margin && point.x <= x+w+margin && point.y >= y-margin && point.y <= y+h+margin
  }

  function draw(mark, step) {
    const { kind,x,y,endX,endY,size,color } = mark
    const w = endX-x, h = endY-y
    ctx.save()
    ctx.strokeStyle = ctx.fillStyle = color
    ctx.lineWidth = size
    ctx.lineJoin = ctx.lineCap = 'round'
    ctx.font = 'bold ' + size*6 + 'px system-ui'
    switch (kind) {
      case 'Crop':
      case 'Box':
        ctx.strokeRect(x,y,w,h)
        break
      case 'Text':
        mark.text?.split('\n').forEach((line,i) => ctx.fillText(line,x,y+i*7*size))
        break
      case 'Highlight':
        ctx.globalAlpha = 0.35
        ctx.fillRect(x,y,w,h)
        break
      case 'Redact':
        ctx.fillStyle = '#000'
        ctx.fillRect(x,y,w,h)
        break
      case 'Blur':
        ctx.beginPath()
        ctx.rect(x,y,w,h)
        ctx.clip()
        ctx.filter = 'blur(' + Math.ceil(4*size) + 'px)'
        ctx.drawImage(canvas,state.view.x,state.view.y)
        break
      case 'Step':
        ctx.beginPath()
        ctx.arc(x,y,size*5,0,Math.PI*2)
        ctx.fill()
        ctx.fillStyle = 'white'
        ctx.textAlign = 'center'
        ctx.textBaseline = 'middle'
        ctx.fillText(step,x,y)
        break
      case 'Arrow': {
        const len = Math.hypot(w,h)
        const tip = Math.min(size*6,len*0.6)
        ctx.translate(x,y)
        ctx.rotate(Math.atan2(h,w))
        ctx.beginPath()
        ctx.moveTo(0,0)
        ctx.lineTo(len-tip*0.65,0)
        ctx.stroke()
        ctx.beginPath()
        ctx.moveTo(len,0)
        ctx.lineTo(len-tip,tip/2)
        ctx.lineTo(len-tip*0.75,0)
        ctx.lineTo(len-tip,-tip/2)
        ctx.fill()
      }
    }
    ctx.restore()
  }

  // Keep marks in original image coordinates so a crop never flattens them.
  function render(exporting = false) {
    if (!original) return
    const { x,y,w,h } = state.view
    canvas.width = w
    canvas.height = h
    ctx.translate(-x,-y)
    ctx.drawImage(original,0,0)
    const marks = !exporting && draft
      ? selected >= 0 ? replace(selected,draft) : [...state.marks,draft]
      : state.marks
    let step = 0
    for (const mark of marks) draw(mark,mark.kind === 'Step' ? ++step : 0)
    if (!exporting && marks[selected]) {
      ctx.lineWidth = Math.max(2,w/600)
      ctx.setLineDash([8,6])
      ctx.strokeStyle = '#00c9ff'
      const [a,b,c,d] = bounds(marks[selected])
      ctx.strokeRect(a-5,b-5,c+10,d+10)
    }
    $('undo').disabled = !past.length
    $('redo').disabled = !future.length
    $('removeMark').hidden = selected < 0
  }

  function point(e) {
    const r = canvas.getBoundingClientRect()
    const { x,y,w,h } = state.view
    return {
      x: x + Math.round(Math.max(0,Math.min(1,(e.clientX-r.left)/r.width))*w),
      y: y + Math.round(Math.max(0,Math.min(1,(e.clientY-r.top)/r.height))*h)
    }
  }
  function commit(marks, view = state.view) {
    past.push(state)
    state = { marks, view }
    future = []
    anchor = draft = null
    render()
  }
  function textEditor(mark, index) {
    $('label').value = mark.text || ''
    $('labelDialog').showModal()
    $('labelForm').onsubmit = event => {
      event.preventDefault()
      $('labelDialog').close()
      const next = { ...mark, text: $('label').value }
      commit(index < 0 ? [...state.marks,next] : replace(index,next))
    }
  }
  $('label').onkeydown = e => {
    if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); $('labelForm').requestSubmit() }
  }
  canvas.onpointerdown = e => {
    if (e.button !== 0) return
    anchor = point(e)
    selected = tool.value === 'Select' ? state.marks.findLastIndex(mark => hit(mark,anchor)) : -1
    if (selected >= 0) {
      $('color').value = state.marks[selected].color
      $('width').value = state.marks[selected].weight
    }
    canvas.setPointerCapture(e.pointerId)
    render()
  }
  canvas.onpointermove = e => {
    if (!anchor) return
    let {x,y} = point(e)
    if (tool.value === 'Select') {
      if (selected < 0) return
      const old = state.marks[selected], dx = x-anchor.x, dy = y-anchor.y
      draft = { ...old, x: old.x+dx, y: old.y+dy, endX: old.endX+dx, endY: old.endY+dy }
    } else {
      const dx = x-anchor.x, dy = y-anchor.y
      if (e.shiftKey && tool.value === 'Arrow') {
        const angle = Math.round(Math.atan2(dy,dx)*4/Math.PI)*Math.PI/4
        x = anchor.x + Math.cos(angle)*Math.hypot(dx,dy)
        y = anchor.y + Math.sin(angle)*Math.hypot(dx,dy)
      } else if (e.shiftKey && tool.value === 'Box') {
        const width = Math.max(Math.abs(dx),Math.abs(dy))
        x = anchor.x + (dx<0 ? -width : width)
        y = anchor.y + (dy<0 ? -width : width)
      }
      const weight = Number($('width').value)
      draft = { ...anchor, endX:x, endY:y, kind:tool.value, color:$('color').value, weight,
        size:Math.max(3, Math.round(state.view.w/480))*weight }
    }
    render()
  }
  function cancel() { draft = anchor = null; render() }
  canvas.onpointercancel = cancel
  canvas.oncontextmenu = e => { e.preventDefault(); cancel() }
  canvas.onpointerup = e => {
    if (!anchor || e.button !== 0) return
    canvas.onpointermove(e)
    const mark = draft
    draft = anchor = null
    if (!mark) return
    if (selected >= 0) {
      const old = state.marks[selected]
      if (mark.x !== old.x || mark.y !== old.y) commit(replace(selected,mark))
    } else if (mark.kind === 'Crop') {
      const [x,y,w,h] = bounds(mark)
      if (w && h) commit(state.marks,{x,y,w,h})
      else render()
    } else if (mark.kind === 'Text') textEditor(mark,-1)
    else commit([...state.marks,mark])
  }
  canvas.ondblclick = () => {
    if (state.marks[selected]?.kind === 'Text') textEditor(state.marks[selected],selected)
  }
  $('color').onchange = $('width').onchange = () => {
    if (selected < 0) return
    const old = state.marks[selected], weight = Number($('width').value)
    commit(replace(selected,{ ...old, color:$('color').value, weight, size:old.size*weight/old.weight }))
  }
  $('removeMark').onclick = () => {
    const index = selected
    selected = -1
    commit(state.marks.filter((_,i) => i !== index))
  }
  tool.onchange = () => {
    selected = -1
    cancel()
    canvas.classList.toggle('select', tool.value === 'Select')
    $('hint').textContent = {
      Select: 'Drag a mark to move it. Double-click a label to edit. Delete removes the selection.',
      Text: 'Click to add a label. Shift+Enter adds another line.',
      Step: 'Click to place the next numbered step.',
      Arrow: 'Drag to draw an arrow. Hold Shift to snap to 45°.',
      Box: 'Drag to draw a box. Hold Shift for a square.',
      Blur: 'Drag to blur. Use Redact for sensitive information.',
      Crop: 'Drag over the area to keep.'
    }[tool.value] || 'Drag over an area to ' + tool.value.toLowerCase() + ' it.'
  }
  tool.onchange()
  function travel(from,to) {
    if (!from.length) return
    to.push(state)
    state = from.pop()
    selected = -1
    cancel()
  }
  $('undo').onclick = () => travel(past,future)
  $('redo').onclick = () => travel(future,past)
  async function png() {
    render(true)
    const output = new Promise(resolve => canvas.toBlob(resolve))
    render()
    return new Uint8Array(await (await output).arrayBuffer())
  }
  async function save(as = false) {
    const version = state
    const bytes = await png()
    if (as) {
      if (!await api.saveAs(bytes)) return
    } else await api.saveImage(bytes)
    saved = version
    notify('Screenshot saved')
    refreshLibrary()
  }
  $('saveImage').onclick = () => save()
  $('saveAs').onclick = () => save(true)
  $('copyImage').onclick = async () => {
    await api.copyImage(await png())
    notify('Screenshot copied')
  }
  async function discard() {
    if (!original || state === saved) return true
    if (!data.settings.autoSave) return confirm('Discard this unsaved screenshot?')
    await save()
    return saved === state
  }
  $('closeEditor').onclick = async () => {
    if (!await discard()) return
    $('editor').hidden = true
    original.close()
    original = null
    canvas.width = 1
  }
  window.addEventListener('keydown', e => {
    if (!original || $('captures').hidden || document.querySelector('dialog[open]') || e.target.matches('textarea,input[type=text]')) return
    const k = e.key.toLowerCase()
    const cmd = e.ctrlKey || e.metaKey
    const action = cmd ? {z:e.shiftKey?'redo':'undo',y:'redo',s:'saveImage',c:'copyImage'}[k] : null
    const mode = !cmd && {v:'Select',a:'Arrow',r:'Box',t:'Text',n:'Step',h:'Highlight',b:'Blur',c:'Crop'}[k]
    if (action) $(action).click()
    else if (mode) { tool.value = mode; tool.onchange() }
    else if (k === 'delete' && selected >= 0) $('removeMark').click()
    else if (k === 'escape') anchor ? cancel() : $('closeEditor').click()
    else return
    e.preventDefault()
  })
  return {
    dirty: () => Boolean(original && state !== saved), discard,
    open(image) {
      original?.close()
      original = image
      past = []
      future = []
      saved = null
      state = { marks:[], view:{x:0,y:0,w:image.width,h:image.height} }
      $('editor').hidden = false
      tool.onchange()
    }
  }
})()
