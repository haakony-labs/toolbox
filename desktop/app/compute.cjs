const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const { execFile, spawn } = require('node:child_process')
const { promisify } = require('node:util')
const { createInterface } = require('node:readline')
const { speechDir } = require('./models.cjs')
const { defaultThreads, transcribe } = require('./media.cjs')

const apple = process.platform === 'darwin'
const maxThreads = os.availableParallelism()
const cpu = { id: 'cpu', kind: 'cpu', name: 'CPU', description: os.cpus()[0]?.model || 'Processor' }
const gpu = path.join(speechDir, 'whisper-gpu')
const npu = path.join(speechDir, 'whisper-npu')

function preferences(s) {
  const threads = Number(s.cpuThreads)
  return {
    cpuThreads: Number.isInteger(threads) && threads > 0 ? Math.min(threads, maxThreads) : 0,
    computeDevice: typeof s.computeDevice === 'string' && /^(auto|cpu|(?:gpu|npu):[^\x00-\x1f]{1,256})$/.test(s.computeDevice)
      ? s.computeDevice : 'auto'
  }
}

function parseDevices(output, backend) {
  const devices = []
  for (const line of output.split('\n')) {
    const [kind, key, name, memory] = line.split('\t')
    if (!['gpu','integrated','npu'].includes(kind) || !name || !key) continue
    const id = (kind === 'npu' ? 'npu:' : 'gpu:') + key
    if (!devices.some(d => d.id === id)) devices.push({ id, kind, key, name, backend, bytes: Number(memory) || 0 })
  }
  return devices
}

async function probe(file, backend) {
  if (!fs.existsSync(file)) return { devices: [], issue: backend + ' is not included in this build.' }
  try {
    const { stdout } = await promisify(execFile)(file, ['--list'], { timeout: 15000, killSignal: 'SIGKILL' })
    const devices = parseDevices(stdout, backend)
    // Mesa can report a Ryzen processor name instead of the integrated GPU.
    for (const device of devices) {
      if (device.kind !== 'integrated' || !device.name.includes('RADV') || !/^[a-f0-9:.]+$/i.test(device.key)) continue
      try {
        const pci = await promisify(execFile)('lspci', ['-mm','-s', device.key], { timeout: 1500 })
        const card = pci.stdout.split('"')[5]?.match(/\[(Radeon [^\]]+)\]/)
        if (card) device.name = 'AMD ' + card[1]
      } catch {} // Device names from the driver also work without pciutils.
    }
    return { devices }
  } catch {
    return { devices: [], issue: 'Could not start ' + backend + '. Check the driver and try again.' }
  }
}

async function discover() {
  const backend = apple ? 'Metal' : 'Vulkan'
  const [graphics, neural] = await Promise.all([probe(gpu, backend), apple ? null : probe(npu, 'OpenVINO')])
  const gpus = graphics.devices
  const neuralDevices = apple ? (process.arch === 'arm64' && !graphics.issue ?
    [{ id: 'npu:coreml', key: 'coreml', kind: 'npu', name: 'Core ML', backend: 'Core ML' }] : []) : neural.devices
  return {
    devices: [...gpus, ...neuralDevices, cpu],
    gpuIssue: graphics.issue || (!gpus.length ? 'No ' + backend + ' GPU detected.' : ''),
    npuIssue: apple ? (process.arch === 'arm64' ? graphics.issue : 'Core ML acceleration requires Apple silicon.') :
      neural.issue || 'OpenVINO found no Intel NPU. Check the NPU driver and device permissions.'
  }
}

function sidecar(file, directory = false) {
  try {
    const stat = fs.statSync(file)
    return directory ? stat.isDirectory() : stat.isFile()
  } catch { return false }
}

function encoderFor(device, model) {
  if (!model) return { issue: 'Choose a Whisper model to check for a matching encoder.' }
  const stem = model.replace(/\.[^.\/]+$/, ''), base = stem.replace(/-q\d_\d$/, '')
  if (device.key === 'coreml') {
    const dir = base + '-encoder.mlmodelc'
    if (sidecar(dir, true)) return { encoder: dir }
    return { issue: 'Place ' + path.basename(dir) + ' beside your Whisper model.' }
  }
  for (const root of [stem, base]) {
    const file = root + '-encoder-openvino'
    if (['.xml','.bin'].every(ext => sidecar(file + ext))) return { encoder: file + '.xml' }
  }
  return { issue: 'Place ' + path.basename(base) + '-encoder-openvino.xml and its .bin beside your Whisper model.' }
}

function describe(settings, inventory) {
  const { computeDevice, cpuThreads } = preferences(settings)
  const devices = inventory.devices.map(device => device.kind === 'npu'
    ? { ...device, ...encoderFor(device, settings.model) } : device)
  const automatic = devices.find(d => d.kind === 'gpu') || devices.find(d => d.kind === 'integrated') || cpu
  const selected = computeDevice === 'auto' ? automatic : devices.find(d => d.id === computeDevice)
  const fallback = !selected || !!selected.issue
  const neural = devices.filter(d => d.kind === 'npu')
  return {
    devices, automatic, current: fallback ? cpu : selected, fallback,
    threads: cpuThreads || defaultThreads, defaultThreads, maxThreads,
    gpuIssue: inventory.gpuIssue,
    npuInfo: !neural.length ? inventory.npuIssue : neural[0].issue ||
      (neural[0].key === 'coreml' ? 'Core ML chooses between the Neural Engine, GPU and CPU.' : 'OpenVINO runs the encoder on the NPU. The CPU decodes text.')
  }
}

