const test = require('node:test')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const vm = require('node:vm')
const {PracticeStream} = require('../app/practice-stream.js')
const audio = path.join(__dirname,'../app/samples/wattn/audio')

test('five stereo calls, spaced and natural pace, have alternating roles and no transcript sidecars', () => {
  const files = fs.readdirSync(audio)
  assert.equal(files.length,10)
  for (const file of files) {
    assert.match(file,/\.wav$/)
    const b = fs.readFileSync(path.join(audio,file))
    assert.equal(b.toString('ascii',0,4),'RIFF')
    assert.equal(b.readUInt16LE(22),2)
    assert.equal(b.readUInt32LE(24),16000)
    assert.equal(b.readUInt16LE(34),16)
    const start = b.indexOf('data')+8
    const raw = new Int16Array(b.buffer,b.byteOffset+start,b.readUInt32LE(start-4)/2)
    const turns = []
    let elapsed = 0
    const stream = new PracticeStream({
      sampleRate:16000,
      getChannelData:c=>Float32Array.from({length:raw.length/2},(_,i)=>raw[i*2+c]/32768)
    },turn=>{
      assert.ok(turn.to/16000 <= elapsed + .001)
      turns.push(turn)
    })
    stream.advance(.25)
    assert.equal(turns.length,0)
    for (elapsed = .25; elapsed < raw.length/32000 + .1; elapsed += .1) stream.advance(elapsed)
    stream.flush()
    stream.flush()
    assert.equal(turns.length,file.startsWith('05-') ? 12 : 10,file)
    for (const [i,turn] of turns.entries()) {
      assert.equal(turn.speaker,i%2 ? 'Customer' : 'Wattn support')
      assert.equal(turn.channel,i%2)
      assert.ok(turn.to - turn.from > 16000)
      const prev = turns[i-1]
      // A turn includes .16 s before and .32 s after the speech.
      const pause = prev && (turn.from-prev.to)/16000
      if (prev) assert.ok(file.includes('-natural') ? pause < 1 : pause > 1.5, file + ' ' + pause)
    }
  }
})

test('ending during a pause or mid-phrase never releases future samples', () => {
  const channel = new Float32Array(48000).fill(.3)
  const turns = []
  const stream = new PracticeStream({sampleRate:16000,getChannelData:()=>channel},t=>turns.push(t))
  stream.advance(.7)
  stream.advance(.7)
  assert.equal(turns.length,0)
  assert.equal(stream.current().to,11200)  // Live text reads only what has played.
  stream.flush()
  assert.equal(turns[0].to,11200)
  assert.equal(stream.current(),undefined)
})

test('audio import uses shared pause detection, handles the last partial block and skips silence', () => {
  const ctx = {}
  vm.runInNewContext(fs.readFileSync(path.join(__dirname,'../app/audio-worklet.js'),'utf8'),ctx)
  const audio = new Float32Array(50005)
  audio.fill(0.1,0,16000)
  audio.fill(0.1,40000)
  const phrases = [...ctx.audioPhrases(audio)]
  assert.equal(phrases.length,2)
  assert.equal(phrases[0].start,0)
  assert.equal(phrases[1].start + phrases[1].samples[0].length,audio.length)
  assert.equal([...ctx.audioPhrases(new Float32Array(50000))].length,0)
})
