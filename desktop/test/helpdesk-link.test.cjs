const test = require('node:test')
const assert = require('node:assert/strict')
const { WebSocketServer } = require('ws')
const Ajv2020 = require('ajv/dist/2020')
const schema = require('../app/helpdesk-protocol.schema.json')
const { helpdeskLink, testConnection, checkUrl, BACKOFF } = require('../app/helpdesk-link.cjs')

const ajv = new Ajv2020({ strict: false, validateFormats: false, allErrors: true })
ajv.addSchema(schema)
const outgoing = ajv.compile({ $ref: schema.$id + '#/toolbox_to_container' })
const incoming = ajv.compile({ $ref: schema.$id + '#/container_to_toolbox' })
const TOKEN = 'hd_secret_token_value'

// A local container: answers hello with welcome and acks every call message unless told not to.
async function container(t, { ack = true, onHello } = {}) {
  const wss = new WebSocketServer({ port: 0 })
  await new Promise(resolve => wss.once('listening', resolve))
  const server = { frames: [], sockets: [], ack, url: 'ws://127.0.0.1:' + wss.address().port + '/ws/toolbox' }
  const waiters = []
  server.until = (check, ms = 2000) => new Promise((resolve, reject) => {
    if (check()) return resolve()
    const timer = setTimeout(() => reject(Error('timed out; frames: ' + JSON.stringify(server.frames))), ms)
    waiters.push(() => { if (check()) { clearTimeout(timer); resolve(); return true } })
  })
  const wake = () => { for (let i = waiters.length - 1; i >= 0; i--) if (waiters[i]()) waiters.splice(i, 1) }
  server.wake = wake
  server.send = message => {
    assert.ok(incoming(message), JSON.stringify(incoming.errors))
    server.sockets.at(-1).send(JSON.stringify(message))
  }
  wss.on('connection', ws => {
    server.sockets.push(ws)
    ws.on('message', raw => {
      const message = JSON.parse(String(raw))
      assert.ok(outgoing(message), JSON.stringify(message) + ' ' + JSON.stringify(outgoing.errors))
      server.frames.push(message)
      if (message.type === 'hello') {
        if (onHello) onHello(message, ws)
        else ws.send(JSON.stringify({ type: 'welcome', agent: message.agent }))
      } else if (server.ack) ws.send(JSON.stringify({ type: 'ack', call: message.call, seq: message.seq }))
      wake()
    })
  })
  t.after(() => new Promise(resolve => {
    for (const ws of wss.clients) ws.terminate()
    wss.close(resolve)
  }))
  return server
}

// Manual clock and timers, so throttling and backoff need no waiting.
function clock() {
  const timers = new Map()
  let next = 1
  const c = { now: 0, timers,
    setTimer: (fn, ms) => { timers.set(next, { fn, at: c.now + ms, ms }); return next++ },
    clearTimer: id => timers.delete(id),
    run() { for (const [id, timer] of [...timers]) if (timer.at <= c.now) { timers.delete(id); timer.fn() } } }
  return c
}

async function connected(t, server, options = {}) {
  const c = clock()
  const statuses = []
  const link = helpdeskLink({ version: '0.14.0', now: () => c.now, setTimer: c.setTimer, clearTimer: c.clearTimer,
    onChange: s => { statuses.push(s); server.wake() }, ...options })
  t.after(() => link.close())
  link.configure({ enabled: true, url: server.url, agent: 'kari', token: TOKEN })
  await server.until(() => statuses.some(s => s.state === 'connected'))
  return { link, clock: c, statuses }
}
const calls = (server, type) => server.frames.filter(f => !type || f.type === type)
const settle = () => new Promise(resolve => setTimeout(resolve, 60))

