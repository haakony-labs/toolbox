// HelpDesk link end to end: a live session from a fake microphone, then a sample call, against a local container.
// Run after npm run speech and node test/fixtures.cjs: node_modules/.bin/electron test/helpdesk.cjs
const { app, dialog, shell, BrowserWindow } = require('electron')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { setTimeout: delay } = require('node:timers/promises')
const { WebSocketServer } = require('ws')
const Ajv2020 = require('ajv/dist/2020')
const schema = require('../app/helpdesk-protocol.schema.json')

const ajv = new Ajv2020({ strict: false, validateFormats: false })
ajv.addSchema(schema)
const valid = ajv.compile({ $ref: schema.$id + '#/toolbox_to_container' })
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'toolbox-helpdesk-'))
const assets = path.resolve(process.env.TOOLBOX_FIXTURES || 'dist/fixtures')
const wav = path.resolve('dist/whisper.cpp/samples/jfk.wav')
const output = process.env.TOOLBOX_SCREENSHOTS
if (output) fs.mkdirSync(output, { recursive: true })
app.setPath('userData', dir)
app.setPath('documents', dir)
app.commandLine.appendSwitch('mute-audio')
app.commandLine.appendSwitch('use-fake-device-for-media-stream')
app.commandLine.appendSwitch('use-file-for-fake-audio-capture', wav + '%noloop')
let requests = 0, opened = []
global.fetch = async () => { requests++; throw Error('Unexpected network request') }
dialog.showMessageBoxSync = () => 0
dialog.showErrorBox = (title, message) => { console.error(title, message); app.exit(1) }
// Test windows go to the side monitor (TOOLBOX_WINDOW="x,y") and never take focus.
BrowserWindow.prototype.focus = () => {}
BrowserWindow.prototype.show = function () { this.showInactive() }
const step = message => console.log(new Date().toTimeString().slice(0, 8), message)
shell.openExternal = async url => { opened.push(url) }

const frames = []
const wss = new WebSocketServer({ port: 0 })
wss.on('connection', ws => ws.on('message', raw => {
  const message = JSON.parse(String(raw))
  assert.ok(valid(message), JSON.stringify(message) + JSON.stringify(valid.errors))
  frames.push(message)
  const reply = value => ws.send(JSON.stringify(value))
  if (message.type === 'hello') return reply({ type: 'welcome', agent: message.agent })
  if (message.type === 'call.start') {
    reply({ type: 'screen', call: message.call, url: 'http://localhost:8700/call/' + message.call })
    reply({ type: 'glossary', terms: ['Norgespris', 'Elhub'] })
  }
  reply({ type: 'ack', call: message.call, seq: message.seq })
}))
const of = type => frames.filter(f => f.type === type)


