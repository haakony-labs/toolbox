const { cli } = require('./models.cjs')
const { availableParallelism } = require('node:os')
const defaultThreads = Math.min(12, Math.ceil(availableParallelism() / 2))
const fs = require('node:fs')
const path = require('node:path')
const { execFile } = require('node:child_process')
const { promisify } = require('node:util')
const run = promisify(execFile)
const { stamp } = require('./core.cjs')

function wav(samples) {
  const bytes = Buffer.alloc(44 + samples.length * 2)
  bytes.write('RIFF')
  bytes.writeUInt32LE(bytes.length - 8, 4)
  bytes.write('WAVEfmt ', 8)
  bytes.writeUInt32LE(16, 16)
  bytes.writeUInt16LE(1, 20)
  bytes.writeUInt16LE(1, 22)
  bytes.writeUInt32LE(16000, 24)
  bytes.writeUInt32LE(32000, 28)
  bytes.writeUInt16LE(2, 32)
  bytes.writeUInt16LE(16, 34)
  bytes.write('data', 36)
  bytes.writeUInt32LE(bytes.length - 44, 40)
  for (let i = 0; i < samples.length; i++)
    bytes.writeInt16LE(Math.round(Math.max(-1, Math.min(1, samples[i])) * 32767), 44 + i * 2)
  return bytes
}

async function transcribe(model, language, samples, signal, threads = defaultThreads, prompt = '') {
  if (!model || !fs.existsSync(model)) throw Error('Download or choose a Whisper model in Settings first.')
  if (!samples) {
    await run(cli, ['--help'], { timeout: 10000 }).catch(() => {
      throw Error('Install whisper.cpp and make whisper-cli available on PATH.')
    })
    return
  }
  if (!(samples instanceof Float32Array) || samples.length > 16000 * 30) throw Error('Invalid audio chunk.')
  // The unused output prefix prevents newer whisper-cli versions treating stdin as an output file.
  const job = run(cli, ['-m', model, '-l', language, '-t', String(threads), '-ng', '-np', '-nt', '-of', '/dev/null',
    ...(prompt ? ['--prompt', prompt] : []), '-f', '-'],
    { timeout: 120000, signal })
  job.child.stdin.on('error', () => {}) // Early termination is reported by execFile.
  job.child.stdin.end(wav(samples))
  return (await job).stdout.trim()
}

// All file names used by the renderer come from this library. Never open arbitrary paths.
function library(root, paths = {}) {
  const folders = Object.fromEntries(['Screenshot','Recording','Transcript'].map(key => [key,paths[key] || root]))
  const directory = kind => Object.hasOwn(folders,kind) ? folders[kind] : root
  let recording, transcript, audio
  function resolve(name) {
    if (!/^(Screenshot|Transcript|Recording) [0-9 .-]+\.(png|txt|webm|gif|mp4|weba)$/.test(name))
      throw Error('Invalid library item.')
    const file = path.join(directory(name.split(' ')[0]), name)
    if (fs.existsSync(file) && !fs.lstatSync(file).isFile()) throw Error('Expected a regular file.')
    return file
  }
  function save(kind, ext, bytes) {
    fs.mkdirSync(directory(kind), { recursive: true, mode: 0o700 })
    const name = kind + ' ' + stamp() + '.' + ext
    fs.writeFileSync(resolve(name), bytes, { flag: 'wx', mode: 0o600 })
    return name
  }
  return {
    resolve, directory,
    list() {
      return [...new Set(Object.values(folders))].flatMap(dir => {
        let entries
        try { entries = fs.readdirSync(dir, { withFileTypes: true }) }
        catch { return [] } // A removable library folder may have gone offline.
        return entries.filter(e => e.isFile() && directory(e.name.split(' ')[0]) === dir)
      }).flatMap(entry => {
        try {
          const file = resolve(entry.name)
          if (recording?.name === entry.name || transcript === entry.name || audio === entry.name) return []
          const stat = fs.statSync(file)
          return [{ name: entry.name, size: stat.size, modified: stat.mtimeMs }]
        } catch { return [] }
      }).sort((a, b) => b.modified - a.modified)
    },
    saveImage: bytes => save('Screenshot', 'png', bytes),
    saveText: text => save('Transcript', 'txt', text),
    async text(name) {
      if (!name.endsWith('.txt')) throw Error('Select a transcript.')
      return fs.promises.readFile(resolve(name), 'utf8')
    },
    startTranscript(header) {
      transcript = save('Transcript', 'txt', header)
      return transcript
    },
    addLine(text) {
      if (!transcript) throw Error('Start a transcript first.')
      fs.appendFileSync(resolve(transcript), text, {mode:0o600})
    },
    replaceTranscript(text) {
      if (!transcript) throw Error('Start a transcript first.')
      const dest = resolve(transcript)
      fs.writeFileSync(dest + '.tmp', text, { flag: 'wx', mode: 0o600 })
      fs.renameSync(dest + '.tmp', dest)
    },
    beginAudio() {
      if (!transcript || audio) throw Error('Start a transcript first.')
      const name = transcript.replace(/\.txt$/, '.weba')
      fs.writeFileSync(resolve(name), '', {flag:'wx', mode:0o600})
      audio = name
    },
    appendAudio(bytes) {
      if (!audio) throw Error('Audio recording has ended.')
      fs.appendFileSync(resolve(audio), bytes, {mode:0o600})
    },
    finishTranscript() { transcript = audio = null },
    active(name) { return recording?.name === name || transcript === name || audio === name },
    begin() {
      if (recording) throw Error('Already recording.')
      const name = save('Recording', 'webm', '')
      recording = { name, fd: fs.openSync(resolve(name), 'a') }
    },
    append(bytes) {
      if (!recording) throw Error('Recording has ended.')
      fs.writeFileSync(recording.fd, bytes)
    },
    end() {
      if (!recording) return
      const { name, fd } = recording
      recording = null
      fs.closeSync(fd)
      if (fs.statSync(resolve(name)).size === 0) {
        fs.unlinkSync(resolve(name))
        throw Error('No video was recorded.')
      }
      return name
    },
    async convert(name, format) {
      if (!name.endsWith('.webm') || !['gif', 'mp4'].includes(format)) throw Error('Invalid conversion.')
      const dest = resolve('Recording ' + stamp() + '.' + format)
      const temporary = await fs.promises.mkdtemp(path.join(directory('Recording'), '.export-'))
      const output = path.join(temporary, 'video.' + format)
      try {
        let args = ['-t', '60', '-vf', "fps=10,scale='min(800,iw)':-1:flags=lanczos"]
        if (format === 'mp4') {
          const { stdout } = await run('ffmpeg', ['-hide_banner', '-encoders'])
          // Fedora's ffmpeg-free commonly ships OpenH264 instead of x264.
          const codec = stdout.includes('libx264 ') ? 'libx264' : 'libopenh264'
          args = ['-vf', 'pad=ceil(iw/2)*2:ceil(ih/2)*2', '-c:v', codec, '-pix_fmt', 'yuv420p', '-c:a', 'aac']
        }
        await run('ffmpeg', ['-nostdin', '-n', '-v', 'error', '-i', resolve(name), ...args, output])
        await fs.promises.chmod(output, 0o600)
        await fs.promises.link(output, dest)
        return path.basename(dest)
      } catch (err) {
        if (err.code === 'ENOENT') throw Error('Install FFmpeg to export GIF or MP4.')
        throw Error(err.stderr || err.message)
      } finally {
        await fs.promises.rm(temporary, { recursive: true, force: true })
      }
    }
  }
}

module.exports = { defaultThreads, wav, transcribe, library }