test('hello carries agent, client and token, and acks clear the buffer', async t => {
  const server = await container(t)
  const { link } = await connected(t, server)
  assert.deepEqual(server.frames[0], { type: 'hello', agent: 'kari', client: 'toolbox/0.14.0', token: TOKEN })
  assert.match(link.startCall({ lang: 'no', device: 'Jabra Link 380' }), /^c_[0-9a-f]{12}$/)
  link.final({ id: 'u1', channel: 'caller', speaker: 'Person 1', t0: 1.5, t1: 3, text: 'Hei' })
  await server.until(() => calls(server, 'utterance.final').length === 1)
  await settle()
  assert.equal(link.status().pending, 0)
  const start = calls(server, 'call.start')[0]
  assert.deepEqual(start.meta, { lang: 'no', channels: ['agent', 'caller'], device: 'Jabra Link 380' })
  assert.ok(!Number.isNaN(Date.parse(start.at)))
})

test('sequence numbers rise by one per call message, in order', async t => {
  const server = await container(t)
  const { link } = await connected(t, server)
  link.startCall()
  link.draft({ id: 'u1', channel: 'agent', text: 'Kundeservice' })
  link.final({ id: 'u1', channel: 'agent', speaker: 'Me', t0: 0, t1: 2, text: 'Kundeservice, hei.' })
  link.rename('Person 1', 'Kari')
  link.pauseAI(true)
  link.endCall()
  await server.until(() => calls(server, 'call.end').length === 1)
  const messages = calls(server).slice(1)
  assert.deepEqual(messages.map(m => m.type),
    ['call.start', 'utterance.draft', 'utterance.final', 'speaker.rename', 'call.pause_ai', 'call.end'])
  assert.deepEqual(messages.map(m => m.seq), [1, 2, 3, 4, 5, 6])
  assert.ok(messages.every(m => m.call === messages[0].call))
  assert.notEqual(link.startCall(), messages[0].call)
  await server.until(() => calls(server, 'call.start').length === 2)
  assert.equal(calls(server, 'call.start')[1].seq, 1)
})

test('after a reconnect, hello resumes after the last ack and unacked messages are resent', async t => {
  const server = await container(t)
  const { link, clock, statuses } = await connected(t, server)
  const call = link.startCall()
  await server.until(() => calls(server, 'call.start').length === 1)
  await settle()
  server.ack = false
  link.final({ id: 'u1', channel: 'caller', speaker: 'Person 1', t0: 0, t1: 1, text: 'En' })
  link.final({ id: 'u2', channel: 'agent', speaker: 'Me', t0: 1, t1: 2, text: 'To' })
  await server.until(() => calls(server, 'utterance.final').length === 2)
  server.ack = true
  server.sockets.at(-1).terminate()
  await server.until(() => statuses.at(-1).state === 'disconnected')
  link.final({ id: 'u3', channel: 'caller', speaker: 'Person 1', t0: 2, t1: 3, text: 'Tre' })
  assert.equal(link.status().pending, 3)
  const [retry] = [...clock.timers.values()]
  assert.equal(retry.ms, BACKOFF[0])
  clock.now += retry.ms
  clock.run()
  await server.until(() => calls(server, 'hello').length === 2 && calls(server, 'utterance.final').length === 5)
  assert.deepEqual(calls(server, 'hello')[1].resume, { call, after: 1 })
  assert.deepEqual(calls(server, 'utterance.final').slice(2).map(m => m.seq), [2, 3, 4])
  await settle()
  assert.equal(link.status().pending, 0)
})

test('reconnect delays back off 1, 2, 5, 10 and 30 seconds', async t => {
  const c = clock()
  const link = helpdeskLink({ setTimer: c.setTimer, clearTimer: c.clearTimer, now: () => c.now,
    WebSocket: class { constructor() { setImmediate(() => this.onclose?.()) } close() {} } })
  t.after(() => link.close())
  link.configure({ enabled: true, url: 'ws://127.0.0.1:9/ws', agent: 'kari', token: TOKEN })
  const delays = []
  for (let i = 0; i < 6; i++) {
    await settle()
    const [timer] = [...c.timers.values()]
    delays.push(timer.ms)
    c.now += timer.ms
    c.run()
  }
  assert.deepEqual(delays, [1000, 2000, 5000, 10000, 30000, 30000])
})

