// Test only the bundled synthetic call. Optional recognition uses local Whisper.
const { app, nativeTheme } = require('electron')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const { setTimeout: delay } = require('node:timers/promises')
const dir = fs.mkdtempSync(path.join(os.tmpdir(),'toolbox-demo-'))
const assets = path.resolve(process.env.TOOLBOX_FIXTURES || 'dist/fixtures')
const output = process.env.TOOLBOX_SCREENSHOTS
const recognize = process.env.TOOLBOX_REPLAY
if (output) fs.mkdirSync(output,{recursive:true})
app.setPath('userData', dir)
app.setPath('documents', dir)
app.commandLine.appendSwitch('mute-audio')
nativeTheme.themeSource = 'light'
const model = path.join(assets, recognize === 'tiny' ? 'ggml-tiny.bin' : 'ggml-large-v3-q5_0.bin')
const voice = path.join(assets,'campplus.onnx')
fs.mkdirSync(path.join(dir,'speech'))
if (fs.existsSync(voice)) fs.copyFileSync(voice,path.join(dir,'speech','campplus.onnx'))
fs.writeFileSync(path.join(dir,'settings.json'), JSON.stringify({
  model:fs.existsSync(model) ? model : '', language:'no', speakers:fs.existsSync(voice),
}))
let requests = 0
global.fetch = async () => { requests++; throw Error('Unexpected network request') }
app.once('browser-window-created', (_,win) => {
  const wc = win.webContents
  wc.on('console-message', event => { if (event.level === 'error') console.error(event.message) })
  const js = code => wc.executeJavaScript(code, true)
  async function wait(condition) {
    const deadline = Date.now() + 11000
    while (Date.now() < deadline) {
      if (await js(condition)) return
      await delay(80)
    }
    throw Error(condition + ' timed out. ' + await js("[$('toast').textContent].join(' ')"))
  }
  const snap = async name => {
    if (!output) return
    await delay(250)
    fs.writeFileSync(path.join(output,name+'.png'),(await wc.capturePage()).toPNG())
  }
  wc.once('did-finish-load',async () => {
    try {
      await js("window.ready.then(()=>tab('transcripts'))")
      await delay(350)
      await snap('ready')
      await js("$('guided').onclick()")
      await delay(300)
      assert.equal(await js("timeline.children.length"), 1)
      assert.ok(await js("!callAudio.paused"))
      assert.ok(await js('callAudio.duration>70 && callAudio.duration<72'))
      await wait("callAudio.currentTime >= 4 && timeline.children.length >= 3")
      await js("callAudio.pause()")
      assert.doesNotMatch(await js('timeline.innerText'),/hytta/)
      assert.equal(await js("new Set([...timeline.querySelectorAll('.speakerName')].map(n=>n.textContent)).size"),2)
      await js("$('chapters').children[3].click()")
      assert.doesNotMatch(await js('displayedText()'),/senest 14/)
      await js("$('chapters').children[1].click()")
      assert.doesNotMatch(await js('displayedText()'),/på min side hos Elhub|nyttår/)
      assert.equal(await js('timeline.children.length'),11)
      console.log('Progressive local replay, chapter jumps and rewind passed')
      await snap('call')
      win.setSize(1360,900)
      await js("followPlayback(true,true)")
      await snap('wide')
      nativeTheme.themeSource = 'dark'
      await snap('dark')
      nativeTheme.themeSource = 'light'
      await js("$('setup').click()")
      await snap('speech')
      win.setSize(800,590)
      await snap('small-settings')
      await js("tab('transcripts')")
      await snap('small')
      assert.ok(await js("$('transcripts').scrollWidth <= $('transcripts').clientWidth && timeline.clientHeight > 75"))

      for (const page of ['speech','general','storage','clip','shortcuts','capture']) {
        await js("tab('settings');page('" + page + "')")
        assert.ok(await js("document.querySelector('main').scrollWidth <= document.querySelector('main').clientWidth"), page)
      }
      await js("tab('transcripts');$('chapters').children[4].click()")
      assert.equal(await js("timeline.children.length"),22)
      await js("$('editText').click()")
      assert.equal(await js("$('text').hidden"),false)
      await js("$('editText').click();timeline.querySelector('.speakerName').click()")
      assert.equal(await js("$('speaker').value"),'Person 1')
      await js("$('cancelRename').click();$('newText').click()")
      assert.ok(await js("!bundledTranscript && $('player').hidden"))
      console.log('Passed playback, edit, speaker and responsive settings tests')
      if (recognize) {
        await js("loadDemo()")
        await js("importCall()")
        const text = await js("$('text').value")
        if (output) fs.writeFileSync(path.join(output,'replay.txt'),text)
        assert.ok(text.length > 150,text)
        assert.match(text,/Person 2:/)
        if (recognize !== 'tiny') assert.match(text,/hytta/i)
        assert.equal(await js('activity'),'')
        console.log('Passed audio decode, local Whisper and voice identification', text.trim().split('\n').length, 'lines')
      }
      assert.equal(requests,0)
      app.exit(0)
    } catch(err) { console.error(err); app.exit(1) }
  })
})
app.on('quit', () => fs.rmSync(dir,{recursive:true,force:true}))
require('../app/main.cjs')
