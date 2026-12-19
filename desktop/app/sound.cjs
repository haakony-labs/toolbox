const { spawn } = require('node:child_process')

// PipeWire's PulseAudio compatibility layer resolves @DEFAULT_MONITOR@ at session start.
// Buffer incomplete float samples across arbitrary stdout chunk boundaries.
function computerAudio(send) {
  let current
  return {
    start() {
      if (current) throw Error('Computer audio is already running.')
      const child = spawn('parec', ['--device=@DEFAULT_MONITOR@', '--raw', '--rate=48000',
        '--format=float32le', '--channels=1', '--latency-msec=80'])
      current = child
      let pending = Buffer.alloc(0), message = ''
      child.stderr.on('data', bytes => { message = (message + bytes).slice(-1024) })
      child.stdout.on('data', bytes => {
        if (current !== child) return
        pending = Buffer.concat([pending, bytes])
        if (pending.length < 3840) return
        const end = pending.length - pending.length % 4
        send('sound', new Float32Array(pending.buffer.slice(pending.byteOffset, pending.byteOffset + end)))
        pending = pending.subarray(end)
      })
      return new Promise((resolve, reject) => {
        let started = false
        const timer = setTimeout(() => { started = true; resolve() }, 400)
        child.on('error', err => { message = err.code === 'ENOENT' ? 'Install pulseaudio-utils for computer sound.' : err.message })
        child.on('close', () => {
          clearTimeout(timer)
          const reason = message || 'Computer audio stopped. Check your default output device.'
          if (!started) reject(Error(reason))
          if (current !== child) return
          current = null
          if (started) send('soundError', reason)
        })
      })
    },
    stop() {
      const child = current
      current = null
      child?.kill()
    }
  }
}
module.exports = { computerAudio }
