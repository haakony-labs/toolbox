'use strict'
const editor = (() => {
  const canvas = $('canvas'), ctx = canvas.getContext('2d')
  const buttons = [...$('tool').children]
  const tool = { value: 'Arrow' }
  function choose(name) {
    tool.value = name
    for (const node of buttons) {
      node.setAttribute('aria-checked', String(node.dataset.tool === name))
      node.tabIndex = node.dataset.tool === name ? 0 : -1
    }
    changed()
  }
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

  // Blurs an area of what is drawn so far. WebKit has no ctx.filter, so it is done by hand: the area
  // is shrunk, each dot becomes the average of its neighbours three times, and it is stretched back.
  const small = document.createElement('canvas'), smallCtx = small.getContext('2d',{ willReadFrequently:true })
  function blur([x,y,w,h], radius) {
    const { view } = state
    const left = Math.max(x,view.x), top = Math.max(y,view.y)
    const width = Math.min(x+w,view.x+view.w)-left, height = Math.min(y+h,view.y+view.h)-top
    if (width < 1 || height < 1) return
    const step = Math.max(1,radius/3)
    const cols = small.width = Math.max(1,Math.ceil(width/step)), rows = small.height = Math.max(1,Math.ceil(height/step))
    smallCtx.imageSmoothingQuality = 'high'
    smallCtx.drawImage(canvas,left-view.x,top-view.y,width,height,0,0,cols,rows)
    const picture = smallCtx.getImageData(0,0,cols,rows)
    for (let pass = 0; pass < 3; pass++) {
      average(picture.data,cols,rows,4,cols*4)
      average(picture.data,rows,cols,cols*4,4)
    }
    smallCtx.putImageData(picture,0,0)
    ctx.imageSmoothingQuality = 'high'
    ctx.drawImage(small,0,0,cols,rows,left,top,width,height)
  }
  // The line width alone is too weak a blur for large letters, such as a heading or any text on a
  // screen at 200 %. An area drawn around text is about as tall as its letters, so that counts too.
  const strength = ([, , w, h], size) => Math.ceil(Math.max(4*size,Math.min(0.55*Math.min(w,h),64)))
  // Replaces each dot in every line with the average of the five around it. Past the ends, the
  // outermost dot counts again.
  function average(data, length, lines, next, line) {
    const old = new Uint8ClampedArray(length*4)
    for (let l = 0; l < lines; l++) {
      const at = i => l*line + Math.max(0,Math.min(length-1,i))*next
      for (let i = 0; i < length; i++) for (let c = 0; c < 4; c++) old[i*4+c] = data[at(i)+c]
      for (let c = 0; c < 4; c++) {
        const get = i => old[Math.max(0,Math.min(length-1,i))*4+c]
        let sum = get(-2)+get(-1)+get(0)+get(1)+get(2)
        for (let i = 0; i < length; i++) {
          data[at(i)+c] = sum/5
          sum += get(i+3)-get(i-2)
        }
      }
    }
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
        blur(bounds(mark),strength(bounds(mark),size))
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
  $('cancelLabel').onclick = () => $('labelDialog').close()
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
  function changed() {
    selected = -1
    cancel()
    canvas.classList.toggle('select', tool.value === 'Select')
    $('hint').textContent = {
      Select: 'Drag a mark to move it. Double-click a label to edit. Delete removes the selection.',
      Text: 'Click to add a label. Shift+Enter adds another line.',
      Step: 'Click to place the next numbered step.',
      Arrow: 'Drag to draw an arrow. Hold Shift to snap to 45°.',
      Box: 'Drag to draw a box. Hold Shift for a square.',
      Highlight: 'Drag over what should stand out.',
      Blur: 'Drag over what should be hard to read. For something secret, use Redact.',
      Redact: 'Drag over something secret. It is covered in black and can’t be read in the saved picture.',
      Crop: 'Drag over the part to keep.'
    }[tool.value]
  }
  for (const node of buttons) node.onclick = () => choose(node.dataset.tool)
  $('tool').onkeydown = e => {
    const step = { ArrowRight:1, ArrowDown:1, ArrowLeft:-1, ArrowUp:-1 }[e.key]
    if (!step) return
    e.preventDefault()
    const node = buttons[(buttons.indexOf(document.activeElement)+step+buttons.length)%buttons.length]
    choose(node.dataset.tool)
    node.focus()
  }
  choose(tool.value)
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
  // Saving again replaces the file this window saved before, so it never runs twice at once.
  let saving, filed = false
  async function save(as = false) {
    while (saving) await saving.catch(() => {})
    saving = write(as)
    try { await saving } finally { saving = null }
  }
  async function write(as) {
    const version = state
    const slow = setTimeout(notify,400,'Saving…',60_000)
    let bytes
    try { bytes = await png() } finally { clearTimeout(slow) }
    if (as) {
      hideToast()
      if (!await api.saveAs(bytes)) return
    } else await api.saveImage(bytes)
    saved = version
    const copy = data.library && !as && !filed
    filed ||= !as
    const hidden = version.marks.some(({ kind }) => kind === 'Blur' || kind === 'Redact')
    if (copy && hidden) notify('Saved as a new screenshot. The original, with everything readable, is still in Captures.',9000)
    else notify(copy ? 'Saved as a new screenshot' : 'Screenshot saved')
  }
  $('saveImage').onclick = () => save()
  $('saveAs').onclick = () => save(true)
  $('copyImage').onclick = async () => {
    await api.copyImage(await png())
    notify('Screenshot copied')
  }
  async function discard() {
    if (!original || state === saved) return true
    if (!data.settings.autoSave) return await confirm('Discard this unsaved screenshot?')
    await save()
    return saved === state
  }
  $('closeEditor').onclick = () => closeWindow()
  window.addEventListener('keydown', e => {
    if (!original || document.querySelector('dialog[open]') || e.target.matches('textarea,input[type=text]')) return
    const k = e.key.toLowerCase()
    const cmd = e.ctrlKey || e.metaKey
    const action = cmd ? {z:e.shiftKey?'redo':'undo',y:'redo',s:e.shiftKey?'saveAs':'saveImage',c:'copyImage'}[k] : null
    const mode = !cmd && {v:'Select',a:'Arrow',r:'Box',t:'Text',n:'Step',h:'Highlight',b:'Blur',x:'Redact',c:'Crop'}[k]
    if (action) $(action).click()
    else if (mode) choose(mode)
    else if (k === 'delete' && selected >= 0) $('removeMark').click()
    else if (k === 'escape') anchor ? cancel() : $('closeEditor').click()
    else return
    e.preventDefault()
  })
  return {
    discard,
    open(image) {
      original = image
      past = []
      future = []
      saved = null
      state = { marks:[], view:{x:0,y:0,w:image.width,h:image.height} }
      $('editor').hidden = false
      choose(tool.value)
    }
  }
})()
