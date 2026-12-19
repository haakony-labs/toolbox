// WeSpeaker CAM++ expects Kaldi 80-bin log mel features with utterance mean normalization.
// Same 16 kHz input, Povey window and thresholds as Fbank.cs and SpeakerTracker.cs.
const path = require('node:path')
const { createHash } = require('node:crypto')
const fs = require('node:fs/promises')
const { speaker } = require('./models.cjs')

const window = Float32Array.from({ length: 400 }, (_, i) => (0.5 - 0.5 * Math.cos(2 * Math.PI * i / 399)) ** 0.85)
const mel = hz => 1127 * Math.log(1 + hz / 700)
const step = (mel(8000) - mel(20)) / 81
const filters = Array.from({ length: 80 }, (_, index) => {
  const center = mel(20) + (index + 1) * step
  const weights = []
  for (let k = 0; k < 256; k++) {
    const w = 1 - Math.abs(mel(k * 16000 / 512) - center) / step
    if (w > 0) weights.push([k, w])
  }
  return weights
})

function fft(re, im) {
  for (let i = 1, j = 0; i < 512; i++) {
    let bit = 256
    while (j & bit) { j ^= bit; bit >>= 1 }
    j ^= bit
    if (i < j) [re[i], re[j]] = [re[j], re[i]]
  }
  for (let length = 2; length <= 512; length *= 2) {
    const wr = Math.cos(-2 * Math.PI / length), wi = Math.sin(-2 * Math.PI / length)
    for (let i = 0; i < 512; i += length) {
      let cr = 1, ci = 0
      for (let a = i; a < i + length / 2; a++) {
        const b = a + length / 2
        const tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr
        re[b] = re[a] - tr
        im[b] = im[a] - ti
        re[a] += tr
        im[a] += ti
        const next = cr * wr - ci * wi
        ci = cr * wi + ci * wr
        cr = next
      }
    }
  }
}

function features(samples) {
  const frames = Math.max(0, 1 + Math.floor((samples.length - 400) / 160))
  const output = new Float32Array(frames * 80)
  const re = new Float64Array(512), im = new Float64Array(512)
  const sum = new Float64Array(80)
  for (let f = 0; f < frames; f++) {
    const start = 160 * f
    let mean = 0
    for (let i = 0; i < 400; i++) mean += samples[start + i] / 400
    let last = samples[start] - mean
    for (let i = 0; i < 400; i++) {
      const next = samples[start + i] - mean
      re[i] = (next - 0.97 * last) * 32768 * window[i]
      last = next
    }
    re.fill(0, 400)
    im.fill(0)
    fft(re, im)
    for (let k = 0; k < 256; k++) re[k] = re[k] ** 2 + im[k] ** 2
    for (let m = 0; m < 80; m++) {
      let energy = 0
      for (const [k, weight] of filters[m]) energy += weight * re[k]
      output[f * 80 + m] = Math.log(Math.max(energy, 2 ** -23))
      sum[m] += output[f * 80 + m]
    }
  }
  for (let i = 0; i < output.length; i++) output[i] -= sum[i % 80] / frames
  return output
}

function tracker() {
  const sides = new Map()
  let next = 1
  return (side, vector, seconds) => {
    if (!sides.has(side)) sides.set(side, { voices: [] })
    const group = sides.get(side)
    const voices = group.voices
    if (!vector.length && group.last) return group.last
    let best, score = -Infinity
    for (const voice of voices) {
      if (!voice.sum.length) continue
      const dot = voice.sum.reduce((n, value, i) => n + value * vector[i], 0)
      const similarity = dot / Math.hypot(...voice.sum)
      if (similarity > score) { best = voice; score = similarity }
    }
    if (score < (seconds < 2 ? 0.3 : 0.5) && voices.length < 8) {
      best = voices.find(v => !v.sum.length)
      if (!best && group.last && seconds < 2) return group.last
    }
    if (!best) {
      best = { id: side === 'Me' && !voices.length ? 'Me' : 'Person ' + next++, sum: [] }
      voices.push(best)
    }
    if (!best.sum.length) best.sum = new Float64Array(vector.length)
    for (let i = 0; i < vector.length; i++) best.sum[i] += vector[i] * Math.min(seconds, 10)
    group.last = best.id
    return best.id
  }
}

function runtime() {
  return process.resourcesPath && require('electron').app.isPackaged
    ? require(path.join(process.resourcesPath, 'voices-' + process.platform + '-' + process.arch, 'node_modules/onnxruntime-node'))
    : require('onnxruntime-node')
}

async function recognizer(file) {
  const bytes = await fs.readFile(file)
  if (createHash('sha256').update(bytes).digest('hex') !== speaker.sha)
    throw Error('Damaged speaker model. Remove it and download again.')
  const ort = runtime()
  // ORT 1.21 CPU graph fusions collapse different CAM++ voices into similar vectors.
  const session = await ort.InferenceSession.create(bytes, {
    graphOptimizationLevel: 'disabled', intraOpNumThreads: 2, interOpNumThreads: 1
  })
  const assign = tracker()
  return {
    close: () => session.release(),
    async identify(side, samples) {
      if (!['Me', 'Them'].includes(side) || !(samples instanceof Float32Array) || samples.length > 480000)
        throw Error('Invalid speaker sample.')
      const seconds = samples.length / 16000
      if (seconds < 0.8) return assign(side, [], seconds)
      // Short utterances need at least 2.1 seconds of frames for this model.
      if (samples.length < 33600) {
        const tiled = new Float32Array(33600)
        for (let i = 0; i < tiled.length; i++) tiled[i] = samples[i % samples.length]
        samples = tiled
      }
      const data = features(samples)
      const { embs } = await session.run({ feats: new ort.Tensor('float32', data, [1, data.length / 80, 80]) })
      const length = Math.hypot(...embs.data)
      return assign(side, length ? embs.data.map(v => v / length) : [], seconds)
    }
  }
}
module.exports = { features, tracker, recognizer, runtime }
