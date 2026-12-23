'use strict'
// The practice recordings pan the agent left and the caller right. Split by silence or a change
// of louder channel, and give Whisper only what has played: a channel from one sample to another.
class PracticeStream {
  constructor(buffer, emit) {
    this.left = buffer.getChannelData(0)
    this.right = buffer.getChannelData(1)
    this.rate = buffer.sampleRate
    this.emit = emit
    this.offset = this.start = this.last = 0
    this.leftEnergy = this.rightEnergy = 0
    this.talking = false
  }
  advance(seconds) {
    const end = Math.min(this.left.length, Math.floor(seconds * this.rate))
    while (this.offset < end) {
      const from = this.offset
      this.offset = Math.min(from + 128, end)
      let l = 0, r = 0
      for (let i = from; i < this.offset; i++) {
        l += this.left[i] ** 2
        r += this.right[i] ** 2
      }
      if (Math.max(l,r) > 0.000025 * (this.offset - from)) {
        // In natural-pace calls a short pause followed by the other channel is a new turn.
        if (this.talking && from - this.last >= this.rate * .25 && (r > l) !== (this.rightEnergy > this.leftEnergy))
          this.flush(from)
        if (!this.talking) this.start = Math.max(0, from - Math.round(this.rate * .16))
        this.talking = true
        this.last = this.offset
        this.leftEnergy += l
        this.rightEnergy += r
      }
      if (this.talking && (this.offset - this.last >= this.rate * 1.25 || this.offset - this.start >= this.rate * 12))
        this.flush()
    }
  }
  // The phrase being spoken, as far as it has played.
  current(limit = this.offset) {
    if (!this.talking) return
    const caller = this.rightEnergy > this.leftEnergy
    const to = Math.min(limit, this.last + Math.round(.32 * this.rate))
    return { speaker:caller ? 'Customer' : 'Wattn support', channel:caller ? 1 : 0, from:this.start, to }
  }
  flush(limit = this.offset) {
    const turn = this.current(limit)
    this.talking = false
    this.leftEnergy = this.rightEnergy = 0
    if (turn && turn.to - turn.from >= .3 * this.rate) this.emit(turn)
  }
}
if (typeof module !== 'undefined') module.exports = { PracticeStream }
