const fs = require('node:fs')
const path = require('node:path')
const { createHash } = require('node:crypto')
const { pipeline } = require('node:stream/promises')
const { execFile } = require('node:child_process')
const { promisify } = require('node:util')

const revision = '5359861c739e955e79d9a303bcbc70fb988958b1'
const speaker = {
  file: 'campplus.onnx', size: 29292449, sha: '1068e4ac3a76bb9c769e6816ef30bf89363f6e966f1d938210cb8ed4038f8e93',
  url: 'https://huggingface.co/Wespeaker/wespeaker-voxceleb-campplus-LM/resolve/c5e01c6fcffcce160861e7e79782828320192b5c/voxceleb_CAM%2B%2B_LM.onnx'
}
const models = new Map([
  ['large-v3-q5_0', [1081140203, 'd75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1']],
  ['tiny', [77691713, 'be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21']],
  ['base', [147951465, '60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe']],
  ['small', [487601967, '1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b']],
  ['large-v3-turbo-q5_0', [574041195, '394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2']]
])

const runtime = process.resourcesPath && require('electron').app.isPackaged ? process.resourcesPath : path.join(__dirname, '..', 'dist')
const bundled = path.join(runtime, 'speech-' + process.platform + '-' + process.arch, 'whisper-cli')
const cli = fs.existsSync(bundled) ? bundled : 'whisper-cli'

async function installed(command, args) {
  try {
    await promisify(execFile)(command, args, { timeout: 6000 })
    return true
  } catch { return false }
}

async function download(folder, id, progress, signal) {
  const extra = id === 'speaker' ? speaker : null
  if (!extra && !models.has(id)) throw Error('Unknown Whisper model.')
  const [size, expected] = extra ? [extra.size, extra.sha] : models.get(id)
  const name = extra ? extra.file : 'ggml-' + id + '.bin'
  await fs.promises.mkdir(folder, { recursive: true, mode: 0o700 })
  const dest = path.join(folder, name)
  const temp = dest + '.part'
  const hash = createHash('sha256')
  let received = 0, last = -1
  try {
    const cached = fs.existsSync(dest)
    let input
    if (cached) input = fs.createReadStream(dest)
    else {
      const response = await fetch(extra ? extra.url : 'https://huggingface.co/ggerganov/whisper.cpp/resolve/' + revision + '/' + name, { signal })
      if (!response.ok) throw Error('Model download failed (HTTP ' + response.status + ').')
      input = response.body
    }
    async function* verified() {
      for await (const bytes of input) {
        signal.throwIfAborted()
        received += bytes.length
        if (received > size) throw Error('Model exceeds the expected size.')
        hash.update(bytes)
        const percent = Math.floor(received * 100 / size)
        if (last !== percent) progress(last = percent)
        yield bytes
      }
      if (received !== size || hash.digest('hex') !== expected)
        throw Error('Model verification failed. Remove the damaged model and retry.')
    }
    if (cached) {
      for await (const _ of verified()) { /* Check cached models before reuse. */ }
    } else {
      await pipeline(verified(), fs.createWriteStream(temp, { mode: 0o600 }), { signal })
      await fs.promises.rename(temp, dest)
    }
    return dest
  } finally {
    await fs.promises.rm(temp, { force: true })
  }
}
module.exports = { speaker, models, download, installed, cli, speechDir: path.dirname(bundled) }
