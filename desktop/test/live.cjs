// Run after npm run speech and node test/fixtures.cjs. Never open the real microphone.
const { app, dialog } = require('electron')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const { setTimeout: delay } = require('node:timers/promises')

let requests = 0, prompts = 0
global.fetch = async () => { requests++; throw Error('Unexpected network request') }
dialog.showMessageBoxSync = () => { prompts++; return 0 }
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'toolbox-live-'))
const assets = path.resolve(process.env.TOOLBOX_FIXTURES || 'dist/fixtures')
const wav = path.resolve('dist/whisper.cpp/samples/jfk.wav')
assert.ok(fs.existsSync(wav))
app.setPath('userData', dir)
app.setPath('documents', dir)
app.commandLine.appendSwitch('use-fake-device-for-media-stream')
app.commandLine.appendSwitch('use-file-for-fake-audio-capture', wav + '%noloop')
fs.mkdirSync(path.join(dir, 'speech'))
fs.copyFileSync(path.join(assets, 'campplus.onnx'), path.join(dir, 'speech', 'campplus.onnx'))
const accuracy = process.env.TOOLBOX_ACCURACY === '1'
if (accuracy) fs.symlinkSync(path.join(assets, 'ggml-large-v3-q5_0.bin'), path.join(dir,'speech','ggml-large-v3-q5_0.bin'))
fs.writeFileSync(path.join(dir, 'settings.json'), JSON.stringify({
  model: path.join(assets, 'ggml-tiny.bin'), language: 'en', saveLive: true,
  // A profile from the previous release must remain local after upgrading.
  provider: 'ollama', server: 'https://unused.invalid', trustedOllama: 'https://unused.invalid',
  accuracy, speakers: true, drafts: true, saveSound: true
}))

app.once('browser-window-created', (_, win) => {
  const js = code => win.webContents.executeJavaScript(code, true)
  async function wait(condition, timeout = 55000) {
    const deadline = Date.now() + timeout
    while (Date.now() < deadline) {
      if (await js(condition)) return
      await delay(100)
    }
    throw Error(condition + ' timed out. ' + await js("[activity, $('toast').textContent, $('text').value].join(' ')"))
  }
  win.webContents.once('did-finish-load', async () => {
    try {
      await js('window.ready.then(() => true)')
      await wait('tools.speech')
      await js(`tab('transcripts')
        const observer = new MutationObserver(() => {
          const draft = $('draft').textContent
          if (!draft) return
          window.firstPreview = { draft, final: $('text').value }
          observer.disconnect()
        })
        observer.observe($('draft'), {childList:true})
        $('listen').click()`)
      await wait("activity === 'transcribe'")
      await wait("!!window.firstPreview", 12000)
      // Earlier phrases can be final by the time a preview finishes.
      const preview = await js("window.firstPreview")
      assert.match(preview.draft, /^Me · .+/)
      assert.ok(!preview.final.includes(preview.draft))
      const root = await js("data.root")
      const active = fs.readdirSync(root).find(file => file.endsWith('.txt'))
      const saved = fs.readFileSync(path.join(root,active),'utf8')
      assert.ok(saved.startsWith(preview.final))
      assert.ok(!saved.includes(preview.draft))
      console.log('Live preview visible and separate from final text')
      await wait("/Me: .+/i.test($('text').value)")
      await js("$('rename').click(); $('newName').value='Test caller'; $('renameForm').requestSubmit()")
      await wait("$('text').value.includes('Test caller: ')")
      await delay(3200)
      await js("$('listen').click()")
      await wait("activity === ''")
      const text = await js("$('text').value")
      if (accuracy) assert.doesNotMatch(await js("$('toast').textContent"), /Large v3 failed/)
      assert.equal(requests, 0)
      assert.equal(prompts, 0)
      assert.match(text, /country|americans/i)
      assert.match(text, /Test caller: /)
      assert.doesNotMatch(text, /\] Me: /)
      assert.equal(await js("$('draft').textContent"), '')
      const items = await js('api.list()')
      const file = items.find(f => f.name.endsWith('.txt')).name
      assert.equal(await js('api.readText(' + JSON.stringify(file) + ')'), text)
      assert.ok(items.find(f => f.name === file.replace('.txt','.weba')).size > 1000)
      console.log('Whisper, speaker inference, live rename, stop flush, saved text and audio passed')
      app.exit(0)
    } catch (e) {
      console.error(e)
      app.exit(1)
    }
  })
})
app.on('quit', () => fs.rmSync(dir, { recursive: true, force: true }))
require('../app/main.cjs')