test('nothing is sent or kept while the switch is off', async t => {
  const server = await container(t)
  const link = helpdeskLink({ version: '1' })
  t.after(() => link.close())
  link.configure({ enabled: false, url: server.url, agent: 'kari', token: TOKEN })
  assert.equal(link.startCall(), null)
  link.final({ id: 'u1', channel: 'caller', speaker: 'Person 1', t0: 0, t1: 1, text: 'Hemmelig' })
  await settle()
  assert.equal(server.frames.length, 0)
  assert.equal(link.status().state, 'off')

  const { link: live, statuses } = await connected(t, server)
  live.startCall()
  live.configure({ enabled: false, url: server.url, agent: 'kari', token: TOKEN })
  live.final({ id: 'u1', channel: 'caller', speaker: 'Person 1', t0: 0, t1: 1, text: 'Etter av' })
  live.configure({ enabled: true, url: server.url, agent: 'kari', token: TOKEN })
  await server.until(() => statuses.filter(s => s.state === 'connected').length === 2)
  await settle()
  assert.equal(calls(server, 'utterance.final').length, 0)
  assert.equal(calls(server, 'hello').at(-1).resume, undefined)
})

test('drafts are throttled to one a second per channel, keeping the newest text', async t => {
  const server = await container(t)
  const { link, clock } = await connected(t, server)
  link.startCall()
  link.draft({ id: 'u1', channel: 'caller', text: 'men' })
  link.draft({ id: 'u1', channel: 'caller', text: 'men det' })
  link.draft({ id: 'u1', channel: 'caller', text: 'men det er' })
  link.draft({ id: 'u2', channel: 'agent', text: 'ja' })
  await server.until(() => calls(server, 'utterance.draft').length === 2)
  clock.now += 400
  clock.run()
  await settle()
  assert.equal(calls(server, 'utterance.draft').length, 2)
  clock.now += 600
  clock.run()
  await server.until(() => calls(server, 'utterance.draft').length === 3)
  assert.deepEqual(calls(server, 'utterance.draft').map(d => [d.channel, d.text]),
    [['caller', 'men'], ['agent', 'ja'], ['caller', 'men det er']])
  // A pending draft is dropped once its final is sent, and later drafts for that id are ignored.
  link.draft({ id: 'u1', channel: 'caller', text: 'men det er hytta' })
  link.final({ id: 'u1', channel: 'caller', speaker: 'Person 1', t0: 0, t1: 2, text: 'Men det er hytta.' })
  clock.now += 1000
  clock.run()
  link.draft({ id: 'u1', channel: 'caller', text: 'stale' })
  await server.until(() => calls(server, 'utterance.final').length === 1)
  await settle()
  assert.equal(calls(server, 'utterance.draft').length, 3)
})

test('a final is sent once per id, with the draft id', async t => {
  const server = await container(t)
  const { link } = await connected(t, server)
  link.startCall()
  link.draft({ id: 'u7', channel: 'caller', text: 'nettleia' })
  const final = { id: 'u7', channel: 'caller', speaker: 'Person 1', t0: 3.2, t1: 6.9, text: 'Nettleia kommer fra nettselskapet.' }
  assert.equal(link.final(final), true)
  assert.equal(link.final(final), false)
  link.endCall()
  await server.until(() => calls(server, 'call.end').length === 1)
  const finals = calls(server, 'utterance.final')
  assert.equal(finals.length, 1)
  assert.equal(finals[0].id, calls(server, 'utterance.draft')[0].id)
  assert.deepEqual([finals[0].t0, finals[0].t1, finals[0].speaker], [3.2, 6.9, 'Person 1'])
})

test('Pause AI sends call.pause_ai only on a change', async t => {
  const server = await container(t)
  const { link } = await connected(t, server)
  assert.equal(link.pauseAI(true).paused, false)
  link.startCall()
  assert.equal(link.pauseAI(true).paused, true)
  link.pauseAI(true)
  link.pauseAI(false)
  link.endCall()
  await server.until(() => calls(server, 'call.end').length === 1)
  assert.deepEqual(calls(server, 'call.pause_ai').map(m => m.on), [true, false])
  link.startCall()
  assert.equal(link.status().paused, false)
})