app.once('browser-window-created', (_, win) => {
  const wc = win.webContents
  const js = code => wc.executeJavaScript(code, true)
  wc.on('console-message', event => { if (event.level === 'error') console.error(event.message) })
  async function wait(condition, timeout = 60000) {
    const deadline = Date.now() + timeout
    while (Date.now() < deadline) {
      if (await js(condition)) return
      await delay(100)
    }
    throw Error(condition + ' timed out. ' + await js("[activity, $('toast').textContent, $('helpdeskChip').textContent].join(' ')"))
  }
  const snap = async name => output && fs.writeFileSync(path.join(output, name + '.png'), (await wc.capturePage()).toPNG())
  wc.once('did-finish-load', async () => {
    try {
      await js('window.ready')
      await wait('tools.speech')
      win.setSize(1360, 900)
      const [x, y] = (process.env.TOOLBOX_WINDOW || '').split(',').map(Number)
      if (Number.isFinite(y)) win.setPosition(x, y)
      step('ready')
      assert.equal(await js("$('helpdeskChip').textContent"), 'HelpDesk: av')
      await js("applyState(api.helpdeskToken('hd_test_token'))")
      await wait("$('helpdeskChip').textContent === 'HelpDesk: tilkoblet'")
      assert.ok(!fs.readFileSync(path.join(dir, 'settings.json'), 'utf8').includes('hd_test_token'), 'token in settings.json')
      assert.equal(of('hello')[0].token, 'hd_test_token')

      step('connected')
      // Live session: the fake microphone is the agent channel.
      await js("tab('transcripts'); $('speechMic').checked = true; $('speechComputer').checked = false; $('listen').click()")
      await wait("activity === 'transcribe'")
      await wait("!$('helpdeskOpen').disabled")
      const live = of('call.start')[0]
      assert.deepEqual(live.meta, { lang: 'en', channels: ['agent'], device: 'Microphone' })
      await wait("$('text').value.includes('Me:')")
      await js("$('pauseAI').click()")
      await wait("!$('helpdeskPaused').hidden")
      await js("$('helpdeskOpen').click()")
      // New during a live session starts the next call and keeps the first one as a tab.
      await js("$('newText').click()")
      for (let i = 0; of('call.start').length < 2; i++) { assert.ok(i < 200, 'no second call.start'); await delay(100) }
      assert.equal(await js('activity'), 'transcribe')
      await wait("document.querySelectorAll('.callTab').length === 2")
      await snap('helpdesk-live')
      await js("$('listen').click()")
      await wait("!activity")
      await delay(300)
      const next = of('call.start')[1]
      assert.equal(next.seq, 1)
      assert.equal(frames.filter(f => f.call === next.call).at(-1).type, 'call.end')
      await js("[...document.querySelectorAll('.callTab')].at(-1).querySelector('button').click()")
      assert.match(await js("$('text').value"), /Me:/)
      const liveFrames = frames.filter(f => f.call === live.call)
      assert.deepEqual(liveFrames.map(f => f.seq), liveFrames.map((_, i) => i + 1))
      assert.equal(liveFrames.at(-1).type, 'call.end')
      const finals = liveFrames.filter(f => f.type === 'utterance.final')
      assert.ok(finals.length >= 1 && finals.every(f => f.channel === 'agent' && f.speaker === 'Me' && f.t1 > f.t0))
      assert.equal(new Set(finals.map(f => f.id)).size, finals.length, 'one final per id')
      for (const draft of liveFrames.filter(f => f.type === 'utterance.draft'))
        assert.ok(liveFrames.indexOf(draft) < liveFrames.indexOf(finals.find(f => f.id === draft.id) || liveFrames.at(-1)))
      assert.deepEqual(liveFrames.filter(f => f.type === 'call.pause_ai').map(f => f.on), [true])
      assert.deepEqual(opened, ['http://localhost:8700/call/' + live.call])

      step('live session checked')
      // Sample call: the stereo recording gives an agent and a caller channel.
      await js("$('demo').click(); document.querySelector('[data-call]').click()")
      await wait("activity === 'practice'")
      await wait("timeline.children.length >= 3", 90000)
      await js("$('rename').disabled = false; $('rename').click(); $('speaker').value = 'Customer'; $('newName').value = 'Kari'; $('renameForm').requestSubmit()")
      await snap('helpdesk-practice')
      await js("$('listen').click()")
      await wait("!activity", 90000)
      await delay(300)
      const sample = of('call.start')[2]
      assert.equal(await js("document.querySelectorAll('.callTab').length"), 3)
      const sampleFrames = frames.filter(f => f.call === sample.call)
      const turns = sampleFrames.filter(f => f.type === 'utterance.final')
      assert.ok(turns.some(f => f.channel === 'caller') && turns.some(f => f.channel === 'agent'))
      assert.deepEqual(of('speaker.rename').map(f => [f.from, f.to]), [['Customer', 'Kari']])
      assert.equal(sampleFrames.at(-1).type, 'call.end')

      step('sample call checked')
      // Off: no new frames, chip says av, panel hidden.
      const before = frames.length
      await js("$('helpdeskEnabled').checked = false; saveHelpdesk()")
      await wait("$('helpdeskChip').textContent === 'HelpDesk: av' && $('helpdeskPanel').hidden")
      await js("$('demo').click(); document.querySelector('[data-call]').click()")
      await wait("activity === 'practice' && timeline.children.length >= 1", 60000)
      await js("$('listen').click()")
      await wait("!activity", 90000)
      assert.equal(frames.length, before)
      assert.equal(requests, 0)
      for (const frame of frames) assert.doesNotMatch(JSON.stringify(frame), /samples|audio|pcm/)
      console.log('HelpDesk link passed:', finals.length, 'live finals,', turns.length, 'sample turns,', frames.length, 'frames')
      app.exit(0)
    } catch (error) { console.error(error); app.exit(1) }
  })
})
app.on('quit', () => { wss.close(); fs.rmSync(dir, { recursive: true, force: true }) })
wss.once('listening', () => {
  fs.writeFileSync(path.join(dir, 'settings.json'), JSON.stringify({
    model: path.join(assets, 'ggml-tiny.bin'), language: 'en', drafts: true,
    helpdesk: { enabled: true, url: 'ws://127.0.0.1:' + wss.address().port + '/ws/toolbox', agent: 'kari' }
  }))
  require('../app/main.cjs')
})
