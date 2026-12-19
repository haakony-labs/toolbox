const test = require('node:test')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { History, isPrivate, expand, listSnippets, editSnippet, examples, writeJson, readJson } = require('../app/core.cjs')
const { wav, library } = require('../app/media.cjs')

function temp(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'toolbox-'))
  t.after(() => fs.rmSync(root, { recursive: true }))
  return root
}

test('clipboard deduplicates, promotes and bounds text and image entries', () => {
  const clips = new History()
  const observe = value => clips.observe('text/plain', value, 2)
  assert.ok(observe('a'))
  assert.ok(!observe('a'))
  observe('b')
  observe('a')
  assert.deepEqual(clips.items.map(i => i.data), ['a', 'b'])
  assert.ok(clips.observe('image/png', Buffer.from('a'), 2))
  assert.ok(!clips.observe('image/png', Buffer.from('a'), 2))
  assert.deepEqual(clips.items.map(i => i.type), ['image/png', 'text/plain'])
  clips.remove(clips.items[0].id)
  assert.equal(clips.items.length, 1)
  observe('more')
  clips.clear()
  assert.ok(!observe('more'))
  assert.equal(clips.items.length, 0)
  observe(null)
  assert.ok(observe('more'))
})

test('detects common private clipboard markers in raw Electron types', () => {
  for (const type of ['org.nspasteboard.ConcealedType', 'org.nspasteboard.TransientType', 'x-kde-passwordManagerHint'])
    assert.ok(isPrivate(['text/plain', 'electron application/osclipboard;format="' + type + '"']))
  assert.ok(!isPrivate(['text/plain', 'image/png']))
})

test('expansion uses local dates, escapes braces and does not evaluate the clipboard again', () => {
  const now = new Date(2026, 3, 8, 9, 5, 6)
  assert.equal(expand('{date:yyyy-MM-dd} {time:HH.mm.ss} {{date}} {cursor}{clipboard} {other}', '{date}', now),
    '2026-04-08 09.05.06 {date} {date} {other}')
})

test('edits and persists a nested Windows snippet tree without changing the original', t => {
  const file = path.join(temp(t), 'snippets.json')
  const original = examples()
  const first = listSnippets(original)[0]
  const changed = editSnippet(original, first, { group: 'Work / Mail', name: 'Hello', text: 'Hei!' })
  writeJson(file, changed)
  assert.equal(listSnippets(original)[0].name, first.name)
  const saved = readJson(file)
  assert.equal(saved.folders[1].folders[0].snippets[0].text, 'Hei!')
  const last = listSnippets(saved).at(-1)
  assert.equal(last.group, 'Work / Mail')
  assert.equal(listSnippets(editSnippet(saved, last, null)).length, 2)
  assert.equal(fs.statSync(file).mode & 0o077, 0)
})

test('16 kHz mono PCM for whisper-cli has a valid header and saturates', () => {
  const bytes = wav(new Float32Array([-2, 0, 2]))
  assert.equal(bytes.toString('ascii', 0, 4), 'RIFF')
  assert.equal(bytes.readUInt32LE(4), bytes.length - 8)
  assert.equal(bytes.readUInt32LE(24), 16000)
  assert.equal(bytes.readUInt32LE(40), 6)
  assert.deepEqual([44, 46, 48].map(i => bytes.readInt16LE(i)), [-32767, 0, 32767])
})

test('records chunks in order, limits library files and rejects arbitrary paths', t => {
  const root = temp(t)
  const files = library(root)
  files.begin()
  files.append(Buffer.from('one'))
  files.append(Buffer.from('two'))
  const name = files.end()
  assert.equal(fs.readFileSync(files.resolve(name), 'utf8'), 'onetwo')
  files.saveText('Hello')
  files.saveImage(Buffer.from('png'))
  fs.writeFileSync(path.join(root, 'other.txt'), 'unrelated')
  assert.equal(files.list().length, 3)
  assert.throws(() => files.resolve('../secrets.txt'))
  assert.throws(() => files.resolve('Screenshot 1.png/../../a'))
  assert.throws(() => files.append(Buffer.from('late')))
})

