// Screenshot overlay end to end. Run through test/snip.sh, which provides a headless GNOME session.
const { app } = require('electron')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const { spawn, execFileSync } = require('node:child_process')
const { setTimeout: delay } = require('node:timers/promises')
const dir = fs.mkdtempSync(path.join(process.env.HOME, 'toolbox-snip-'))
const output = process.env.TOOLBOX_SCREENSHOTS
app.setPath('userData', dir)
app.setPath('documents', dir)

const driver = spawn('python3', [path.join(__dirname, 'gnome-input.py')], { stdio: ['pipe', 'pipe', 'inherit'] })
const pending = []
driver.stdout.on('data', data => { for (const _ of String(data).trim().split('\n')) pending.shift()?.() })
const stopped = code => { console.error('The input driver stopped with code', code); app.exit(1) }
driver.on('exit', stopped)
const limit = (promise, what) => Promise.race([promise, delay(20000).then(() => { throw new Error(what + ' timed out') })])
const input = (...lines) => lines.reduce((done, line) => done.then(() => limit(new Promise(resolve => {
  pending.push(resolve)
  driver.stdin.write(line + '\n')
}), line)), Promise.resolve())

function permit(answer) {
  execFileSync('gdbus', ['call', '--session', '--dest', 'org.freedesktop.impl.portal.PermissionStore',
    '--object-path', '/org/freedesktop/impl/portal/PermissionStore', '--method',
    'org.freedesktop.impl.portal.PermissionStore.SetPermission', 'screenshot', 'true', 'screenshot',
    'haakony-toolbox', `['${answer}']`])
}

function size(png) {
  return [png.readUInt32BE(16), png.readUInt32BE(20)]
}

app.once('browser-window-created', (_, win) => {
  const js = code => win.webContents.executeJavaScript(code, true)
  win.webContents.once('did-finish-load', async () => {
    try {
      await js('window.ready.then(() => true)')
      assert.equal(await js('data.snip'), true, 'python3 with GTK 4 is needed for this test')
      await js("tab('captures')")

      await js('screenshot()')
      assert.ok(await js("$('snipDialog').open"))
      assert.match(await js("$('snipText').textContent"), /asks once/)
      await js("$('snipCancel').click()")
      console.log('Without permission Toolbox explains the one-time desktop question')

      permit('yes')
      async function shoot(...steps) {
        const done = js('screenshot().then(() => true)')
        await delay(3500)
        assert.equal(win.isVisible(), false, 'Toolbox hides while the overlay is up')
        if (output) await input('shot ' + path.join(output, 'overlay.png'))
        await input(...steps)
        assert.equal(await limit(done, 'The screenshot after ' + steps.join(', ')), true)
        await delay(400)
      }
      async function saved() {
        await js("$('saveImage').onclick()")
        const [file] = await js('api.list()')
        return size(Buffer.from(await js(`api.readImage(${JSON.stringify(file.name)})`)))
      }

      await shoot('to 200 150', 'down', 'drag 400 300', 'up')
      assert.equal(win.isVisible(), true)
      assert.equal(await js("$('editor').hidden"), false)
      assert.deepEqual(await saved(), [400, 300])
      console.log('Dragging an area opened a 400 × 300 screenshot in the editor')

      const before = await js('api.list()')
      await shoot('to 300 300', 'right')
      assert.equal(win.isVisible(), true)
      assert.deepEqual(await js('api.list()'), before)
      console.log('Right-click cancelled and brought Toolbox back unchanged')

      await shoot('to 1500 300', 'down', 'up')
      assert.deepEqual(await saved(), [1024, 768])
      console.log('A click on the second monitor took that whole screen')

      await shoot('to 1100 200', 'down', 'drag 400 200', 'up')
      assert.deepEqual(await saved(), [400, 200])
      console.log('An area across both monitors was captured')

      const left = ['.', 'Pictures'].flatMap(sub => fs.readdirSync(path.join(process.env.HOME, sub)))
      assert.deepEqual(left.filter(name => name.startsWith('Screenshot')), [])
      console.log('The portal’s full-desktop files were deleted')
      app.exit(0)
    } catch (err) {
      console.error(err)
      app.exit(1)
    }
  })
})
app.on('quit', () => {
  driver.off('exit', stopped)
  driver.kill()
  fs.rmSync(dir, { recursive: true, force: true })
})
require('../app/main.cjs')
