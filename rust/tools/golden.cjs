// Golden fixtures for the Rust port: runs today's JS (audio-worklet.js, speakers.cjs) on
// deterministic signals and writes what it produced. The Rust tests rebuild the same signals and
// must match. Run from the repository root: node rust/tools/golden.cjs
'use strict'
const fs = require('node:fs')
const path = require('node:path')
const vm = require('node:vm')

const root = path.join(__dirname, '..', '..')
const app = path.join(root, 'desktop', 'app')
const out = (crate, name, value) => {
  const file = path.join(__dirname, '..', 'crates', crate, 'tests', 'fixtures', name)
  fs.mkdirSync(path.dirname(file), { recursive: true })
  fs.writeFileSync(file, JSON.stringify(value) + '\n')
  console.log('wrote', path.relative(root, file))
}

// Same generator as tests/common in the Rust crates: a 32-bit LCG mapped to [-0.5, 0.5).
function lcg(seed) {
  let state = seed >>> 0
  return () => {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0
    return (state >>> 8) / 16777216 - 0.5
  }
}
// Segments of [kind, samples]: speech is a 0.2 square wave with a 40-sample period, hiss is quiet
// noise below the speech threshold, silence is zero.
function signal(segments, seed) {
  const noise = lcg(seed)
  const total = segments.reduce((n, [, length]) => n + length, 0)
  const samples = new Float32Array(total)
  let i = 0
  for (const [kind, length] of segments) {
    for (let k = 0; k < length; k++, i++) {
      samples[i] = kind === 'speech' ? (Math.floor(i / 20) % 2 ? -0.2 : 0.2) : kind === 'hiss' ? noise() * 0.008 : 0
    }
  }
  return samples
}

// ---- Phrase chunking (audio-worklet.js) ----
const context = { Float32Array }
vm.createContext(context)
vm.runInContext(fs.readFileSync(path.join(app, 'audio-worklet.js'), 'utf8') +
  '\nthis.PhraseBuffer = PhraseBuffer; this.audioPhrases = audioPhrases', context)
const summary = packet => ({ draft: packet.draft, start: packet.start, length: packet.samples[0].length,
  sums: packet.samples.map(s => s.reduce((a, v) => a + v, 0)) })

const a = [['speech', 19200], ['silence', 4800], ['speech', 32000], ['hiss', 12800], ['speech', 152000],
  ['silence', 16000], ['speech', 6400], ['silence', 16000]]
const one = signal(a, 7)
const single = [...context.audioPhrases(one)].map(summary)

// Two inputs with drafts. The second input is missing for a stretch, as a quiet disconnected channel.
const bSegments = [['silence', 40000], ['speech', 60000], ['hiss', 20000], ['speech', 40000], ['silence', 99200]]
const b = signal(bSegments, 11)
const missing = [60000, 90000]
const packets = []
const buffer = new context.PhraseBuffer({ numberOfInputs: 2, processorOptions: { drafts: true } },
  { postMessage(packet) { if (packet) packets.push(summary(packet)) } }, 16000)
const quantum = [new Float32Array(128)]
for (let offset = 0; offset + 128 <= one.length; offset += 128) {
  const gone = offset >= missing[0] && offset < missing[1]
  buffer.process([[one.subarray(offset, offset + 128)], gone ? [] : [b.subarray(offset, offset + 128)]], [quantum])
}
buffer.send(false)
out('audio', 'chunker.json', { a, b: bSegments, missing, single, double: packets })

// ---- Speaker features and voice grouping (speakers.cjs) ----
const { features, tracker } = require(path.join(app, 'speakers.cjs'))
const noise = lcg(3)
const voice = new Float32Array(8000)
for (let i = 0; i < voice.length; i++) voice[i] = (Math.floor(i / 23) % 2 ? -0.1 : 0.1) + noise() * 0.1
out('speakers', 'fbank.json', { length: voice.length, seed: 3, features: Array.from(features(voice)) })

// Voices as 16-dimension unit vectors near a few centres, on both sides, short and long.
const pick = lcg(5)
const centres = Array.from({ length: 4 }, () => Array.from({ length: 16 }, pick))
const calls = []
const assign = tracker()
for (let n = 0; n < 60; n++) {
  const side = pick() < 0 ? 'Me' : 'Them'
  const seconds = Math.round((pick() + 0.5) * 60) / 10
  const empty = pick() < -0.4
  const centre = centres[Math.floor((pick() + 0.5) * 4) % 4]
  let vector = empty ? [] : centre.map(v => v + pick() * 0.3)
  const length = Math.hypot(...vector)
  if (length) vector = vector.map(v => v / length)
  calls.push({ side, seconds, vector, id: assign(side, vector, seconds) })
}
out('speakers', 'tracker.json', calls)
