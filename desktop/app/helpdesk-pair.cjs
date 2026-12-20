'use strict'
// Connecting to HelpDesk from one field: an address starts pairing in the browser, a key line is saved at once.
// The HTTP side is HelpDesk's /api/pair/start and /api/pair/poll (docs/toolbox-pairing.md in HelpDesk).
const { setTimeout: sleep } = require('node:timers/promises')
const { checkUrl, privateHost } = require('./helpdesk-link.cjs')

const KEY = /^hd_[\w-]{8,500}$/
const CODE = /^[A-Z0-9]{4}-[A-Z0-9]{4}$/
const BAD = 'Enter the HelpDesk address, such as helpdesk.example or 192.168.1.10:8700.'
const clip = (value, max) => typeof value === 'string' ? value.slice(0, max) : ''

// The link address for a base such as http://192.168.1.235:8700.
function linkUrl(base) {
  return checkUrl(base.replace(/^http/, 'ws') + '/ws/toolbox')
}

// The base a saved link address belongs to, for showing in the field.
function baseOf(url) {
  try {
    const u = new URL(url)
    return (u.protocol === 'wss:' ? 'https://' : 'http://') + u.host
  } catch { return '' }
}

// What the field holds: { base, token }. token is set for a key line, or a bare key when an address is saved.
function parseTarget(value, saved = '') {
  const text = String(value ?? '').trim()
  if (!text) throw Error(BAD)
  if (KEY.test(text)) {
    if (!saved) throw Error('Paste the whole key line from HelpDesk, or enter the address first.')
    return { base: saved, token: text }
  }
  const scheme = /^[a-z][a-z0-9+.-]*:\/\//i.test(text)
  let url
  try { url = new URL(scheme ? text : 'http://' + text) } catch { throw Error(BAD) }
  const http = { 'ws:': 'http:', 'wss:': 'https:', 'http:': 'http:', 'https:': 'https:' }[url.protocol]
  if (!http || !url.hostname) throw Error(BAD)
  if (url.username || url.password) throw Error('Leave the user name and password out of the address.')
  const secure = scheme ? http === 'https:' : !privateHost(url.hostname)
  if (!secure && !privateHost(url.hostname)) throw Error('Use https:// for a HelpDesk outside this computer and the local network.')
  const base = (secure ? 'https://' : 'http://') + url.host
  let token = ''
  if (url.hash.startsWith('#hd_')) {
    token = decodeURIComponent(url.hash.slice(1))
    if (!KEY.test(token)) throw Error('That key is not complete. Copy the whole line again.')
  }
  linkUrl(base)
  return { base, token }
}

// Starts pairing and waits for the agent to approve it in the browser. Resolves with { token, agent, name }.
async function pair({ base, device = '', version = '0', fetch = globalThis.fetch, onCode = () => {}, signal,
  wait = (ms, s) => sleep(ms, undefined, { signal: s }), now = Date.now }) {
  const cancelled = () => Object.assign(Error('Cancelled.'), { cancelled: true })
  async function post(path, body) {
    let response
    try {
      response = await fetch(base + path, { method: 'POST', headers: { 'content-type': 'application/json' },
        body: JSON.stringify(body), signal, redirect: 'error' })
    } catch (error) {
      if (signal?.aborted) throw cancelled()
      throw Object.assign(Error('Could not reach HelpDesk at ' + base + '.'), { network: true })
    }
    const data = await response.json().catch(() => null)
    if (!response.ok) throw Error(clip(data?.error, 300) || 'HelpDesk answered ' + response.status + '.')
    if (!data || typeof data !== 'object') throw Error('That address does not answer like HelpDesk.')
    return data
  }

  const start = await post('/api/pair/start', { device: clip(device, 60), client: 'toolbox/' + version })
  if (!CODE.test(start.code) || typeof start.device_code !== 'string') throw Error('That address does not answer like HelpDesk.')
  onCode({ code: start.code, url: base + '/pair?code=' + start.code })
  const every = Math.min(Math.max(Number(start.interval) || 2, 1), 10) * 1000
  const until = now() + Math.min(Math.max(Number(start.expires_in) || 600, 30), 900) * 1000
  const expired = 'The code ran out. Press Connect to try again.'
  for (;;) {
    try { await wait(every, signal) } catch { throw cancelled() }
    if (signal?.aborted) throw cancelled()
    if (now() > until) throw Error(expired)
    let answer
    try { answer = await post('/api/pair/poll', { device_code: start.device_code }) } catch (error) {
      if (error.network) continue
      throw error
    }
    if (answer.status === 'approved') {
      if (!KEY.test(answer.token ?? '')) throw Error('HelpDesk sent a key ToolBox cannot use.')
      return { token: answer.token, agent: clip(answer.agent, 64), name: clip(answer.name, 100) }
    }
    if (answer.status === 'denied') throw Error('Cancelled in the browser.')
    if (answer.status === 'expired') throw Error(expired)
  }
}

module.exports = { parseTarget, pair, linkUrl, baseOf }
