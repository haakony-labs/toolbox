'use strict'
let recorder
// Screens and windows to capture; resolves with the chosen id, or '' when cancelled.
function showChoices(options) {
  const picker = $('picker')
  $('choices').replaceChildren()
  for (const option of options) {
    const item = button(option.name, () => picker.close(option.id))
    const preview = element('img')
    preview.src = option.image
    preview.alt = ''
    item.prepend(preview)
    $('choices').append(item)
  }
  picker.returnValue = ''
  $('cancelPick').onclick = () => picker.close()
  return new Promise(resolve => {
    picker.onclose = () => resolve(picker.returnValue)
    picker.showModal()
  })
}
api.choicesEvent(options => showChoices(options).then(id => api.sources(id)))

async function chooseRegion(preview, track) {
  const dialog = $('regionDialog'), canvas = $('regionCanvas')
  const image = await createImageBitmap(preview)
  await api.show()
  const ctx = canvas.getContext('2d')
  canvas.width = image.width
  canvas.height = image.height
  ctx.drawImage(image, 0, 0)
  let start, selection
  function point(event) {
    const box = canvas.getBoundingClientRect()
    return [Math.round(Math.max(0, Math.min(1, (event.clientX - box.left) / box.width)) * canvas.width),
      Math.round(Math.max(0, Math.min(1, (event.clientY - box.top) / box.height)) * canvas.height)]
  }
  canvas.onpointerdown = event => {
    start = point(event)
    canvas.setPointerCapture(event.pointerId)
    canvas.onpointermove(event)
  }
  canvas.onpointermove = event => {
    if (!start) return
    const [a,b] = point(event)
    const x = Math.min(start[0],a), y = Math.min(start[1],b)
    const w = Math.abs(start[0]-a), h = Math.abs(start[1]-b)
    ctx.drawImage(image, 0, 0)
    ctx.fillStyle = '#00101890'
    ctx.fillRect(0, 0, canvas.width, canvas.height)
    if (w && h) ctx.drawImage(image, x,y,w,h,x,y,w,h)
    ctx.strokeStyle = '#46f3a0'
    ctx.lineWidth = Math.max(2, image.width/500)
    ctx.strokeRect(x,y,w,h)
    selection = [x,y,w,h]
    $('useRegion').disabled = w < 4 || h < 4
    $('dimensions').textContent = w + ' × ' + h
  }
  canvas.onpointerup = e => { canvas.onpointermove(e); start = null }
  canvas.onpointercancel = () => { start = null }
  $('useRegion').disabled = true
  $('dimensions').textContent = ''
  dialog.onkeydown = e => {
    if (e.key === 'Enter' && !selection) {
      e.preventDefault()
      selection = [0,0,image.width,image.height]
      dialog.close('use')
    }
  }
  $('useRegion').onclick = () => dialog.close('use')
  $('cancelRegion').onclick = () => dialog.close('')
  dialog.returnValue = ''
  await new Promise(resolve => {
    dialog.onclose = resolve
    dialog.showModal()
    if (track) track.onended = () => dialog.close('')
    if (track?.readyState === 'ended') dialog.close('')
  })
  canvas.width = 1
  if (track) track.onended = null
  if (dialog.returnValue !== 'use') { image.close(); return }
  const cropped = await createImageBitmap(image, ...selection)
  image.close()
  return { selection, cropped }
}

