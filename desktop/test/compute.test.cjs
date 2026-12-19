const test = require('node:test')
const assert = require('node:assert/strict')
const path = require('node:path')
const os = require('node:os')
const fs = require('node:fs')
const { preferences, parseDevices, describe, session } = require('../app/compute.cjs')

const hardware = parseDevices('integrated\t0000:11:00.0\tIntegrated\t4096\ngpu\t0000:01:00.0\tDiscrete\t8192\n', 'Vulkan')
const [npu] = parseDevices('npu\tNPU\tIntel AI Boost\t0\n', 'OpenVINO')
const cpu = { id: 'cpu', name: 'CPU', kind: 'cpu' }
const inventory = { devices: [...hardware, npu, cpu] }
test('automatic prefers a discrete GPU and uses CPU when there are no GPUs', () => {
  assert.equal(describe({},inventory).current.id,hardware[1].id)
  assert.equal(describe({},{devices:[hardware[0],cpu]}).current.kind,'integrated')
  assert.equal(describe({},{devices:[npu,cpu]}).current.kind,'cpu')
  assert.equal(describe({computeDevice:'cpu'},inventory).current.id,'cpu')
})

test('a saved device survives reordering, with a visible fallback if disconnected', () => {
  const selection = { computeDevice: 'gpu:0000:11:00.0' }
  assert.equal(describe(selection,{devices:[...hardware].reverse()}).current.name,'Integrated')
  const result = describe(selection,{devices:[hardware[1],cpu]})
  assert.equal(result.fallback,true)
  assert.equal(result.current.kind,'cpu')
  assert.equal(selection.computeDevice,hardware[0].id)
})

test('normalize thread bounds and reject invalid device IDs from a profile', () => {
  assert.deepEqual(preferences({computeDevice:'--gpu',cpuThreads:'-1'}),{computeDevice:'auto',cpuThreads:0})
  assert.equal(preferences({cpuThreads:'1'}).cpuThreads,1)
  assert.equal(preferences({cpuThreads:9999999}).cpuThreads,os.availableParallelism())
  assert.equal(preferences({computeDevice:'gpu:a\nb'}).computeDevice,'auto')
})

test('OpenVINO requires both files for the selected Whisper model', t => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(),'test-encoder-'))
  t.after(() => fs.rmSync(dir,{recursive:true,force:true}))
  const options = { model: path.join(dir,'ggml-large-v3-q5_0.bin'), computeDevice:npu.id }
  const file = path.join(dir,'ggml-large-v3-encoder-openvino')
  assert.equal(describe(options,inventory).fallback,true)
  fs.writeFileSync(file + '.xml','')
  assert.equal(describe(options,inventory).fallback,true)
  fs.writeFileSync(file + '.bin','')
  const result = describe(options, inventory)
  assert.equal(result.current.id,npu.id)
  assert.equal(result.current.encoder,file + '.xml')
  assert.equal(describe({...options,model:path.join(dir,'ggml-tiny.bin')},inventory).fallback,true)
})

test('Core ML looks for a compiled encoder directory, including for quantized models', t => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(),'test-coreml-'))
  t.after(() => fs.rmSync(dir,{recursive:true,force:true}))
  const devices = [{ id:'npu:coreml', kind:'npu', key:'coreml', backend:'Core ML' },cpu]
  const options = { model:path.join(dir,'ggml-large-v3-turbo-q5_0.bin'), computeDevice:'npu:coreml' }
  assert.match(describe(options,{devices}).npuInfo,/ggml-large-v3-turbo-encoder\.mlmodelc/)
  fs.mkdirSync(path.join(dir,'ggml-large-v3-turbo-encoder.mlmodelc'))
  const result = describe(options,{devices})
  assert.equal(result.current.backend,'Core ML')
  assert.match(result.npuInfo,/chooses/)
})

test('strict device tests reject unavailable devices and invalid chunks without using CPU', async () => {
  const processor = session({computeDevice:'gpu:missing'},inventory)
  await assert.rejects(processor.run(__filename,new Float32Array(480001)),/Invalid audio/)
  await assert.rejects(processor.run(__filename,new Float32Array(1)),/unavailable/)
  processor.stop()
  await assert.rejects(processor.run(__filename),/finished/)
})
