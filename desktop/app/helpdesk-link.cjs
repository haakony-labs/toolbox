'use strict'
// WebSocket client for the HelpDesk container. Sends call text and metadata only, never audio.
// Frames follow helpdesk-protocol.schema.json. Unacked frames are kept per call and resent after a reconnect.
const { randomBytes } = require('node:crypto')

const BACKOFF = [1000, 2000, 5000, 10000, 30000]
const CAP = 5000
const DRAFT_GAP = 1000
const CHANNELS = new Set(['agent', 'caller'])

function privateHost(host) {
  host = host.replace(/^\[|\]$/g, '').toLowerCase()
  if (host === 'localhost' || host.endsWith('.localhost') || host === '::1') return true
  if (/^(fc|fd)[0-9a-f]{2}:|^fe80:/.test(host)) return true
  const ip = host.split('.').map(Number)
  if (ip.length !== 4 || ip.some(n => !Number.isInteger(n) || n < 0 || n > 255)) return false
  return ip[0] === 127 || ip[0] === 10 || (ip[0] === 192 && ip[1] === 168) ||
    (ip[0] === 172 && ip[1] >= 16 && ip[1] <= 31) || (ip[0] === 169 && ip[1] === 254)
}

// wss:// anywhere. ws:// only for this computer or a LAN address, with a warning.
function checkUrl(value) {
  let url
  try { url = new URL(String(value).trim()) } catch { throw Error('Enter a server address such as wss://helpdesk.example/ws/toolbox.') }
  if (url.username || url.password) throw Error('Leave the user name and password out of the address.')
  if (url.protocol === 'wss:') return { url: url.href, warning: '' }
  if (url.protocol !== 'ws:') throw Error('The address must start with wss:// (or ws:// on this computer or the LAN).')
  if (!privateHost(url.hostname)) throw Error('Use wss:// for servers outside this computer and the local network.')
  return { url: url.href, warning: 'Unencrypted connection. Use it only on this computer or a trusted local network.' }
}

const clip = (value, max) => String(value ?? '').slice(0, max)

