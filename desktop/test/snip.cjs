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
      const editors = []
      app.on('browser-window-created', (_, editor) => editors.push(editor))
      async function shoot(...steps) {
        const done = js('screenshot().then(() => true)')
        await delay(3500)
        assert.equal(win.isVisible(), false, 'Toolbox hides while the overlay is up')
        if (output) await input('shot ' + path.join(output, 'overlay.png'))
        await input(...steps)
        assert.equal(await limit(done, 'The screenshot after ' + steps.join(', ')), true)
        await delay(400)
      }
      async function editor() {
        for (let wait = 0; wait < 50 && !editors.length; wait++) await delay(100)
        const window = editors.shift()
        assert.ok(window, 'An editor window opened')
        const page = code => window.webContents.executeJavaScript(code, true)
        await page('ready')
        assert.equal(window.isVisible(), true)
        const close = () => new Promise(resolve => { window.once('closed', resolve); window.close() })
        return { window, page, close, size: () => page("[$('canvas').width, $('canvas').height]") }
      }
      async function newest() {
        const [file] = await js('api.list()')
        return size(Buffer.from(await js(`api.readImage(${JSON.stringify(file.name)})`)))
      }

      await shoot('to 200 150', 'down', 'drag 400 300', 'up')
      let edit = await editor()
      assert.equal(win.isVisible(), true)
      assert.deepEqual(await edit.size(), [400, 300])
      const focused = edit.window.isFocused()
      if (output) await input('shot ' + path.join(output, 'editor.png'))
      await edit.page("$('saveImage').onclick()")
      assert.deepEqual(await newest(), [400, 300])
      await edit.close()
      console.log('Dragging an area opened a 400 × 300 screenshot in its own editor window; focused:', focused)

      const before = await js('api.list()')
      await shoot('to 300 300', 'right')
      assert.equal(win.isVisible(), true)
      assert.equal(editors.length, 0)
      assert.deepEqual(await js('api.list()'), before)
      console.log('Right-click cancelled and brought Toolbox back unchanged')

      await shoot('to 1500 300', 'down', 'up')
      edit = await editor()
      assert.deepEqual(await edit.size(), [1024, 768])
      if (output) await input('shot ' + path.join(output, 'editor-large.png'))
      await edit.page("$('saveImage').onclick()")
      assert.deepEqual(await newest(), [1024, 768])
      await edit.close()
      console.log('A click on the second monitor took that whole screen')

      await js("$('autoSave').checked = true; saveSettings()")
      await shoot('to 1100 200', 'down', 'drag 400 200', 'up')
      edit = await editor()
      await edit.close()
      assert.deepEqual(await newest(), [400, 200])
      console.log('An area across both monitors was captured and saved when its window closed')

      await js("refreshLibrary().then(() => document.querySelector('#media .tools button').click())")
      edit = await editor()
      assert.deepEqual(await edit.size(), [400, 200])
      await edit.close()
      console.log('Edit in the library opens the saved screenshot in an editor window')

      const left = ['.', 'Pictures'].flatMap(sub => fs.readdirSync(path.join(process.env.HOME, sub)))
      assert.deepEqual(left.filter(name => name.startsWith('Screenshot')), [])
      console.log('The portal’s full-desktop files were deleted')

      const pngs = () => fs.readdirSync(dir, { recursive: true }).filter(name => String(name).endsWith('.png')).length
      const count = pngs()
      await js("document.querySelector('#media .tools button').click()")
      await editor()
      app.once('will-quit', event => {
        event.preventDefault()
        const ok = pngs() === count + 1
        console.log(ok ? 'Quitting auto-saved the open screenshot first' : 'Quitting lost the open screenshot')
        app.exit(ok ? 0 : 1)
      })
      setTimeout(() => { console.error('Toolbox did not quit'); app.exit(1) }, 20000)
      js('api.quit()').catch(() => {})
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
