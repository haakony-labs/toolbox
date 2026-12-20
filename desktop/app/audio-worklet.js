// One clock for both inputs. A quiet/disconnected channel must not stall the other.
class PhraseBuffer {
  constructor(options, port, rate) {
    this.port = port
    this.rate = rate
    this.drafts = options.processorOptions.drafts
    this.buffers = Array.from({ length: options.numberOfInputs }, () => new Float32Array(8 * this.rate))
    this.used = this.silence = this.elapsed = 0
    this.nextDraft = this.rate
    this.port.onmessage = () => {
      this.stopped = true
      this.send(false)
      this.port.postMessage(null)
    }
  }
  send(draft) {
    if (this.used > this.silence) {
      const samples = this.buffers.map(b => b.slice(0, this.used))
      this.port.postMessage({ draft, samples, start: this.elapsed - this.used }, samples.map(a => a.buffer))
    }
    // A live draft every second of speech; the renderer skips one while the previous is still running.
    if (draft) this.nextDraft += this.rate
    else {
      this.used = this.silence = 0
      this.nextDraft = this.rate
    }
  }
  process(inputs, outputs) {
    if (this.stopped) return false
    const count = outputs[0][0].length
    let talking = false
    for (let i = 0; i < this.buffers.length; i++) {
      const channel = inputs[i][0]
      if (channel) {
        this.buffers[i].set(channel, this.used)
        let power = 0
        for (const v of channel) power += v * v
        if (power / count > 0.000025) talking = true
      } else this.buffers[i].fill(0, this.used, this.used + count)
    }
    this.used += count
    this.elapsed += count
    this.silence = talking ? 0 : this.silence + count
    // Finalize a phrase at a pause or after eight seconds of continuous speech.
    if (this.used >= 8 * this.rate || this.silence >= 0.55 * this.rate) this.send(false)
    else if (this.drafts && this.used >= this.nextDraft) this.send(true)
    return true
  }
}
// Also loaded by the renderer for offline playback tests. Use the same silence and length limits.
if (typeof registerProcessor === 'function') {
  registerProcessor('chunks', class extends AudioWorkletProcessor {
    constructor(options) {
      super()
      this.chunks = new PhraseBuffer(options, this.port, sampleRate)
    }
    process(inputs, outputs) { return this.chunks.process(inputs, outputs) }
  })
}

function *audioPhrases(samples) {
  let ready
  const chunks = new PhraseBuffer({ numberOfInputs: 1, processorOptions: {} },
    { postMessage(packet) { if (packet) ready = packet } }, 16000)
  for (let offset = 0; offset < samples.length; offset += 128) {
    const block = [samples.subarray(offset, offset + 128)]
    chunks.process([block], [block])
    if (ready) { yield ready; ready = null }
  }
  chunks.send(false)
  if (ready) yield ready
}