async function record(stream, preview, area, fps) {
  const video = stream.getVideoTracks()[0]
  const output = new MediaStream()
  let timer, sound, error, writes = Promise.resolve()
  function end(message) {
    if (message) error = Error(message)
    if (recorder && recorder.state !== 'inactive') recorder.stop()
  }
  async function cleanup() {
    clearInterval(timer)
    release(stream)
    release(output)
    preview.srcObject = null
    await sound?.close()
  }
  try {
    if (area) {
      const canvas = element('canvas')
      const ctx = canvas.getContext('2d')
      const [x,y,w,h] = area
      canvas.width = w
      canvas.height = h
      const draw = () => ctx.drawImage(preview, x,y,w,h,0,0,w,h)
      draw()
      timer = setInterval(draw, 1000/fps)
      output.addTrack(canvas.captureStream(fps).getVideoTracks()[0])
    } else output.addTrack(video)
    if ($('mic').checked || $('computer').checked) {
      sound = await inputs($('mic').checked, $('computer').checked, end, 48000, stream)
      const mix = sound.context.createMediaStreamDestination()
      for (const {source} of sound.sources) source.connect(mix)
      output.addTrack(mix.stream.getAudioTracks()[0])
    }
    if (video.readyState === 'ended' || error) throw error || Error('Screen sharing ended.')
    let discard = false
    const recording = new MediaRecorder(output, { mimeType: 'video/webm' })
    recording.ondataavailable = event => {
      if (!event.data.size) return
      writes = writes.then(async () => api.append(new Uint8Array(await event.data.arrayBuffer())))
        .catch(err => end(err.message))
    }
    recording.onerror = event => { error = event.error }
    recording.onstop = async () => {
      $('record').disabled = $('stop').disabled = $('pause').disabled = true
      try {
        await cleanup()
        await writes
        const name = await api.end()
        if (error) throw error
        if (discard) {
          await api.trash(name)
          notify('Recording moved to the trash')
          return
        }
        notify('Recording saved')
        if (data.settings.autoMp4) {
          notify('WebM saved. Exporting MP4…')
          api.convert(name, 'mp4').then(() => { notify('MP4 saved'); refreshLibrary() }).catch(failure)
        }
      } finally {
        recorder = null
        $('stop').disabled = $('pause').disabled = false
        $('discardVideo').hidden = $('pause').hidden = true
        setActivity('')
        await api.show()
        await refreshLibrary()
      }
    }
    video.onended = () => end()
    await api.begin()
    try { recording.start(1000) }
    catch (err) { await api.end().catch(() => {}); throw err }
    recorder = recording
    $('discardVideo').hidden = $('pause').hidden = false
    $('discardVideo').onclick = () => {
      if (recording.state === 'inactive' || !confirm('Stop and move this recording to the trash?')) return
      discard = true
      recording.stop()
    }
    $('pause').textContent = 'Pause recording'
    setActivity('record')
  } catch (err) { await cleanup(); throw err }
}

// The Rust build grabs screenshots natively: WebKitGTK has no usable getDisplayMedia.
async function nativeShot(region) {
  setActivity('starting')
  try {
    if (!data.wayland) {
      // Like the Snipping Tool: the screens freeze, then an area, a window or a whole screen.
      const chosen = await api.snip('shot')
      if (!chosen) return
      const image = await createImageBitmap(new Blob([await api.snipImage()], { type: 'image/png' }))
      return editor.open(image)
    }
    const id = await showChoices(await api.screenSources())
    if (!id) return
    await api.minimize()
    await new Promise(resolve => setTimeout(resolve, 400))
    const bytes = await api.grabScreen(id)
    await api.show()
    const image = await createImageBitmap(new Blob([bytes], { type: 'image/png' }))
    const area = region && await chooseRegion(image, null)
    if (region && !area) return image.close()
    if (area) image.close()
    editor.open(area?.cropped || image)
  } catch (err) { failure(err) } finally {
    if (activity === 'starting') setActivity('')
    await api.show()
  }
}

