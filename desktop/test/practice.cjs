// Optional end-to-end test with the real speech engine and a disposable profile.
const {app, dialog, nativeTheme} = require('electron')
const {setTimeout: delay} = require('node:timers/promises')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const temp = fs.mkdtempSync(path.join(os.tmpdir(),'toolbox-practice-'))
const output = process.env.TOOLBOX_SCREENSHOTS
const model = process.env.TOOLBOX_MODEL || path.resolve('dist/fixtures/ggml-tiny.bin')
const index = Number(process.env.TOOLBOX_CALL || 0)
const natural = !!process.env.TOOLBOX_NATURAL
if (output) fs.mkdirSync(output, {recursive:true})
assert.ok(fs.existsSync(model), 'Choose a multilingual model with TOOLBOX_MODEL')
app.setPath('userData',temp)
app.setPath('documents',temp)
app.commandLine.appendSwitch('mute-audio')
nativeTheme.themeSource = 'light'
fs.writeFileSync(path.join(temp,'settings.json'), JSON.stringify({
  model, language:'auto', saveSound:true
}))
let prompts = 0, requests = 0
dialog.showMessageBoxSync = () => { prompts++; return 0 }
global.fetch = async () => { requests++; throw Error('Unexpected network request') }
app.once('browser-window-created', (_,win) => {
  const wc = win.webContents
  wc.on('console-message', event => { if (event.level === 'error') console.error(event.message) })
  const js = code => wc.executeJavaScript(code,true)
  async function wait(condition, ms=40000) {
    const end = Date.now()+ms
    while (Date.now()<end) {
      if (await js(condition)) return
      await delay(100)
    }
    throw Error(condition + ' timed out. ' + await js("[activity,$('toast').textContent,timeline.innerText].join(' ')"))
  }
  async function snap(name) {
    if (!output) return
    await delay(180)
    fs.writeFileSync(path.join(output,name+'.png'),(await wc.capturePage()).toPNG())
  }
  wc.once('did-finish-load',async () => {
    try {
      await js("window.ready.then(()=>tab('transcripts'))")
      await wait('tools.speech')
      win.setSize(1360,900)
      await js("window.mediaAttempts=0; navigator.mediaDevices.getUserMedia = () => {mediaAttempts++; throw Error('Unexpected microphone access')}; $('demo').click()")
      assert.equal(await js("document.querySelectorAll('[data-call]').length"),4)
      await snap('chooser')
      if (natural) {
        await js("$('naturalPace').click()")
        assert.equal(await js("document.querySelector('#callChoices time').textContent"),'0:47')
      }
      await js("document.querySelectorAll('[data-call]')["+index+"].click()")
      if (natural) assert.match(await js("$('practiceName').textContent"),/natural pace/)
      await wait("activity==='practice' && practiceAudio.currentTime > .5")
      assert.equal(await js("displayedText()"),'')
      assert.ok(await js("!bundledTranscript && $('player').hidden"))
      await js("$('practicePause').click()")
      const position = await js('practiceAudio.currentTime')
      await delay(500)
      assert.equal(await js('practiceAudio.currentTime'),position)
      await js("$('practicePause').click()")
      await wait("timeline.children.length===1")
      assert.match(await js("displayedText()"),/Wattn support:/)
      await wait("timeline.children.length>=2")
      assert.match(await js("displayedText()"),/Customer:/)
      assert.ok(await js("timeline.children.length < 6"))
      await snap('live')
      await wait("timeline.children.length >= 6",90000)
      await snap('mid')
      nativeTheme.themeSource = 'dark'
      await snap('dark')
      nativeTheme.themeSource = 'light'
      await wait("!activity",100000)
      const count = await js("timeline.children.length")
      assert.ok(count >= 6 && count <= 10, count)
      assert.equal(await js('mediaAttempts'),0)
      assert.equal(requests,0)
      assert.equal(prompts,0)
      win.setSize(800,590)
      await snap('small')
      assert.ok(await js("timeline.clientWidth > 550 && timeline.clientHeight > 100"))
      await js("$('saveText').onclick()")
      assert.equal(await js("$('toast').textContent"),'Transcript saved')
      await js("$('newText').click()")
      assert.ok(await js("!displayedText() && !timeline.children.length"))
      // The finished sample call stays in the conversation list.
      assert.equal(await js("calls.length"), 2)
      await js("[...document.querySelectorAll('.callTab')].at(-1).querySelector('button').click()")
      assert.equal(await js("timeline.children.length"), count)
      console.log('Local sample call passed with',count,'turns, no network or microphone')
      app.exit(0)
    } catch(error) { console.error(error); app.exit(1) }
  })
})
app.on('quit',()=>fs.rmSync(temp,{recursive:true,force:true}))
require('../app/main.cjs')
