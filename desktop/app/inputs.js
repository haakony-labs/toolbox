'use strict'
let monitorFeed, monitorError
api.soundEvent(samples => monitorFeed?.(samples))
api.soundErrorEvent(message => monitorError?.(message))

function release(stream) {
  stream?.getTracks().forEach(track => track.stop())
}

$('refreshInputs').onclick = async () => {
  // Device names become available after granting microphone access.
  const permission = await navigator.mediaDevices.getUserMedia({ audio: true })
  release(permission)
  const devices = (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'audioinput' && d.deviceId !== 'default')
  for (const id of ['microphone', 'output']) {
    const field = $(id)
    field.replaceChildren(field.options[0], ...devices.map((d, i) => new Option(d.label || 'Input ' + (i + 1), d.deviceId)))
    if (devices.some(d => d.deviceId === data.settings[id])) field.value = data.settings[id]
  }
  notify('Audio devices refreshed')
}

async function inputs(mic, computer, onEnded, sampleRate = 48000, screenStream) {
  if (mic && computer && data.settings.output && data.settings.output === data.settings.microphone)
    throw Error('Select different inputs for microphone and computer sound.')
  const context = new AudioContext({ sampleRate })
  const streams = [], sources = []
  let system = false, stopped = false
  async function close() {
    if (stopped) return
    stopped = true
    streams.forEach(release)
    if (system) {
      monitorFeed = monitorError = null
      await api.stopSound()
    }
    await context.close()
  }
  async function device(label, id) {
    const stream = await navigator.mediaDevices.getUserMedia({ audio: id ? { deviceId: { exact: id } } : true })
    streams.push(stream)
    stream.getAudioTracks()[0].onended = () => onEnded(label + ' input disconnected.')
    sources.push({ label, source: context.createMediaStreamSource(stream) })
  }
  try {
    // Electron requires a video request for system loopback. In transcription mode
    // discard every video track immediately and use only the audio track.
    if (computer && !data.settings.output && data.mac) {
      const stream = screenStream || await navigator.mediaDevices.getDisplayMedia({ video: true, audio: true })
      if (!screenStream) {
        streams.push(stream)
        stream.getVideoTracks().forEach(track => track.stop())
        await api.show()
      }
      const [track] = stream.getAudioTracks()
      if (!track) throw Error('No system audio. Check macOS permissions or select a loopback input in Speech settings.')
      track.onended = () => onEnded('Computer audio stopped.')
      sources.push({ label: 'Them', source: context.createMediaStreamSource(stream) })
    }
    if (mic) await device('Me', data.settings.microphone)
    if (computer && data.settings.output) await device('Them', data.settings.output)
    else if (computer && !data.mac) {
      const bus = context.createGain()
      let next = 0
      monitorFeed = samples => {
        if (stopped) return
        const block = context.createBuffer(1, samples.length, 48000)
        block.copyToChannel(samples, 0)
        const sound = context.createBufferSource()
        sound.buffer = block
        sound.connect(bus)
        if (next < context.currentTime || next > context.currentTime + 0.5) next = context.currentTime + 0.12
        sound.start(next)
        next += block.duration
      }
      monitorError = onEnded
      system = true
      await api.startSound()
      sources.push({ label: 'Them', source: bus })
    }
    await context.resume()
    return { context, sources, close }
  } catch (err) { await close(); if (data.mac && !screenStream) await api.show(); throw err }
}
