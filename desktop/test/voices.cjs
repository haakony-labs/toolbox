// Independent samples from two people, short replies and new sessions.
// Run after npm run speech and node test/fixtures.cjs. Requires ffmpeg.
const assert = require('node:assert/strict')
const { execFileSync } = require('node:child_process')
const { createHash } = require('node:crypto')
const fs = require('node:fs')
const path = require('node:path')
const { recognizer } = require('../app/speakers.cjs')
const dir = path.resolve(process.env.TOOLBOX_FIXTURES || 'dist/fixtures')
function pcm(file) {
  const b = execFileSync('ffmpeg',['-loglevel','error','-i',file,'-ar','16000','-ac','1','-t','10','-f','f32le','pipe:1'])
  return new Float32Array(b.buffer,b.byteOffset,b.byteLength/4)
}
async function test() {
  const second = path.join(dir,'human.ogg')
  const bytes = fs.existsSync(second) ? fs.readFileSync(second) :
    Buffer.from(await (await fetch('https://librosa.org/data/audio/5703-47212-0000.ogg')).arrayBuffer())
  assert.equal(createHash('sha256').update(bytes).digest('hex'),'a284612b46af0535f7e1873758c4387bb8369f6dbbe192ffdec1f171108f98dd')
  if (!fs.existsSync(second)) fs.writeFileSync(second,bytes)
  const a = pcm('dist/whisper.cpp/samples/jfk.wav'), b = pcm(second)
  const r = await recognizer(path.join(dir,'campplus.onnx'))
  try {
    for (const offset of [0,80000]) {
      assert.equal(await r.identify('Them',a.slice(offset,offset+80000)),'Person 1')
      assert.equal(await r.identify('Them',b.slice(offset,offset+80000)),'Person 2')
    }
    assert.equal(await r.identify('Them',a.slice(0,4000)),'Person 2')
    assert.equal(await r.identify('Me',a.slice(0,18000)),'Me')
  } finally { await r.close() }
  console.log('Real two-speaker grouping and repeat matches passed')
}
test().catch(error => { console.error(error); process.exitCode=1 })
