// Exercise the settings, hardware and audio path together on the host.
const { app, nativeTheme } = require('electron')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const { setTimeout: delay } = require('node:timers/promises')
const dir = fs.mkdtempSync(path.join(os.tmpdir(),'toolbox-device-'))
const config = path.join(dir, 'settings.json')
const model = path.resolve(process.env.TOOLBOX_MODEL || 'dist/fixtures/ggml-tiny.bin')
const output = process.env.TOOLBOX_SCREENSHOTS
assert.ok(fs.existsSync(model))
app.setPath('userData', dir)
app.setPath('documents', dir)
nativeTheme.themeSource = 'light'
fs.writeFileSync(config, JSON.stringify({ model, language: 'no', computeDevice:'gpu:missing', cpuThreads:3 }))
global.fetch = async () => { throw Error('Unexpected network request') }
app.once('browser-window-created', (_, win) => {
  const js = code => win.webContents.executeJavaScript(code, true)
  async function snap(name) {
    if (!output) return
    await delay(220)
    fs.mkdirSync(output, { recursive:true })
    fs.writeFileSync(path.join(output, name + '.png'), (await win.webContents.capturePage()).toPNG())
  }
  win.webContents.once('did-finish-load', async () => {
    try {
      await js('window.ready.then(() => true)')
      await js("tab('settings');page('speech')")
      for (let count = 0; count < 250 && !await js('!!data.compute && tools.speech'); ++count) await delay(100)
      assert.ok(await js("data.compute.fallback && $('testDevice').disabled"))
      assert.equal(await js("$('computeDevice').value"),'gpu:missing')
      await js("setActivity('starting');api.speech()")
      assert.ok(await js("usingCPU && $('cpuThreads').disabled && $('computeDevice').disabled"))
      await js("api.finishText().then(() => setActivity(''))")
      await js("$('scanDevices').onclick()")
      const devices = await js('data.compute.devices')
      if (!devices.find(d => d.kind === 'npu')) assert.match(await js("$('npuStatus').textContent"), /unavailable/)
      for (const device of devices.filter(d => !d.issue)) {
        await js("$('computeDevice').value=" + JSON.stringify(device.id) + ";$('computeDevice').onchange()")
        await js("$('cpuThreads').value='2';$('cpuThreads').onchange()")
        const saved = JSON.parse(fs.readFileSync(config,'utf8'))
        assert.equal(saved.computeDevice,device.id)
        assert.equal(saved.cpuThreads,2)
        assert.ok(await js("!$('testDevice').disabled && $('speechInfo').textContent.includes(data.compute.current.name)"))
        await js("$('testDevice').onclick()")
        const result = await js("$('testResult').textContent")
        assert.ok(result.includes('8 s of audio in ') && result.includes(device.name),result)
        console.log(device.id, result)
      }
      await js("$('computeDevice').value='auto';$('cpuThreads').value='0';saveSettings()")
      assert.equal(await js('data.compute.current.id'),await js('data.compute.automatic.id'))
      await js("window.deviceTest = $('testDevice').onclick(); $('testDevice').click(); window.deviceTest")
      assert.match(await js("$('testResult').textContent"),/cancelled/)
      await js("$('testDevice').onclick()")
      await js("$('toast').hidden=true")
      await snap('hardware')
      win.setSize(800,590)
      await snap('hardware-small')
      assert.ok(await js("document.querySelector('main').scrollWidth <= document.querySelector('main').clientWidth"))
      nativeTheme.themeSource = 'dark'
      await snap('hardware-dark')
      console.log('Device selection, persistence, CPU fallback and hardware tests passed')
      app.exit(0)
    } catch (error) { console.error(error); app.exit(1) }
  })
})
app.on('quit', () => fs.rmSync(dir,{recursive:true,force:true}))
require('../app/main.cjs')
