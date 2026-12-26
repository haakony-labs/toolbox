'use strict'
const monitorFeeds = new Map()
let monitorError
api.soundEvent(({ key, samples }) => monitorFeeds.get(key)?.(samples))
api.soundErrorEvent(message => monitorError?.(message))
// The Tauri build captures sound in Rust and sends phrases, not audio.
let nativeFeed
if (api.native) api.phraseEvent(packet => nativeFeed?.(packet))

function release(stream) {
  stream?.getTracks().forEach(track => track.stop())
}

async function audioInputs() {
  if (api.native) return (await api.audioDevices()).filter(d => !d.output).map(d => ({ deviceId: d.name, label: d.name }))
  // Device names become available after granting microphone access.
  const permission = await navigator.mediaDevices.getUserMedia({ audio: true })
  release(permission)
  return (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'audioinput' && d.deviceId !== 'default')
}

$('refreshInputs').onclick = async () => {
  const devices = await audioInputs()
  for (const id of ['microphone', 'output']) {
    const field = $(id)
    field.replaceChildren(field.options[0], ...devices.map((d, i) => new Option(d.label || 'Input ' + (i + 1), d.deviceId)))
    if (devices.some(d => d.deviceId === data.settings[id])) field.value = data.settings[id]
  }
  notify('Audio devices refreshed')
}

// With a phone device on Fedora both channels come from parec: its input is Me (agent),
// its output monitor is Them (caller). Otherwise use the microphone and computer sound settings.
async function inputs(mic, computer, onEnded, sampleRate = 48000, screenStream, phone = null) {
  if (!phone && mic && computer && data.settings.output && data.settings.output === data.settings.microphone)
    throw Error('Select different inputs for microphone and computer sound.')
  const context = new AudioContext({ sampleRate })
  const streams = [], sources = []
  let system = false, stopped = false
  async function close() {
    if (stopped) return
    stopped = true
    streams.forEach(release)
    if (system) {
      monitorFeeds.clear()
      monitorError = null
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
    async function parec(label) {
      const bus = context.createGain()
      let next = 0
      monitorFeeds.set(label, samples => {
        if (stopped) return
        const block = context.createBuffer(1, samples.length, 48000)
        block.copyToChannel(samples, 0)
        const sound = context.createBufferSource()
        sound.buffer = block
        sound.connect(bus)
        if (next < context.currentTime || next > context.currentTime + 0.5) next = context.currentTime + 0.12
        sound.start(next)
        next += block.duration
      })
      monitorError = onEnded
      system = true
      await api.startSound(label, !!phone)
      sources.push({ label, source: bus })
    }
    if (phone) {
      await parec('Me')
      await parec('Them')
    } else {
      if (mic) await device('Me', data.settings.microphone)
      if (computer && data.settings.output) await device('Them', data.settings.output)
      else if (computer && !data.mac) await parec('Them')
    }
    await context.resume()
    return { context, sources, close }
  } catch (err) { await close(); if (data.mac && !screenStream) await api.show(); throw err }
}

// Rust opens the inputs ('Me' microphone or phone input, 'Them' computer sound or phone output)
// and cuts them into phrases. Each phrase arrives as lengths and peaks; the screens hand it back
// by reference to api.speech and api.identify, so no audio passes through the web view.
async function nativeInputs(labels, phone, onEnded) {
  if (!phone && labels.length === 2 && data.settings.output && data.settings.output === data.settings.microphone)
    throw Error('Select different inputs for microphone and computer sound.')
  monitorError = onEnded
  // Phrases from before the screens are ready for them.
  let early = []
  nativeFeed = packet => early.push(packet)
  try { await api.listenStart(labels, !!phone) } catch (err) { monitorError = nativeFeed = null; throw err }
  let closed = false
  return {
    native: true,
    sources: labels.map(label => ({ label })),
    listen(receive) {
      nativeFeed = packet => receive(packet && {
        start: packet.start, draft: packet.draft,
        samples: packet.inputs.map(({ length, peak }, input) => ({ ref: { phrase: packet.id, input }, length, peak }))
      })
      early.splice(0).forEach(nativeFeed)
    },
    flush: () => api.listenFlush(),
    async close() {
      if (closed) return
      closed = true
      monitorError = null
      await api.listenFlush()
      nativeFeed = null
    }
  }
}