test('picker caret handles expanded placeholders, CRLF, literal braces and emoji', () => {
  const caret = {}
  const expanded = expand('{clipboard} {date:yyyy-MM-dd} {cursor}🙂\r\n{{x}}{cursor}', 'example', new Date(2026,0,2), caret)
  assert.equal(expanded, 'example 2026-01-02 🙂\r\n{x}')
  assert.equal(caret.back, 5)
})

test('history deduplicates different PNG encodings of the same pixels', () => {
  const clips = new History()
  assert.ok(clips.observe('image/png', Buffer.from('original'), 10, 'pixels'))
  assert.ok(!clips.observe('image/png', Buffer.from('reencoded'), 10, 'pixels'))
  assert.equal(clips.items.length, 1)
})

test('live transcription writes each line before stopping and hides active items', async t => {
  const files = library(temp(t))
  const file = files.startTranscript('Transcript\n')
  const line = '[00:00:08] Them: Help\n'
  files.addLine(line)
  assert.ok(files.active(file))
  assert.equal(files.list().length, 0)
  assert.equal(await files.text(file), 'Transcript\n' + line)
  files.finishTranscript()
  assert.equal(files.list()[0].name, file)
  assert.throws(() => files.addLine(line))
})

test('only regular matching library files can be opened', async t => {
  const root = temp(t)
  const files = library(root)
  fs.writeFileSync(path.join(root,'private.txt'), 'secret')
  fs.symlinkSync('private.txt', path.join(root,'Transcript 1.txt'))
  assert.deepEqual(files.list(), [])
  await assert.rejects(files.text('Transcript 1.txt'))
  await assert.rejects(files.text('Screenshot 1.png'))
  await assert.rejects(files.text('../private.txt'))
})

test('download manager rejects unlisted models and corrupt files before activation', async t => {
  const { download } = require('../app/models.cjs')
  const root = temp(t)
  const signal = new AbortController().signal
  t.mock.method(global, 'fetch', async () => new Response('not a model'))
  await assert.rejects(download(root,'qwen',()=>{},signal), /Unknown/)
  await assert.rejects(download(root,'../file',()=>{},signal), /Unknown/)
  await assert.rejects(download(root,'tiny',()=>{},signal), /verification/)
  assert.deepEqual(fs.readdirSync(root), [])
})

test('optional audio stays paired with the live text and is not visible until finished', t => {
  const files = library(temp(t))
  assert.throws(() => files.beginAudio())
  const text = files.startTranscript('Transcript')
  files.beginAudio()
  files.appendAudio(Buffer.from('test'))
  assert.equal(files.list().length, 0)
  files.finishTranscript()
  const name = text.replace(/\.txt$/, '.weba')
  assert.ok(files.list().find(item => item.name === name))
  assert.equal(fs.readFileSync(files.resolve(name), 'utf8'), 'test')
  assert.throws(() => files.appendAudio(Buffer.from('late')))
})

test('folder overrides route files separately and keep audio and renamed transcripts together', async t => {
  const root = temp(t)
  const paths = { Recording:path.join(root,'videos'), Transcript:path.join(root,'notes') }
  const lib = library(root,paths)
  const png = lib.saveImage(Buffer.from('image'))
  const text = lib.startTranscript('Me: call')
  lib.beginAudio()
  lib.appendAudio(Buffer.from('voice'))
  lib.replaceTranscript('Sam: call')
  lib.finishTranscript()
  lib.begin()
  lib.append(Buffer.from('video'))
  const recording = lib.end()
  assert.equal(lib.resolve(png),path.join(root,png))
  assert.equal(lib.resolve(recording),path.join(paths.Recording,recording))
  assert.equal(fs.readFileSync(path.join(paths.Transcript,text),'utf8'),'Sam: call')
  assert.equal(fs.readFileSync(path.join(paths.Transcript,text.replace('.txt','.weba')),'utf8'),'voice')
  assert.equal(lib.list().length,4)
  assert.deepEqual(library(root).list().map(item=>item.name),[png])
})
