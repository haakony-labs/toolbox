const { spawn, execFile } = require('node:child_process')
const { promisify } = require('node:util')

// PipeWire's PulseAudio compatibility layer resolves @DEFAULT_MONITOR@ at session start.
// One parec per input key ('Me' or 'Them'). Buffer incomplete float samples across chunk boundaries.
function computerAudio(send) {
  const current = new Map()
  function stop(key) {
    for (const [name, child] of current) if (!key || key === name) {
      current.delete(name)
      child.kill()
    }
  }
  return {
    start(device = '@DEFAULT_MONITOR@', key = 'Them') {
      if (current.has(key)) throw Error('Computer audio is already running.')
      const child = spawn('parec', ['--device=' + device, '--raw', '--rate=48000',
        '--format=float32le', '--channels=1', '--latency-msec=80'])
      current.set(key, child)
      let pending = Buffer.alloc(0), message = ''
      child.stderr.on('data', bytes => { message = (message + bytes).slice(-1024) })
      child.stdout.on('data', bytes => {
        if (current.get(key) !== child) return
        pending = Buffer.concat([pending, bytes])
        if (pending.length < 3840) return
        const end = pending.length - pending.length % 4
        send('sound', { key, samples: new Float32Array(pending.buffer.slice(pending.byteOffset, pending.byteOffset + end)) })
        pending = pending.subarray(end)
      })
      return new Promise((resolve, reject) => {
        let started = false
        const timer = setTimeout(() => { started = true; resolve() }, 400)
        child.on('error', err => { message = err.code === 'ENOENT' ? 'Install pulseaudio-utils for computer sound.' : err.message })
        child.on('close', () => {
          clearTimeout(timer)
          const reason = message || (key === 'Me' ? 'The phone device input stopped.' : 'Computer audio stopped. Check your output device.')
          if (!started) reject(Error(reason))
          if (current.get(key) !== child) return
          current.delete(key)
          if (started) send('soundError', reason)
        })
      })
    },
    stop
  }
}

// Phone and headset devices: each output (sink) with the input (source) on the same sound card.
function pairDevices(sinks, sources) {
  const card = device => device.properties?.['device.name']
  return sinks.filter(sink => sink.name).map(sink => {
    const inputs = sources.filter(s => card(s) && card(s) === card(sink) && !s.monitor_source &&
      s.properties?.['device.class'] !== 'monitor' && !/\.monitor$/.test(s.name))
    const input = inputs.find(s => /mic|mono|headset/i.test(s.name)) || inputs[0]
    return { id: sink.name, label: sink.description || sink.name, monitor: sink.monitor_source || sink.name + '.monitor',
      input: input?.name || '' }
  })
}

async function phoneDevices() {
  const list = async kind => {
    const { stdout } = await promisify(execFile)('pactl', ['-f', 'json', 'list', kind], { timeout: 5000 })
    return JSON.parse(stdout)
  }
  try {
    const [sinks, sources] = await Promise.all([list('sinks'), list('sources')])
    return pairDevices(sinks, sources).filter(device => device.input)
  } catch (error) {
    throw Error(error.code === 'ENOENT' ? 'Install pulseaudio-utils to choose a phone device.' : 'Could not list sound devices.')
  }
}
module.exports = { computerAudio, pairDevices, phoneDevices }
