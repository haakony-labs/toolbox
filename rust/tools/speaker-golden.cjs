// Voice vectors and labels from onnxruntime-node for phrases of a practice call, for
// rust/crates/speakers/tests/model.rs. Needs desktop/node_modules (npm ci in desktop/).
// node rust/tools/speaker-golden.cjs <campplus.onnx> <out.json>
'use strict'
const fs = require('node:fs')
const path = require('node:path')

const root = path.join(__dirname, '..', '..')
const { features, recognizer, runtime } = require(path.join(root, 'desktop', 'app', 'speakers.cjs'))
const [model, out] = process.argv.slice(2)
if (!model || !out) throw Error('usage: speaker-golden.cjs <campplus.onnx> <out.json>')

const file = 'desktop/app/samples/wattn/audio/01-regning.wav'
// Agent on the left channel, caller on the right; one phrase is under 0.8 s and one under 2.1 s.
const phrases = [
  ['agent greeting', 0, 'Me', 0.5, 4.0], ['caller complaint', 1, 'Them', 6.2, 6.4],
  ['agent answer', 0, 'Me', 14.3, 4.5], ['caller question', 1, 'Them', 20.5, 4.0],
  ['agent short', 0, 'Me', 26.2, 0.6], ['caller medium', 1, 'Them', 35.8, 1.6],
  ['agent explains', 0, 'Me', 39.8, 4.4], ['caller again', 1, 'Them', 45.9, 4.8]
]

function channel(which, start, seconds) {
  const bytes = fs.readFileSync(path.join(root, file))
  const data = bytes.indexOf('data') + 8
  const first = Math.floor(start * 16000), count = Math.floor(seconds * 16000)
  const samples = new Float32Array(count)
  for (let i = 0; i < count; i++) samples[i] = bytes.readInt16LE(data + (first + i) * 4 + which * 2) / 32768
  return samples
}

;(async () => {
  const ort = runtime()
  const session = await ort.InferenceSession.create(fs.readFileSync(model), {
    graphOptimizationLevel: 'disabled', intraOpNumThreads: 2, interOpNumThreads: 1
  })
  const labelled = await recognizer(model)
  const result = []
  for (const [name, which, side, start, seconds] of phrases) {
    const samples = channel(which, start, seconds)
    let vector = []
    if (samples.length >= 0.8 * 16000) {
      let audio = samples
      if (audio.length < 33600) {
        audio = new Float32Array(33600)
        for (let i = 0; i < audio.length; i++) audio[i] = samples[i % samples.length]
      }
      const data = features(audio)
      const { embs } = await session.run({ feats: new ort.Tensor('float32', data, [1, data.length / 80, 80]) })
      const length = Math.hypot(...embs.data)
      vector = Array.from(embs.data, v => v / length)
    }
    const label = await labelled.identify(side, samples)
    result.push({ name, file, channel: which, side, start, seconds, vector, label })
  }
  fs.writeFileSync(out, JSON.stringify({ ort: require(path.join(root, 'desktop/node_modules/onnxruntime-node/package.json')).version, phrases: result }) + '\n')
  console.log('wrote', out, result.map(p => p.name + ': ' + p.label).join(', '))
})().catch(error => { console.error(error); process.exit(1) })