// Only one request is in flight per model. A cancelled draft is drained before
// the next phrase is written so its response can never become a final line.
function worker(device, model, language, threads, cache, testing) {
  const openvino = device.backend === 'OpenVINO'
  const args = [model, language, String(threads), device.key]
  if (openvino) {
    fs.mkdirSync(cache, { recursive: true, mode: 0o700 })
    args.push(device.encoder, cache)
  }
  const child = spawn(openvino ? npu : gpu, args, { stdio: ['pipe','pipe','ignore'] })
  let pending, stopped
  function stop() {
    stopped = Error(device.backend + ' could not process audio on ' + device.name + '. Check the driver and model.')
    pending?.reject(stopped)
    if (child.exitCode === null && !child.killed) child.kill('SIGKILL')
  }
  child.once('error', stop)
  child.once('close', stop)
  child.stdin.on('error', stop)
  createInterface({ input: child.stdout }).on('line', line => {
    // whisper.cpp reports OpenVINO inference exceptions on stdout.
    if (openvino && line.startsWith('in openvino ')) return stop()
    if (pending && line.startsWith(pending.prefix)) pending.resolve(line.slice(pending.prefix.length).trim())
  })
  function receive(prefix) {
    if (stopped) return Promise.reject(stopped)
    // First-time NPU compilation can be much slower than recognition.
    const timer = setTimeout(stop, prefix === 'READY' && openvino && testing ? 3600000 : 120000)
    return new Promise((resolve, reject) => { pending = { prefix, resolve, reject } })
      .finally(() => { clearTimeout(timer); pending = null })
  }
  const ready = receive('READY')
  let queue = ready
  return {
    ready, stop,
    // Glossary text for Whisper's initial prompt, applied from the next phrase on.
    prompt(text) {
      const bytes = Buffer.from(text, 'utf8')
      const header = Buffer.alloc(8)
      header.writeUInt32LE(0xFFFFFFFF)
      header.writeUInt32LE(bytes.length, 4)
      queue = queue.then(() => { if (!stopped) child.stdin.write(Buffer.concat([header, bytes])) }).catch(() => {})
    },
    run(samples, signal) {
      const job = queue.then(async () => {
        if (signal?.aborted) return ''
        if (stopped) throw stopped
        const length = Buffer.alloc(4)
        length.writeUInt32LE(samples.length)
        const reply = receive('TEXT\t')
        child.stdin.write(length)
        child.stdin.write(Buffer.from(samples.buffer, samples.byteOffset, samples.byteLength))
        const text = await reply
        return signal?.aborted ? '' : text
      })
      queue = job.catch(() => {})
      return job
    }
  }
}

function session(settings, inventory, cache, warn) {
  const lifetime = new AbortController()
  const workers = new Map()
  let stopped = false
  const failed = new Set()
  const language = settings.language
  let prompt = ''
  return {
    get stopped() { return stopped },
    setPrompt(text) {
      prompt = String(text || '').slice(0, 1000)
      for (const processor of workers.values()) processor.prompt(prompt)
    },
    async run(model, samples, signal) {
      if (stopped) throw Error('Transcription finished.')
      if (!model || !fs.existsSync(model)) throw Error('Download or choose a Whisper model in Settings first.')
      if (samples != null && (!(samples instanceof Float32Array) || !samples.length || samples.length > 480000))
        throw Error('Invalid audio chunk.')
      const { current, threads, fallback } = describe({ ...settings, model }, inventory)
      if (!failed.has(model) && (current.kind !== 'cpu' || fallback)) {
        try {
          if (fallback) throw Error('Selected processor unavailable for ' + path.basename(model) + '.')
          if (!workers.has(model)) {
            workers.set(model, worker(current, model, language, threads, cache, !warn))
            if (prompt) workers.get(model).prompt(prompt)
          }
          const processor = workers.get(model)
          await processor.ready
          return samples ? await processor.run(samples, signal) : undefined
        } catch (error) {
          workers.get(model)?.stop()
          if (stopped || !warn) throw error
          failed.add(model)
          warn(error.message + ' Using CPU for this model.', model)
        }
      }
      return transcribe(model, language, samples, signal || lifetime.signal, threads, prompt)
    },
    stop() {
      stopped = true
      lifetime.abort()
      for (const processor of workers.values()) processor.stop()
      workers.clear()
    }
  }
}

// Use only the bundled 16 kHz stereo practice recording, never the microphone.
async function benchmark(processor, model, file) {
  const wav = await fs.promises.readFile(file)
  const offset = wav.indexOf('data') + 8
  const samples = new Float32Array(8 * 16000)
  for (let i = 0; i < samples.length; ++i) {
    const pos = offset + 4 * i
    samples[i] = (wav.readInt16LE(pos) + wav.readInt16LE(pos + 2)) / 65536
  }
  const start = performance.now()
  const text = await processor.run(model, samples)
  if (!text.trim()) throw Error('No words recognized in the test sample.')
  return { seconds: (performance.now() - start) / 1000, text }
}

module.exports = { preferences, parseDevices, discover, encoderFor, describe, session, benchmark }
