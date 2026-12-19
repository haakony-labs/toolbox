// A stand-in HelpDesk container for trying the link by hand. Prints every frame and acks it.
// From desktop/: node test/fake-helpdesk.cjs [port] [--refuse] [--no-ack], then ws://localhost:8710/ws/toolbox.
const http = require('node:http')
const { WebSocketServer } = require('ws')
const Ajv2020 = require('ajv/dist/2020')
const schema = require('../app/helpdesk-protocol.schema.json')

const args = process.argv.slice(2)
const port = Number(args.find(a => /^\d+$/.test(a)) || 8710)
const refuse = args.includes('--refuse'), noAck = args.includes('--no-ack')
const ajv = new Ajv2020({ strict: false, validateFormats: false })
ajv.addSchema(schema)
const valid = ajv.compile({ $ref: schema.$id + '#/toolbox_to_container' })
const lines = new Map()

const server = http.createServer((request, response) => {
  const id = request.url.match(/^\/call\/(c_\w+)/)?.[1]
  response.writeHead(id ? 200 : 404, { 'content-type': 'text/plain; charset=utf-8' })
  response.end(id ? 'Fake HelpDesk · ' + id + '\n\n' + (lines.get(id) || []).join('\n') + '\n' : 'Not found\n')
})
const wss = new WebSocketServer({ server, path: '/ws/toolbox' })
const time = () => new Date().toTimeString().slice(0, 8)

wss.on('connection', ws => {
  console.log(time(), 'connected')
  ws.on('message', raw => {
    const message = JSON.parse(String(raw))
    const shown = message.type === 'hello' ? { ...message, token: '…' + String(message.token).slice(-4) } : message
    console.log(time(), valid(message) ? '' : 'INVALID ' + JSON.stringify(valid.errors), JSON.stringify(shown))
    const reply = value => ws.send(JSON.stringify(value))
    if (message.type === 'hello') {
      if (refuse) return reply({ type: 'error', code: 'auth', message: 'Refused by fake-helpdesk (--refuse).' })
      return reply({ type: 'welcome', agent: message.agent })
    }
    if (message.type === 'call.start') {
      lines.set(message.call, [])
      reply({ type: 'screen', call: message.call, url: 'http://localhost:' + port + '/call/' + message.call })
      reply({ type: 'glossary', terms: ['Norgespris', 'spotpris', 'nettleie', 'Elhub', 'KID-nummer'] })
    }
    if (message.type === 'utterance.final')
      lines.get(message.call)?.push(`[${message.t0.toFixed(1)}] ${message.channel}/${message.speaker}: ${message.text}`)
    if (!noAck) reply({ type: 'ack', call: message.call, seq: message.seq })
  })
  ws.on('close', () => console.log(time(), 'disconnected'))
})
server.listen(port, () => console.log('Fake HelpDesk on ws://localhost:' + port + '/ws/toolbox' +
  (refuse ? ' (refusing tokens)' : '') + (noAck ? ' (no acks)' : '')))
