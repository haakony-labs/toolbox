// Settings → HelpDesk end to end: Connect by address (browser pairing), Cancel, a pasted key line and Forget.
// node_modules/.bin/electron --ozone-platform=x11 test/helpdesk-pair.cjs; HELPDESK=<address> HELPDESK_ADMIN=<token> for a real one.
const { app, dialog, shell, BrowserWindow } = require('electron')
const assert = require('node:assert/strict')
const { spawn } = require('node:child_process')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { setTimeout: delay } = require('node:timers/promises')

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'toolbox-pair-'))
app.setPath('userData', dir)
app.setPath('documents', dir)
BrowserWindow.prototype.focus = () => {}
BrowserWindow.prototype.show = function () { this.showInactive() }
dialog.showMessageBoxSync = () => 0
dialog.showErrorBox = (title, message) => { console.error(title, message); app.exit(1) }
const step = message => console.log(new Date().toTimeString().slice(0, 8), message)
const real = process.env.HELPDESK
let fake, cookie = '', approve = true
const address = real || '127.0.0.1:8719'
const base = (/^https?:/.test(address) ? '' : 'http://') + address

async function call(method, route, body, headers = {}) {
  const response = await fetch(base + route, { method, body: body && JSON.stringify(body),
    headers: { 'content-type': 'application/json', cookie, ...headers } })
  const set = response.headers.get('set-cookie')
  if (set?.startsWith('hd_session=')) cookie = set.split(';')[0]
  const text = await response.text()
  return { status: response.status, data: text ? JSON.parse(text) : null }
}
// The browser: the fake approves when the page opens; a real HelpDesk needs Kari signed in to press «Koble til».
const opened = []
shell.openExternal = async url => {
  opened.push(url)
  if (!approve) return
  if (!real) return void await fetch(url)
  const code = new URL(url).searchParams.get('code')
  assert.equal((await call('GET', '/api/pair/info?code=' + code)).data.device, os.hostname().slice(0, 60))
  assert.equal((await call('POST', '/api/pair/approve', { code, approve: true })).status, 200)
}
async function helpdesk() {
  if (!real) {
    fake = spawn(process.execPath, [path.join(__dirname, 'fake-helpdesk.cjs'), '8719'], { env: { ...process.env, ELECTRON_RUN_AS_NODE: '1' } })
    await new Promise(resolve => fake.stdout.once('data', resolve))
    return { agent: 'demo', who: 'Demo Agent (demo)', key: base + '/pair#hd_fake_pasted_key_0001' }
  }
  const admin = { 'x-helpdesk-admin': process.env.HELPDESK_ADMIN }
  await call('POST', '/api/settings/users', { id: 'kari', name: 'Kari Nordmann', role: 'admin', password: 'kari-passord-1' }, admin)
  assert.equal((await call('POST', '/api/login', { user: 'kari', password: 'kari-passord-1' })).status, 200)
  const key = await call('POST', '/api/settings/users/kari/keys', { label: 'Resepsjonen' })
  return { agent: 'kari', who: 'Kari Nordmann (kari)', key: key.data.connect }
}

