const test = require('node:test')
const assert = require('node:assert/strict')
const http = require('node:http')
const { WebSocketServer } = require('ws')
const { parseTarget, pair, linkUrl, baseOf } = require('../app/helpdesk-pair.cjs')
const { helpdeskLink, testConnection } = require('../app/helpdesk-link.cjs')

const KEY = 'hd_' + 'ab12'.repeat(12)

test('the field takes an address, a key line or a bare key', () => {
  const base = value => parseTarget(value).base
  assert.equal(base('helpdesk.example'), 'https://helpdesk.example')
  assert.equal(base('helpdesk.example:8443/whatever?x=1'), 'https://helpdesk.example:8443')
  assert.equal(base('192.168.1.235:8700'), 'http://192.168.1.235:8700')
  assert.equal(base('localhost:8700'), 'http://localhost:8700')
  assert.equal(base('ws://192.168.1.235:8700/ws/toolbox'), 'http://192.168.1.235:8700')
  assert.equal(base('wss://helpdesk.example/ws/toolbox'), 'https://helpdesk.example')
  assert.equal(base('https://10.0.0.5'), 'https://10.0.0.5')
  assert.deepEqual(parseTarget('https://helpdesk.example/pair#' + KEY), { base: 'https://helpdesk.example', token: KEY })
  assert.deepEqual(parseTarget(' http://192.168.1.235:8700/pair#' + KEY + ' '), { base: 'http://192.168.1.235:8700', token: KEY })
  assert.deepEqual(parseTarget(KEY, 'http://192.168.1.235:8700'), { base: 'http://192.168.1.235:8700', token: KEY })
  assert.throws(() => parseTarget(KEY), /whole key line/)
  assert.throws(() => parseTarget('http://helpdesk.example'), /https:\/\//)
  assert.throws(() => parseTarget('https://kari:pw@helpdesk.example'), /user name/)
  assert.throws(() => parseTarget('https://helpdesk.example/pair#hd_x'), /not complete/)
  for (const bad of ['', '   ', 'ftp://helpdesk.example', 'http://'])
    assert.throws(() => parseTarget(bad), /Enter the HelpDesk address/)
  assert.deepEqual(linkUrl('http://192.168.1.235:8700').url, 'ws://192.168.1.235:8700/ws/toolbox')
  assert.equal(linkUrl('https://helpdesk.example').url, 'wss://helpdesk.example/ws/toolbox')
  assert.equal(baseOf('wss://helpdesk.example/ws/toolbox'), 'https://helpdesk.example')
  assert.equal(baseOf(''), '')
})

// A HelpDesk that answers pairing the way the real one does. polls lists what it answers, in order.
async function helpdesk(t, { start, polls = [] } = {}) {
  const seen = []
  const server = http.createServer((request, response) => {
    let body = ''
    request.on('data', chunk => { body += chunk })
    request.on('end', () => {
      seen.push({ url: request.url, body: JSON.parse(body || 'null'), type: request.headers['content-type'] })
      const [status, answer] = request.url === '/api/pair/start'
        ? start || [200, { code: 'BX78-DB6U', device_code: 'hd_dc', verify_url: 'http://elsewhere/x', interval: 2, expires_in: 600 }]
        : polls.shift() || [200, { status: 'pending' }]
      if (status === 0) return request.socket.destroy()
      response.writeHead(status, { 'content-type': 'application/json' })
      response.end(typeof answer === 'string' ? answer : JSON.stringify(answer))
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => server.close(resolve)))
  return { base: 'http://127.0.0.1:' + server.address().port, seen }
}
const fast = { wait: async () => {}, device: 'resepsjon-pc', version: '0.14.0' }

test('pairing shows the code, polls until approved and returns the key', async t => {
  const hd = await helpdesk(t, { polls: [[200, { status: 'pending' }], [0], [200, { status: 'approved', token: KEY, agent: 'kari', name: 'Kari Nordmann' }]] })
  const codes = []
  const found = await pair({ ...fast, base: hd.base, onCode: code => codes.push(code) })
  assert.deepEqual(found, { token: KEY, agent: 'kari', name: 'Kari Nordmann' })
  // The browser opens our own address, not one the server names.
  assert.deepEqual(codes, [{ code: 'BX78-DB6U', url: hd.base + '/pair?code=BX78-DB6U' }])
  assert.deepEqual(hd.seen[0], { url: '/api/pair/start', body: { device: 'resepsjon-pc', client: 'toolbox/0.14.0' }, type: 'application/json' })
  assert.deepEqual(hd.seen.slice(1).map(s => s.body), [{ device_code: 'hd_dc' }, { device_code: 'hd_dc' }, { device_code: 'hd_dc' }])
})

test('pairing stops on denied, expired, a refusal, a timeout or Cancel', async t => {
  const fails = async (options, pattern) => assert.rejects(pair({ ...fast, ...options }), pattern)
  await fails({ base: (await helpdesk(t, { polls: [[200, { status: 'denied' }]] })).base }, /Cancelled in the browser/)
  await fails({ base: (await helpdesk(t, { polls: [[200, { status: 'expired' }]] })).base }, /ran out/)
  await fails({ base: (await helpdesk(t, { start: [429, { error: 'For mange paringer venter. Prøv igjen om litt.' }] })).base }, /For mange/)
  await fails({ base: (await helpdesk(t, { start: [200, '<html>router login</html>'] })).base }, /does not answer like HelpDesk/)
  await fails({ base: (await helpdesk(t, { polls: [[200, { status: 'approved', token: 'nope' }]] })).base }, /cannot use/)
  await fails({ base: 'http://127.0.0.1:9' }, /Could not reach HelpDesk/)
  let clock = 0
  await fails({ base: (await helpdesk(t)).base, now: () => (clock += 400000) }, /ran out/)
  const controller = new AbortController()
  const hd = await helpdesk(t)
  await fails({ base: hd.base, signal: controller.signal, wait: async () => { controller.abort() } }, /^Error: Cancelled\.$/)
  assert.equal(hd.seen.length, 1)
})

test('a pasted key with no agent learns it from welcome', async t => {
  const wss = new WebSocketServer({ port: 0 })
  await new Promise(resolve => wss.once('listening', resolve))
  t.after(() => new Promise(resolve => { for (const ws of wss.clients) ws.terminate(); wss.close(resolve) }))
  const hellos = []
  wss.on('connection', ws => ws.on('message', raw => {
    const message = JSON.parse(String(raw))
    hellos.push(message)
    ws.send(JSON.stringify(message.token === KEY ? { type: 'welcome', agent: 'kari' } : { type: 'error', code: 'auth', message: 'Nei' }))
  }))
  const url = 'ws://127.0.0.1:' + wss.address().port + '/ws/toolbox'
  const statuses = []
  const link = helpdeskLink({ version: '0.14.0', onChange: s => statuses.push(s) })
  t.after(() => link.close())
  link.configure({ enabled: true, url, agent: '', token: KEY })
  for (let i = 0; link.status().state !== 'connected'; i++) { assert.ok(i < 100); await new Promise(r => setTimeout(r, 20)) }
  assert.equal(hellos[0].agent, '')
  assert.equal(link.status().agent, 'kari')
  assert.ok(statuses.some(s => s.state === 'connected' && s.agent === 'kari'))
  assert.deepEqual(await testConnection({ url, agent: '', token: KEY }), { agent: 'kari' })
  await assert.rejects(testConnection({ url, agent: '', token: '' }), /Press Connect/)
  const off = helpdeskLink()
  assert.match(off.configure({ enabled: true, url, agent: '', token: '' }).error, /Press Connect/)
})