test('an auth error stops reconnecting and shows the message', async t => {
  const server = await container(t, { onHello: (_, ws) => {
    ws.send(JSON.stringify({ type: 'error', code: 'auth', message: 'Ukjent eller tilbakekalt agent-token.' }))
    ws.close()
  } })
  const c = clock()
  const statuses = []
  const link = helpdeskLink({ setTimer: c.setTimer, clearTimer: c.clearTimer, onChange: s => { statuses.push(s); server.wake() } })
  t.after(() => link.close())
  link.configure({ enabled: true, url: server.url, agent: 'kari', token: 'wrong' })
  await server.until(() => statuses.some(s => s.error))
  await settle()
  assert.equal(c.timers.size, 0)
  assert.equal(link.status().state, 'disconnected')
  assert.match(link.status().error, /disconnected in HelpDesk\. Press Connect/)
  assert.equal(calls(server, 'hello').length, 1)
})

test('frames carry no audio, API keys or extra fields', async t => {
  const server = await container(t)
  const { link } = await connected(t, server)
  link.startCall({ lang: 'no', device: 'Jabra', audio: new Float32Array(16), apiKey: 'sk-live-abc' })
  link.draft({ id: 'u1', channel: 'caller', text: 'hei', samples: new Float32Array(8000) })
  link.final({ id: 'u1', channel: 'caller', speaker: 'Person 1', t0: 0, t1: 1, text: 'Hei.', audio: new Float32Array(16000),
    pcm: [0.1, 0.2], key: 'sk-live-abc' })
  link.final({ id: 'u2', channel: 'phone', speaker: 'X', t0: 0, t1: 1, text: 'wrong channel' })
  link.endCall()
  await server.until(() => calls(server, 'call.end').length === 1)
  for (const frame of calls(server)) {
    const json = JSON.stringify(frame)
    assert.doesNotMatch(json, /sk-live|samples|audio|pcm|apiKey|\d\.\d+,\d\.\d+,/)
    if (frame.type !== 'hello') assert.ok(!json.includes(TOKEN), 'token outside hello')
  }
  assert.ok(!calls(server, 'utterance.final').some(f => f.channel === 'phone'))
})

test('screen and glossary from the container', async t => {
  const server = await container(t)
  const terms = []
  const { link, statuses } = await connected(t, server, { onGlossary: list => { terms.push(list); server.wake() } })
  const call = link.startCall()
  await server.until(() => calls(server, 'call.start').length === 1)
  server.send({ type: 'screen', call: 'c_other0', url: 'https://helpdesk.lan/call/c_other0' })
  server.send({ type: 'screen', call, url: 'https://helpdesk.lan/call/' + call })
  server.send({ type: 'glossary', terms: ['Norgespris', 'spotpris', 'Norgespris', 'Elhub', 'KID-nummer'] })
  await server.until(() => terms.length === 1 && statuses.at(-1).screen)
  assert.equal(link.status().screen, 'https://helpdesk.lan/call/' + call)
  assert.deepEqual(terms[0], ['Norgespris', 'spotpris', 'Elhub', 'KID-nummer'])
})

test('server address rules and the connection test', async t => {
  assert.equal(checkUrl('wss://helpdesk.example.com/ws/toolbox').warning, '')
  for (const lan of ['ws://localhost:8700/ws/toolbox', 'ws://192.168.1.20/ws', 'ws://10.0.0.5/ws', 'ws://[::1]:8700/ws'])
    assert.match(checkUrl(lan).warning, /Unencrypted/)
  for (const bad of ['ws://helpdesk.example.com/ws', 'https://helpdesk.lan', 'wss://user:pw@helpdesk.lan/ws', 'nonsense'])
    assert.throws(() => checkUrl(bad))
  const server = await container(t)
  assert.deepEqual(await testConnection({ url: server.url, agent: 'kari', token: TOKEN }), { agent: 'kari' })
  const refusing = await container(t, { onHello: (_, ws) => ws.send(JSON.stringify({ type: 'error', code: 'auth', message: 'Nei' })) })
  await assert.rejects(testConnection({ url: refusing.url, agent: 'kari', token: 'x' }), /Nei/)
})