function helpdeskLink({ WebSocket = globalThis.WebSocket, version = '0', onChange = () => {}, onGlossary = () => {},
  setTimer = setTimeout, clearTimer = clearTimeout, now = Date.now } = {}) {
  let config = { enabled: false, url: '', agent: '', token: '' }
  let socket, state = 'off', attempt = 0, retry, error = '', warning = '', authFailed = false
  let current = null, paused = false, screen = ''
  const calls = new Map()
  const drafts = new Map()
  const finals = new Set()

  function status() {
    let pending = 0
    for (const call of calls.values()) pending += call.unacked.length
    return { state, agent: config.agent, call: current, screen, paused, error, warning, pending }
  }
  const changed = () => onChange(status())

  function transmit(message) {
    if (state === 'connected' && socket) socket.send(JSON.stringify(message))
  }

  function emit(type, fields) {
    const call = calls.get(current)
    if (!call) return null
    const message = { type, call: current, seq: ++call.seq, ...fields }
    call.unacked.push(message)
    if (call.unacked.length > CAP) call.unacked.shift()
    transmit(message)
    return message
  }

  function cancelDrafts() {
    for (const entry of drafts.values()) clearTimer(entry.timer)
    drafts.clear()
  }

  function disconnect() {
    clearTimer(retry)
    retry = null
    const old = socket
    socket = null
    if (old) {
      old.onopen = old.onmessage = old.onclose = old.onerror = null
      try { old.close() } catch {}
    }
  }

  function schedule() {
    if (!config.enabled || authFailed || retry) return
    const delay = BACKOFF[Math.min(attempt, BACKOFF.length - 1)]
    attempt++
    retry = setTimer(() => { retry = null; connect() }, delay)
  }

  function resumePoint() {
    const id = current ?? [...calls.keys()].at(-1)
    const call = id && calls.get(id)
    return call ? { call: id, after: call.acked } : undefined
  }

  function receive(raw) {
    let message
    try { message = JSON.parse(String(raw)) } catch { return }
    if (!message || typeof message !== 'object') return
    if (message.type === 'welcome') {
      // The server knows the agent from the key, so a freshly pasted key learns it here.
      if (typeof message.agent === 'string' && message.agent) config.agent = clip(message.agent, 64)
      state = 'connected'
      attempt = 0
      error = ''
      for (const call of calls.values()) for (const queued of call.unacked) transmit(queued)
    } else if (message.type === 'ack') {
      const call = calls.get(message.call)
      if (!call || !Number.isInteger(message.seq)) return
      call.acked = Math.max(call.acked, Math.min(message.seq, call.seq))
      call.unacked = call.unacked.filter(m => m.seq > call.acked)
      if (call.ended && !call.unacked.length) calls.delete(message.call)
    } else if (message.type === 'screen') {
      if (message.call !== current || !/^https?:\/\//i.test(message.url ?? '')) return
      screen = clip(message.url, 2000)
    } else if (message.type === 'glossary') {
      if (!Array.isArray(message.terms)) return
      const terms = [...new Set(message.terms.filter(t => typeof t === 'string')
        .map(t => t.replace(/[\x00-\x1f]/g, ' ').trim()).filter(t => t && t.length <= 60))].slice(0, 200)
      onGlossary(terms)
    } else if (message.type === 'error') {
      error = clip(message.message || message.code, 300)
      if (message.code === 'auth') {
        error = 'This ToolBox was disconnected in HelpDesk. Press Connect to pair it again.'
        authFailed = true
        state = 'disconnected'
        disconnect()
      }
    } else return
    changed()
  }

  function connect() {
    if (!config.enabled || authFailed || socket) return
    state = 'connecting'
    changed()
    let ws
    try { ws = socket = new WebSocket(config.url) } catch (e) {
      socket = null
      error = e.message
      state = 'disconnected'
      changed()
      return schedule()
    }
    ws.onopen = () => {
      const hello = { type: 'hello', agent: config.agent, client: 'toolbox/' + version, token: config.token }
      const resume = resumePoint()
      if (resume) hello.resume = resume
      ws.send(JSON.stringify(hello))
    }
    ws.onmessage = event => receive(event.data)
    ws.onerror = () => {}
    ws.onclose = () => {
      if (socket !== ws) return
      socket = null
      if (!config.enabled) return
      state = 'disconnected'
      changed()
      schedule()
    }
  }

  return {
    status,
    configure(next) {
      const same = ['enabled', 'url', 'agent', 'token'].every(k => next[k] === config[k])
      if (same) return status()
      config = { enabled: !!next.enabled, url: next.url || '', agent: next.agent || '', token: next.token || '' }
      disconnect()
      authFailed = false
      attempt = 0
      error = ''
      warning = config.url ? checkUrl(config.url).warning : ''
      if (!config.enabled || !config.url || !config.token) {
        // Switched off: forget calls and queued text, so nothing is sent later.
        state = 'off'
        calls.clear()
        current = null
        screen = ''
        paused = false
        cancelDrafts()
        finals.clear()
        if (config.enabled) error = 'Press Connect to link this ToolBox to HelpDesk.'
      } else connect()
      changed()
      return status()
    },
    startCall({ lang = 'auto', channels = ['agent', 'caller'], device = '' } = {}) {
      if (state === 'off') return null
      if (current) this.endCall()
      current = 'c_' + randomBytes(6).toString('hex')
      calls.set(current, { seq: 0, acked: 0, unacked: [], ended: false })
      paused = false
      screen = ''
      finals.clear()
      cancelDrafts()
      const meta = { lang: clip(lang, 8), channels: channels.filter(c => CHANNELS.has(c)) }
      if (device) meta.device = clip(device, 200)
      emit('call.start', { at: new Date(now()).toISOString(), meta })
      changed()
      return current
    },
    // At most one draft per channel per second. The newest text waits for the gap; a final cancels it.
    draft({ id, channel, text }) {
      if (!current || !CHANNELS.has(channel) || !text || finals.has(id)) return
      const message = { id: clip(id, 64), channel, text: clip(text, 20000) }
      const entry = drafts.get(channel) || { last: -Infinity }
      drafts.set(channel, entry)
      const wait = entry.last + DRAFT_GAP - now()
      if (wait <= 0 && !entry.timer) {
        entry.last = now()
        emit('utterance.draft', message)
        return
      }
      entry.pending = message
      entry.timer ??= setTimer(() => {
        entry.timer = null
        const queued = entry.pending
        entry.pending = null
        if (!queued || finals.has(queued.id) || !current) return
        entry.last = now()
        emit('utterance.draft', queued)
      }, Math.max(0, wait))
    },
    final({ id, channel, speaker, t0, t1, text }) {
      if (!current || !CHANNELS.has(channel) || finals.has(id)) return false
      finals.add(id)
      const entry = drafts.get(channel)
      if (entry?.pending?.id === id) entry.pending = null
      emit('utterance.final', { id: clip(id, 64), channel, speaker: clip(speaker, 50) || channel,
        t0: Math.max(0, Number(t0) || 0), t1: Math.max(0, Number(t1) || 0), text: clip(text, 20000) })
      return true
    },
    rename(from, to) {
      if (current && from && to && from !== to) emit('speaker.rename', { from: clip(from, 50), to: clip(to, 50) })
    },
    pauseAI(on) {
      if (!current || paused === !!on) return status()
      paused = !!on
      emit('call.pause_ai', { on: paused })
      changed()
      return status()
    },
    endCall() {
      if (!current) return
      cancelDrafts()
      emit('call.end', { at: new Date(now()).toISOString() })
      const call = calls.get(current)
      call.ended = true
      if (!call.unacked.length) calls.delete(current)
      current = null
      paused = false
      changed()
    },
    close() {
      config.enabled = false
      disconnect()
      cancelDrafts()
    }
  }
}

// One hello and the first reply, on a separate socket. Resolves with the agent the server accepted.
function testConnection({ WebSocket = globalThis.WebSocket, url, agent, token, version = '0', timeout = 6000 }) {
  const { url: address } = checkUrl(url)
  if (!token) return Promise.reject(Error('Press Connect first.'))
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(address)
    const finish = (fn, value) => {
      clearTimeout(timer)
      ws.onclose = ws.onmessage = ws.onerror = null
      try { ws.close() } catch {}
      fn(value)
    }
    const timer = setTimeout(() => finish(reject, Error('No answer from the server.')), timeout)
    ws.onopen = () => ws.send(JSON.stringify({ type: 'hello', agent: agent || '', client: 'toolbox/' + version, token }))
    ws.onmessage = event => {
      let message
      try { message = JSON.parse(String(event.data)) } catch { return }
      if (message.type === 'welcome') finish(resolve, { agent: String(message.agent || agent) })
      else if (message.type === 'error') finish(reject, Error(clip(message.message || message.code, 300)))
    }
    ws.onerror = () => {}
    ws.onclose = () => finish(reject, Error('Could not connect to the server.'))
  })
}

module.exports = { helpdeskLink, testConnection, checkUrl, privateHost, BACKOFF, CAP }