// And records natively too: Rust grabs the frames and sound, FFmpeg writes the WebM. `recorder`
// gets the parts of a MediaRecorder the buttons use.
async function nativeRecord(region, fps) {
  setActivity('starting')
  try {
    let source, area
    if (!data.wayland) {
      const chosen = await api.snip('record')
      if (!chosen) return
      source = chosen.source
      if (!chosen.full) area = chosen.area
    } else {
      source = await showChoices(await api.screenSources())
      if (!source) return
    }
    if (region && data.wayland) {
      await api.minimize()
      await new Promise(resolve => setTimeout(resolve, 400))
      const image = await createImageBitmap(new Blob([await api.grabScreen(source)], { type: 'image/png' }))
      const chosen = await chooseRegion(image, null)
      image.close()
      if (!chosen) return
      chosen.cropped.close()
      area = chosen.selection
    }
    // Out of the picture, but in the taskbar to stop it (the overlay hid the window).
    if (!data.wayland) await api.show()
    await api.minimize()
    await new Promise(resolve => setTimeout(resolve, 400))
    await api.startRecording({ source, area, fps, cursor: !!data.settings.cursor, mic: $('mic').checked, computer: $('computer').checked })
    let discard = false
    const recording = {
      state: 'recording',
      pause() { this.state = 'paused'; api.pauseRecording(true) },
      resume() { this.state = 'recording'; api.pauseRecording(false) },
      async stop() {
        if (this.state === 'inactive') return
        this.state = 'inactive'
        $('record').disabled = $('stop').disabled = $('pause').disabled = true
        try {
          const name = await api.stopRecording()
          if (discard) {
            await api.trash(name)
            notify('Recording moved to the trash')
            return
          }
          notify('Recording saved')
          if (data.settings.autoMp4) {
            notify('WebM saved. Exporting MP4…')
            api.convert(name, 'mp4').then(() => { notify('MP4 saved'); refreshLibrary() }).catch(failure)
          }
        } catch (err) { failure(err) } finally {
          recorder = null
          $('record').disabled = $('stop').disabled = $('pause').disabled = false
          $('discardVideo').hidden = $('pause').hidden = true
          setActivity('')
          await api.show()
          await refreshLibrary()
        }
      }
    }
    recorder = recording
    $('discardVideo').hidden = $('pause').hidden = false
    $('discardVideo').onclick = () => {
      if (recording.state === 'inactive' || !confirm('Stop and move this recording to the trash?')) return
      discard = true
      recording.stop()
    }
    $('pause').textContent = 'Pause recording'
    setActivity('record')
  } catch (err) { failure(err) } finally {
    if (activity === 'starting') setActivity('')
    if (activity === 'record') await api.minimize()
    else await api.show()
  }
}
// The screen or window went away, as a shared screen's track ends.
if (api.native) api.recordingEndedEvent(() => recorder?.stop())

async function capture(video) {
  if (activity || (!video && !await editor.discard())) return
  if (api.native && !video) return nativeShot($('region').checked)
  if (api.native) return nativeRecord($('region').checked, Number($('fps').value))
  const region = $('region').checked
  const fps = Number($('fps').value)
  setActivity('starting')
  let stream
  try {
    stream = await navigator.mediaDevices.getDisplayMedia({ video: { frameRate: fps, cursor: video && data.settings.cursor ? 'always' : 'never' },
      audio: !!(video && data.mac && $('computer').checked && !data.settings.output) })
    const preview = element('video')
    preview.srcObject = stream
    preview.muted = true
    await preview.play()
    const area = region && await chooseRegion(preview, stream.getVideoTracks()[0])
    if (region && !area) return
    if (video) {
      area?.cropped?.close()
      if (area) {
        await api.minimize()
        await new Promise(resolve => setTimeout(resolve, 400))
      }
      await record(stream, preview, area?.selection, fps)
      stream = null
    } else {
      editor.open(area?.cropped || await createImageBitmap(preview))
      preview.srcObject = null
    }
  } catch (err) {
    if (err.name === 'NotAllowedError') notify('Capture cancelled or permission denied.')
    else failure(err)
  } finally {
    release(stream)
    if (activity === 'starting') setActivity('')
    if (activity === 'record') await api.minimize()
    else await api.show()
  }
}
$('shot').onclick = () => capture(false)
$('record').onclick = () => {
  if (!recorder) return capture(true)
  if (recorder.state !== 'inactive') recorder.stop()
}
$('pause').onclick = () => {
  if (recorder?.state === 'recording') recorder.pause()
  else if (recorder?.state === 'paused') recorder.resume()
  $('pause').textContent = recorder?.state === 'paused' ? 'Resume recording' : 'Pause recording'
}
