// Linux screenshots like on Windows: snip.py freezes every monitor through the desktop portal and
// shows the selection overlay. The cropped PNG comes back through a private temporary folder.
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { spawn } = require('node:child_process')

function snipper(script, python = '/usr/bin/python3') {
  let missing = !fs.existsSync(script) || !fs.existsSync(python)
  let busy = null

  function run(args, token) {
    return new Promise(resolve => {
      const env = { ...process.env }
      delete env.XDG_ACTIVATION_TOKEN
      // A token from the desktop's launcher lets the overlay take keyboard focus.
      if (token) env.XDG_ACTIVATION_TOKEN = token
      const child = spawn(python, ['-I', '-u', script, ...args], { env, stdio: ['ignore', 'pipe', 'pipe'] })
      let out = '', err = ''
      child.stdout.on('data', data => { out += data })
      child.stderr.on('data', data => { err = (err + data).slice(-4000) })
      child.on('error', error => resolve({ unavailable: error.message }))
      child.on('close', code => {
        try { resolve(JSON.parse(out.trim().split('\n').pop())) }
        catch { resolve(code === 3 ? { unavailable: err.trim() } : { error: err.trim().split('\n').pop() || 'Screenshot helper failed' }) }
      })
    })
  }

  async function take({ grant = false, token } = {}) {
    if (missing) return { unavailable: 'Python 3 with GTK 4 is not installed.' }
    if (busy) return { busy: true }
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'toolbox-snip-'))
    const file = path.join(dir, 'snip.png')
    busy = run(grant ? ['--grant', file] : [file], token)
    try {
      const result = await busy
      if (result.unavailable) missing = true
      if (result.ok) result.image = await fs.promises.readFile(file)
      return result
    } finally {
      busy = null
      fs.rmSync(dir, { recursive: true, force: true })
    }
  }

  return { take, available: () => !missing }
}

module.exports = { snipper }