app.once('browser-window-created', (_, win) => {
  const wc = win.webContents
  const js = code => wc.executeJavaScript(code, true)
  wc.on('console-message', event => { if (event.level === 'error') console.error(event.message) })
  async function wait(condition, timeout = 15000) {
    for (const end = Date.now() + timeout; Date.now() < end; await delay(50)) if (await js(condition)) return
    throw Error(condition + ' timed out. ' + await js("[$('toast').textContent, $('helpdeskWho').textContent, $('helpdeskStatus').textContent].join(' | ')"))
  }
  wc.once('did-finish-load', async () => {
    try {
      const server = await helpdesk()
      await js('window.ready')
      const [x, y] = (process.env.TOOLBOX_WINDOW || '').split(',').map(Number)
      if (Number.isFinite(y)) win.setPosition(x, y)
      await js("tab('settings'); page('helpdesk')")
      assert.equal(await js("$('helpdeskWho').textContent"), 'Not connected yet')
      assert.equal(await js("$('helpdeskEnabled').disabled"), true)

      step('Connect with an address, then Cancel')
      approve = false
      await js("$('helpdeskTarget').value = '" + address + "'; $('helpdeskConnect').click()")
      await wait("!$('helpdeskPairRow').hidden && /^[A-Z0-9]{4}-[A-Z0-9]{4}$/.test($('helpdeskCode').textContent)")
      assert.equal(await js("$('helpdeskConnect').disabled"), true)
      if (process.env.TOOLBOX_SCREENSHOTS) fs.writeFileSync(path.join(process.env.TOOLBOX_SCREENSHOTS, 'helpdesk-pairing.png'), (await wc.capturePage()).toPNG())
      await js("$('helpdeskCancel').click()")
      await wait("$('helpdeskPairRow').hidden && !$('helpdeskConnect').disabled")
      assert.equal(await js("$('toast').textContent.includes('Cancelled')"), false)
      assert.equal(await js('data.helpdesk.token'), false)

      step('Connect with an address, approved in the browser')
      approve = true
      await js("$('helpdeskConnect').click()")
      await wait("$('helpdeskChip').textContent === 'HelpDesk: tilkoblet'")
      assert.match(opened.at(-1), /^http:\/\/[^/]+\/pair\?code=[A-Z0-9]{4}-[A-Z0-9]{4}$/)
      assert.equal(await js("$('helpdeskWho').textContent"), 'Connected as ' + server.who + ' · ' + base)
      assert.equal(await js("$('helpdeskEnabled').checked && !$('helpdeskEnabled').disabled"), true)
      if (process.env.TOOLBOX_SCREENSHOTS) fs.writeFileSync(path.join(process.env.TOOLBOX_SCREENSHOTS, 'helpdesk-connected.png'), (await wc.capturePage()).toPNG())
      const saved = JSON.parse(fs.readFileSync(path.join(dir, 'settings.json'), 'utf8')).helpdesk
      assert.equal(saved.agent, server.agent)
      assert.ok(!JSON.stringify(saved).includes('hd_'), 'key in settings.json')
      await js("$('helpdeskTest').click()")
      await wait("$('helpdeskTestResult').textContent === 'Connected as " + server.agent + "'")

      step('A call goes through')
      await js("api.helpdesk('start', { lang: 'no', channels: ['caller'], device: 'test' })")
      await wait('linkStatus.call')
      const id = await js('linkStatus.call')
      await js("api.helpdesk('final', { id: 'u1', channel: 'caller', speaker: 'Kunde', t0: 0, t1: 2, text: 'Strømmen er borte.' })")
      await js("api.helpdesk('end')")
      await delay(500)
      if (real) assert.equal((await call('GET', '/api/calls')).data.find(c => c.id === id)?.lines, 1)
      else assert.match(await (await fetch(base + '/call/' + id)).text(), /Strømmen er borte/)

      step('Paste a key line, then Forget')
      await js("$('helpdeskTarget').value = " + JSON.stringify(server.key) + "; $('helpdeskConnect').click()")
      await wait("$('helpdeskChip').textContent === 'HelpDesk: tilkoblet' && $('helpdeskWho').textContent.startsWith('Connected as " + server.agent + " ')")
      assert.equal(opened.length, 2, 'a key line opens no browser')
      await js("$('helpdeskForget').click()")
      await wait("$('helpdeskChip').textContent === 'HelpDesk: av' && $('helpdeskWho').textContent.startsWith('No key saved')")
      assert.match(await js("$('helpdeskStatus').textContent"), /Press Connect/)
      console.log('HelpDesk pairing passed against', real ? 'HelpDesk at ' + base : 'fake-helpdesk')
      app.exit(0)
    } catch (error) { console.error(error); app.exit(1) }
  })
})
app.on('quit', () => { fake?.kill(); fs.rmSync(dir, { recursive: true, force: true }) })
require('../app/main.cjs')
