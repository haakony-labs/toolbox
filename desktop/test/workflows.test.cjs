const test = require('node:test')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const vm = require('node:vm')
const { editFolder, listFolders, listSnippets, examples } = require('../app/core.cjs')
const { tracker, features } = require('../app/speakers.cjs')
const { switcher, configureWayland, waitForTray } = require('../app/windows.cjs')

test('Wayland avoids the Vulkan probe while preserving overrides, portals and XWayland', () => {
  function start(switches) {
    const native = configureWayland({
      getSwitchValue: key => switches[key] || '',
      hasSwitch: key => key in switches,
      appendSwitch: (key, value) => { switches[key] = value }
    })
    return { native, ...switches }
  }
  const defaults = start({'enable-features':'OtherFeature'})
  assert.equal(defaults.native, true)
  assert.equal(defaults['use-webgpu-adapter'], 'opengles')
  assert.equal(defaults['enable-features'], 'OtherFeature,GlobalShortcutsPortal')
  assert.equal(start({'ozone-platform':'wayland','use-webgpu-adapter':'vulkan'})['use-webgpu-adapter'], 'vulkan')
  const x11 = start({'ozone-platform':'x11'})
  assert.equal(x11.native, false)
  assert.equal(x11['use-webgpu-adapter'], undefined)
  assert.equal(x11['enable-features'], 'GlobalShortcutsPortal')
})

test('Wayland waits for a tray host without blocking startup or creating an icon after close', () => {
  function probe() {
    const controller = new AbortController()
    let ready, created = false
    waitForTray(() => { created = true }, controller.signal, (file, args, options, done) => {
      assert.equal(file, 'gdbus')
      assert.deepEqual(args, ['wait', '--session', '--timeout', '10', 'org.kde.StatusNotifierWatcher'])
      assert.equal(options.signal, controller.signal)
      ready = done
    })
    assert.equal(created, false)
    return { close: () => controller.abort(), finish(error) { ready(error); return created } }
  }
  assert.equal(probe().finish(null), true)
  assert.equal(probe().finish({code:1}), false)
  assert.equal(probe().finish({code:'ENOENT'}), true)
  const closed = probe()
  closed.close()
  assert.equal(closed.finish(null), false)
})

test('moving a folder keeps descendants and disallows self nesting or deletion of nonempty folders', () => {
  let tree = editFolder(examples(), null, 'Work / Support')
  const [examplesFolder, workFolder, support] = listFolders(tree)
  assert.equal(support.group,'Work / Support')
  assert.throws(() => editFolder(tree,workFolder,'Work / Support / Work'),/itself/)
  assert.throws(() => editFolder(tree,examplesFolder,null),/contents/)
  tree = editFolder(tree,examplesFolder,'Work / Mail')
  assert.equal(listSnippets(tree).length,3)
  assert.equal(listSnippets(tree)[0].group,'Work / Mail')
  assert.equal(listFolders(editFolder(tree,listFolders(tree)[1],null)).length,2)
})
test('voice labels keep source boundaries, short replies, repeat speakers and the eight-voice cap', () => {
  const assign = tracker()
  const v = index => Array.from({length:10},(_,i) => Number(i === index))
  assert.equal(assign('Me',[],0.5),'Me')
  assert.equal(assign('Me',v(0),3),'Me')
  assert.equal(assign('Them',v(0),3),'Person 1')
  assert.equal(assign('Them',v(1),1),'Person 1')
  assert.equal(assign('Them',v(1),3),'Person 2')
  assert.equal(assign('Them',v(0),3),'Person 1')
  for(let i=2;i<8;i++) assert.equal(assign('Them',v(i),3),'Person ' + (i+1))
  assert.equal(assign('Them',v(9),3),'Person 1')
  assert.equal(assign('Me',v(2),3),'Person 9')
})
test('Kaldi features return one normalized 80-bin row per full 25ms frame', () => {
  const output = features(Float32Array.from({length:16000},(_,i)=>Math.sin(i/15)*Math.sin(i/400)))
  assert.equal(output.length,98*80)
  assert.ok(output.some(v => v>1))
  for(let i=0;i<80;i++) {
    let sum=0
    for(let j=i;j<output.length;j+=80) sum+=output[j]
    assert.ok(Math.abs(sum)<0.0001)
  }
})
function processor(drafts) {
  const packets = []
  let Worker
  vm.runInNewContext(fs.readFileSync(path.join(__dirname,'../app/audio-worklet.js'),'utf8'), {
    sampleRate:16000, AudioWorkletProcessor:class { port={postMessage:m=>packets.push(m)} },
    registerProcessor:(_,W)=>{ Worker=W }
  })
  const worker = new Worker({numberOfInputs:2,processorOptions:{drafts}})
  return { packets, flush:()=>worker.port.onmessage(), feed(count, amplitude) {
    const block = new Float32Array(128).fill(amplitude)
    for(let i=0;i<count;i++) worker.process([[block],[]],[[block]])
  } }
}
test('live drafts grow, a pause finalizes both aligned channels, stop flushes once', () => {
  const {packets,feed,flush} = processor(true)
  feed(501,0.2)
  assert.deepEqual(packets.map(p=>p.samples[0].length),[16000,32000,48000,64000])
  assert.ok(packets.every(p=>p.draft))
  feed(69,0)
  assert.equal(packets[4].draft,false)
  assert.equal(packets[4].samples[1].length,570*128)
  assert.ok(packets[4].samples[1].every(x=>x===0))
  feed(120,0.15)
  flush()
  assert.equal(packets[5].start,570*128)
  assert.equal(packets[5].samples[0].length,120*128)
  assert.equal(packets[6],null)
})
test('silent streams do not generate inference jobs and drafts can be disabled', () => {
  const {packets,feed,flush} = processor(false)
  feed(690,0)
  assert.equal(packets.length,0)
  feed(1000,0.3)
  flush()
  assert.equal(packets.length,2)
  assert.equal(packets[0].draft,false)
  assert.equal(packets[0].samples[0].length,128000)
})
test('X11 switching cycles matching windows and checks focus before activating', async () => {
  const ids = ['0x1','0x2','0x3','0x4','0x5']
  const visits = []
  let changed = false
  const cycle = switcher(false, async (tool, ...args) => {
    if (tool === 'xdotool') {
      const target = args[1]
      visits.push(target)
      ids.splice(ids.indexOf(target),1)
      ids.unshift(target)
    } else if (args[0] === '-root') {
      return args.length > 2 ? 'Active: ' + ids[0] + '\nStack: ' + [...ids].reverse().join(', ') : changed ? '0x9' : ids[0]
    } else {
      const id = args[1]
      return 'WM_CLASS = "x", "' + (id==='0x2'?'Other':'App') + '"\n_NET_WM_WINDOW_TYPE_NORMAL' +
        (id==='0x3'?'\n_NET_WM_STATE_HIDDEN':'')
    }
  })
  await cycle(false,false)
  await cycle(false,false)
  await cycle(true,true)
  changed=true
  await cycle(false,true)
  assert.deepEqual(visits,['0x4','0x5','0x3'])
})
