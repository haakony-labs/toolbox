const { app, BrowserWindow, Tray, Menu, nativeImage, dialog, desktopCapturer,
  ipcMain, globalShortcut, shell, clipboard, protocol, net, safeStorage } = require('electron')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { readJson, writeJson, examples, listFolders, editFolder, listSnippets, editSnippet } = require('./core.cjs')
const { monitor } = require('./clips.cjs')
const { library } = require('./media.cjs')
const compute = require('./compute.cjs')

const { pathToFileURL } = require('node:url')
const { speaker, download, models, installed, cli } = require('./models.cjs')
const { login, picker } = require('./desktop.cjs')
const { computerAudio, phoneDevices } = require('./sound.cjs')
const { helpdeskLink, testConnection, checkUrl } = require('./helpdesk-link.cjs')
const { parseTarget, pair, linkUrl, baseOf } = require('./helpdesk-pair.cjs')
const { secretStore } = require('./secrets.cjs')
const { snipper } = require('./snip.cjs')
const { editors } = require('./editors.cjs')

protocol.registerSchemesAsPrivileged([{ scheme: 'toolbox', privileges: { standard: true, secure: true, stream: true } }])
const mac = process.platform === 'darwin'
const { switcher, gnomeBindings, configureWayland, waitForTray } = require('./windows.cjs')
const switchWindow = switcher(mac)
const smoke = process.argv.includes('--smoke-test')
const wayland = !mac && process.env.XDG_SESSION_TYPE === 'wayland'
const nativeWayland = wayland && configureWayland(app.commandLine)
if (!mac) app.setDesktopName('haakony-toolbox.desktop')
if (mac) process.env.PATH += ':/opt/homebrew/bin:/usr/local/bin'
if (!mac) process.env.PATH += ':' + path.join(os.homedir(), '.local/bin')
if (smoke) {
  const profile = fs.mkdtempSync(path.join(app.getPath('temp'), 'toolbox-test-'))
  app.setPath('userData', profile)
  app.setPath('documents', profile)
  app.on('quit', () => fs.rmSync(profile, { recursive: true, force: true }))
}
app.setName('Haakony Toolbox')
const config = path.join(app.getPath('userData'), 'settings.json')
const snippets = path.join(app.getPath('userData'), 'snippets.json')
let root = path.join(app.getPath('documents'), app.name)
let files, quick, audio, downloading
const demoFolder = path.join(__dirname, 'samples', 'wattn')
let voices, draft, bridge, processor, tester, inventory, scanning, link, secrets, pairing
let glossary = []
const version = require('../package.json').version
// Glossary terms from the HelpDesk container, as Whisper's initial prompt.
const promptText = () => glossary.length ? glossary.join(', ').slice(0, 600) + '.' : ''
function configureLink() {
  try { link.configure({ ...settings.helpdesk, token: secrets.get('helpdesk') }) }
  catch (error) { link.configure({ enabled: false }) }
  if (!settings.helpdesk.enabled) glossary = []
}
const computeCache = path.join(app.getPath('userData'), 'encoder-cache')
function scanDevices() {
  if (!scanning) scanning = compute.discover().then(result => inventory = result).finally(() => { scanning = null })
  return scanning
}

function endProcessor() {
  draft?.abort()
  processor?.stop()
  processor = null
}
const { recognizer, runtime } = require('./speakers.cjs')
const modelFolder = path.join(app.getPath('userData'), 'speech')
const speakerFile = path.join(modelFolder, speaker.file)
const largeFile = path.join(modelFolder, 'ggml-large-v3-q5_0.bin')
const startToken = process.env.XDG_ACTIVATION_TOKEN
const keys = { clipboard: 'CommandOrControl+Alt+V', screenshot: 'CommandOrControl+Alt+S',
  screenshotDelay: 'CommandOrControl+Alt+Shift+S', record: 'CommandOrControl+Alt+R', transcribe: 'CommandOrControl+Alt+T',
  ...(!wayland && { nextWindow: 'Alt+F6', previousWindow: 'Alt+Shift+F6' }) }
let win, tray, tree, settings, clips, choose, snipToken, editing
const snips = mac ? null : snipper(path.join(app.isPackaged ? process.resourcesPath : path.dirname(__dirname), 'snip.py'))
let shortcuts = []
let active = ''
let quitting = false

function show(action) {
  if (!win || win.isDestroyed()) return
  if (action === 'nextWindow' || action === 'previousWindow')
    return switchWindow(action === 'previousWindow', settings.minimized).catch(() =>
      dialog.showErrorBox('Window switching unavailable', mac ? 'Check Accessibility and Automation access.' : 'Install xprop and xdotool for X11.'))
  if (action === 'clipboard' && quick) return quick.open()
  // The overlay comes first: Toolbox opens afterwards with the editor, or when it has to ask.
  if (action?.startsWith('screenshot') && snips?.available()) return win.webContents.send('action', action)
  if (win.isMinimized()) win.restore()
  win.show()
  win.focus()
  if (action) win.webContents.send('action', action)
}

function launch(args, token) {
  const action = Object.keys(keys).find(k => args.includes('--' + k))
  // A desktop shortcut's activation token lets the screenshot overlay take keyboard focus.
  snipToken = action?.startsWith('screenshot') ? token || args.find(a => a.startsWith('--xdg-activation-token='))?.slice(23) : null
  show(action)
}

function menu() {
  if (!tray) return
  tray.setContextMenu(Menu.buildFromTemplate([
    { label: 'Open Haakony Toolbox', click: () => show() },
    { type: 'separator' },
    { label: 'Quick picker', click: () => show('clipboard') },
    { label: 'Clipboard history', type: 'checkbox', checked: settings.history, click: item => {
      win.webContents.send('preferences', update({ history: item.checked }))
    } },
    { label: 'Clear history', click: clips.clear },
    { type: 'separator' },
    { label: 'Take screenshot', click: () => setTimeout(() => show('screenshot'), 250) },
    { label: 'Take screenshot in 3 seconds', click: () => show('screenshotDelay') },
    { label: active === 'record' ? 'Stop recording' : 'Record screen', click: () => show('record') },
    { label: active === 'transcribe' ? 'Stop transcription' : 'Transcribe microphone', click: () => show('transcribe') },
    { type: 'separator' },
    { label: 'Global shortcuts', submenu: [
      { label: 'Enable shortcuts', type: 'checkbox', checked: settings.shortcuts,
        click: item => win.webContents.send('preferences', update({ shortcuts: item.checked })) },
      ...Object.keys(keys).map(k => ({
        label: ({clipboard:'Quick picker',screenshot:'Screenshot',screenshotDelay:'Screenshot in 3 seconds',record:'Recording',transcribe:'Transcription',
          nextWindow:'Next window',previousWindow:'Previous window'})[k],
        type: 'checkbox', checked: settings.enabled[k],
        click: item => win.webContents.send('preferences', update({enabled:{ ...settings.enabled,[k]:item.checked }}))
      }))
    ] },
    { label: 'Start at login', enabled: app.isPackaged, type: 'checkbox', checked: settings.login,
      click: item => win.webContents.send('preferences',update({login:item.checked})) },
    { label: 'About Haakony Toolbox', click: () => app.showAboutPanel() },
    { label: 'Settings', click: () => show('settings') },
    { label: 'Quit Haakony Toolbox', click: () => app.quit() }
  ]))
}

function register() {
  globalShortcut.unregisterAll()
  shortcuts = []
  if (settings.shortcuts && !smoke) {
    for (const [action, key] of Object.entries(settings.keys))
      if (settings.enabled[action] && globalShortcut.register(key, () => show(action))) shortcuts.push(action)
  }
}

// Best accuracy: finished lines go through Large v3 while the live model keeps drafting.
const accurate = () => !!settings.accuracy && settings.model !== largeFile && fs.existsSync(largeFile)
function state() {
  return { mac, wayland, accurate: accurate(), compute: inventory && compute.describe(settings, inventory), portal: bridge?.status(),
    speakerReady: fs.existsSync(speakerFile), snip: !!snips?.available(), settings, shortcuts, folders: listFolders(tree), snippets: listSnippets(tree), root, packaged: app.isPackaged,
    helpdesk: { ...settings.helpdesk, token: !!secrets.get('helpdesk'), tokenMode: secrets.mode(), status: link.status(),
      base: baseOf(settings.helpdesk.url), warning: settings.helpdesk.url ? checkUrl(settings.helpdesk.url).warning : '' },
    defaults: keys, version, models: [...models].map(([id, [size]]) =>
      ({ id, size, cached: fs.existsSync(path.join(modelFolder, 'ggml-' + id + '.bin')) })) }
}

function update(changes) {
  if ('login' in changes && changes.login !== settings.login) login(changes.login)
  const bindingsChanged = ('shortcuts' in changes && settings.shortcuts !== changes.shortcuts) ||
    ('enabled' in changes && JSON.stringify(settings.enabled) !== JSON.stringify(changes.enabled)) ||
    ('keys' in changes && JSON.stringify(settings.keys) !== JSON.stringify(changes.keys))
  writeJson(config, { ...settings, ...changes, ...(wayland && {paste: false}) })
  Object.assign(settings, changes)
  if (!settings.history) {
    if (bridge) { bridge.stop(); settings.paste = false }
    clips.clear()
  } else clips.trim()
  if (bindingsChanged) register()
  menu()
  if (settings.history) clips.poll()
  return state()
}

function handle(name, fn) {
  ipcMain.handle(name, (event, ...args) => {
    const popup = quick.owns(event.senderFrame)
    if (popup ? !['pick', 'dismiss', 'remove'].includes(name) : event.senderFrame !== win.webContents.mainFrame)
      throw Error('Unexpected sender')
    return fn(...args)
  })
}

function connect() {
  handle('state', state)
  handle('settings', s => {
    const bindings = {}, enabled = {}
    for (const key of Object.keys(keys)) {
      const value = s.keys[key]
      if (!/^(?:(?:CommandOrControl|Alt|Shift|Super)\+)+(?:[A-Z0-9]|F(?:[1-9]|1[0-9]|2[0-4]))$/.test(value) && !/^F(1[3-9]|2[0-4])$/.test(value))
        throw Error('Invalid shortcut')
      bindings[key] = value
      enabled[key] = !!s.enabled[key]
    }
    if (new Set(Object.values(bindings)).size !== Object.keys(keys).length) throw Error('Choose a different shortcut for each tool.')
    return update({
      keys: bindings, enabled, minimized: !!s.minimized, cursor: !!s.cursor, center: !!s.center, keepImages: !!s.keepImages, keepFiles: !!s.keepFiles, login: !!s.login,
      paste: (!wayland || !!bridge?.target()) && !!s.paste, fps: [15,30,60].includes(Number(s.fps)) ? Number(s.fps) : 30,
      microphone: String(s.microphone || ''), output: String(s.output || ''),
      ...compute.preferences(active || tester ? settings : s),
      drafts: !!s.drafts, speakers: !!s.speakers && fs.existsSync(speakerFile),
      accuracy: !!s.accuracy && fs.existsSync(largeFile), saveSound: !!s.saveSound,
      autoSave: !!s.autoSave, autoMp4: !!s.autoMp4, saveLive: !!s.saveLive, shotDelay: !!s.shotDelay,
      splitAfter: [0, 30, 60, 120, 300].includes(Number(s.splitAfter)) ? Number(s.splitAfter) : 60,
      history: Boolean(s.history), capacity: Math.min(30, Math.max(5, Number(s.capacity) || 10)),
      shortcuts: Boolean(s.shortcuts), background: Boolean(s.background),
      language: ['auto', 'en', 'no', 'sv', 'da', 'de', 'fr', 'es'].includes(s.language) ? s.language : 'auto'
    })
  })
  handle('windowKeys', async change => {
    if (!wayland || !/gnome/i.test(process.env.XDG_CURRENT_DESKTOP || '')) return null
    if (typeof change === 'boolean') await gnomeBindings(change)
    return gnomeBindings()
  })
  handle('waylandSession', enable => {
    if (!bridge) throw Error('Requires Wayland.')
    settings.paste = false
    if (enable) bridge.start()
    else bridge.stop()
    return state()
  })
  handle('quick', () => quick.open())
  handle('pick', quick.pick)
  handle('dismiss', quick.dismiss)
  handle('history', clips.list)
  handle('remove', clips.remove)
  handle('clear', clips.clear)
  handle('copy', clips.copy)
  handle('snippet', clips.snippet)
  handle('edit', (old, value) => saveTree(editSnippet(tree, old, value)))
  handle('editFolder', (old, value) => saveTree(editFolder(tree, old, value)))
  function saveTree(next) {
    writeJson(snippets, next)
    tree = next
    quick.refresh()
    return state()
  }
  handle('sources', id => choose?.(id))
  handle('show', () => show())
  handle('snip', async (grant, delayed) => {
    const token = snipToken
    snipToken = null
    // Asking for permission needs Toolbox in front; a screenshot must not include it.
    const hide = !grant && win.isVisible() && !win.isMinimized()
    if (hide) win.hide()
    const wait = grant ? 0 : delayed === true ? 3000 : hide ? 350 : 0
    if (wait) await new Promise(resolve => setTimeout(resolve, wait))
    const { image, ...result } = await snips.take({ grant: !!grant, token })
    if (hide || result.permission) show()
    if (image) await editing.edit(image)
    return result
  })
  handle('editImage', async bytes => { await editing.edit(bytes) })
  handle('minimize', () => { win.showInactive(); win.minimize() })
  handle('activity', name => { active = name; menu() })
  handle('copyImage', clips.image)
  handle('begin', () => files.begin())
  handle('append', bytes => files.append(Buffer.from(bytes)))
  handle('end', () => files.end())
  handle('list', () => files.list())
  handle('readImage', name => {
    if (!name.endsWith('.png')) throw Error('Select a PNG image.')
    return fs.promises.readFile(files.resolve(name))
  })
  handle('copyFile', name => clips.file(pathToFileURL(files.resolve(name)).href))
  handle('readText', name => files.text(name))
  handle('reveal', name => shell.showItemInFolder(files.resolve(name)))
  handle('trash', name => {
    if (files.active(name)) throw Error('This file is still in use.')
    return shell.trashItem(files.resolve(name))
  })
  handle('chooseFolder', async kind => {
    if (active) throw Error('Finish the active session first.')
    if (kind === 'resetPaths') {
      const next = update({ paths: {} })
      files = library(root)
      return next
    }
    const result = await dialog.showOpenDialog(win, { properties: ['openDirectory','createDirectory'] })
    if (result.canceled) return state()
    const folder = result.filePaths[0]
    if (['Recording','Transcript','Screenshot'].includes(kind)) {
      const next = update({ paths: {...settings.paths, [kind]:folder} })
      files = library(root, settings.paths)
      return next
    }
    root = folder
    files = library(root, settings.paths)
    return update({ folder })
  })
  handle('open', async name => {
    const error = await shell.openPath(files.resolve(name))
    if (error) throw Error(error)
  })
  handle('folder', async which => {
    const dir = which === 'config' ? app.getPath('userData') : files.directory(which)
    fs.mkdirSync(dir, { recursive: true })
    const error = await shell.openPath(dir)
    if (error) throw Error(error)
  })
  handle('convert', (...args) => files.convert(...args))
  handle('startSound', (key = 'Them', usePhone = false) => {
    if (mac || active !== 'starting') throw Error('Select computer audio before starting a session.')
    const phone = usePhone ? settings.phone : null
    if (usePhone && !phone?.input) throw Error('Choose a phone device in Speech settings first.')
    if (key !== 'Them' && !(key === 'Me' && phone)) throw Error('Unknown input.')
    return audio.start(key === 'Me' ? phone.input : phone?.monitor || '@DEFAULT_MONITOR@', key)
  })
  handle('stopSound', () => audio.stop())
  handle('phoneDevices', () => mac ? [] : phoneDevices())
  handle('setPhone', async id => {
    if (active) throw Error('Finish the active session first.')
    const phone = id ? (await phoneDevices()).find(d => d.id === id) : null
    if (id && !phone) throw Error('That device is no longer connected.')
    return update({ phone })
  })
  handle('helpdeskConfig', s => {
    update({ helpdesk: { ...settings.helpdesk, enabled: !!s.enabled && !!settings.helpdesk.url } })
    configureLink()
    return state()
  })
  // An address pairs through the browser; a key line (or a bare key for the saved address) is used as it is.
  handle('helpdeskConnect', async value => {
    const target = parseTarget(value, baseOf(settings.helpdesk.url))
    pairing?.abort()
    let found = target.token && { token: target.token, agent: '', name: '' }
    if (!found) {
      const controller = pairing = new AbortController()
      try {
        found = await pair({ base: target.base, device: os.hostname(), version, signal: controller.signal,
          onCode: code => { win.webContents.send('helpdeskPairing', code); shell.openExternal(code.url).catch(() => {}) } })
      } catch (error) {
        if (error.cancelled) return null
        throw error
      } finally {
        if (pairing === controller) {
          pairing = null
          win.webContents.send('helpdeskPairing', null)
        }
      }
    }
    await secrets.set('helpdesk', found.token)
    update({ helpdesk: { enabled: true, url: linkUrl(target.base).url, agent: found.agent, name: found.name } })
    configureLink()
    return state()
  })
  handle('helpdeskCancel', () => { pairing?.abort() })
  handle('helpdeskToken', async token => {
    token = String(token || '').trim()
    if (token.length > 512 || /[\x00-\x20]/.test(token)) throw Error('Paste the token without spaces.')
    await secrets.set('helpdesk', token)
    configureLink()
    return state()
  })
  handle('helpdeskTest', () => testConnection({ url: settings.helpdesk.url, agent: settings.helpdesk.agent, version,
    token: secrets.get('helpdesk') }))
  handle('helpdeskOpen', async () => {
    const url = link.status().screen
    if (!/^https?:\/\//i.test(url)) throw Error('HelpDesk has not sent a call screen yet.')
    await shell.openExternal(url)
  })
  handle('helpdesk', (kind, p = {}) => {
    const text = (value, max) => typeof value === 'string' ? value.slice(0, max) : ''
    if (kind === 'start') link.startCall({ lang: text(p.lang, 8) || 'auto', device: text(p.device, 200),
      channels: Array.isArray(p.channels) ? p.channels.map(c => text(c, 10)) : undefined })
    else if (kind === 'draft') link.draft({ id: text(p.id, 64), channel: text(p.channel, 10), text: text(p.text, 20000) })
    else if (kind === 'final') link.final({ id: text(p.id, 64), channel: text(p.channel, 10), speaker: text(p.speaker, 50),
      t0: Number(p.t0), t1: Number(p.t1), text: text(p.text, 20000) })
    else if (kind === 'rename') link.rename(text(p.from, 50), text(p.to, 50))
    else if (kind === 'pause') link.pauseAI(!!p.on)
    else if (kind === 'end') link.endCall()
    else throw Error('Unknown HelpDesk event.')
    return link.status()
  })
  handle('devices', async () => compute.describe(settings, await scanDevices()))
  handle('cancelDeviceTest', () => tester?.stop())
  handle('testDevice', async () => {
    if (active || tester || downloading || !inventory) throw Error('Wait for the current task to finish.')
    const options = { ...settings, language: 'no' }
    // Tests deliberately disallow CPU fallback. Report only actual recognition.
    const test = tester = compute.session(options, inventory, computeCache)
    try {
      const result = await compute.benchmark(test, options.model, path.join(demoFolder, 'audio', '01-regning.wav'))
      return { ...result, device: compute.describe(options, inventory).current.name }
    } catch (error) {
      if (test.stopped) return { cancelled: true }
      throw error
    } finally {
      test.stop()
      tester = null
    }
  })
  handle('tools', async () => ({
    speech: await installed(cli, ['--help']), ffmpeg: await installed('ffmpeg', ['-version']),
    sound: !mac && await installed('parec', ['--version'])
  }))
  handle('download', async (id, accuracy) => {
    if (active) throw Error('Finish the current session first.')
    if (downloading) throw Error('A download is already running.')
    downloading = new AbortController()
    try {
      const model = await download(modelFolder, id, value => win.webContents.send('progress', value), downloading.signal)
      if (id === 'speaker') return update({ speakers: true })
      if (accuracy && model === largeFile) return update({ accuracy: true })
      return update({model})
    } finally { downloading = null }
  })
  handle('cancelDownload', () => downloading?.abort())
  handle('clearSpeech', async () => {
    if (downloading || active) throw Error('Finish the active task first.')
    const downloads = [speakerFile, ...[...models.keys()].map(id => path.join(modelFolder, 'ggml-' + id + '.bin'))]
    for (const file of downloads) if (fs.existsSync(file)) await shell.trashItem(file)
    return update({ speakers: false, accuracy: false, ...(downloads.includes(settings.model) && { model: '' }) })
  })
  handle('forgetModel', async id => {
    if (id === 'speaker' && !downloading && !active) {
      await shell.trashItem(speakerFile)
      return update({ speakers: false })
    }
    if (downloading || active || !models.has(id)) throw Error('Finish the active task first.')
    const file = path.join(modelFolder, 'ggml-' + id + '.bin')
    await shell.trashItem(file)
    return update({ ...(settings.model === file && { model: '' }), ...(file === largeFile && { accuracy: false }) })
  })
  handle('model', async () => {
    const result = await dialog.showOpenDialog(win, { title: 'Choose a whisper.cpp model',
      filters: [{ name: 'Whisper GGML model', extensions: ['bin'] }], properties: ['openFile'] })
    return result.canceled ? state() : update({ model: result.filePaths[0] })
  })
  handle('practiceAudio', async id => {
    const calls = ['01-regning','02-hytte','03-faktura','04-nyttaar']
    if (!calls.includes(id.replace(/-natural$/, ''))) throw Error('Unknown recording.')
    const bytes = await fs.promises.readFile(path.join(demoFolder,'audio', id + '.wav'))
    return Uint8Array.from(bytes).buffer
  })
  handle('speech', async (samples, preview = false) => {
    const practice = active === 'practice'
    const model = settings.model
    if (!samples) {
      if (tester) throw Error('Wait for the device test to finish.')
      endProcessor()
      const options = { ...settings, language: practice ? 'no' : settings.language }
      processor = compute.session(options, inventory || await scanDevices(), computeCache, (message, file) => {
        win.webContents.send('speechWarning', message)
        if (file === model) win.webContents.send('cpuFallback')
      })
      await processor.run(model)
      processor.setPrompt(promptText())
      if (!practice && settings.speakers) voices = await recognizer(speakerFile)
      return
    }
    if (!processor) throw Error('Start transcription first.')
    if (practice) return processor.run(model, samples)
    // The whole sentence from the live model at once, shown while Large v3 corrects it.
    if (preview === 'quick') return accurate() ? processor.run(model, samples) : ''
    if (preview) {
      if (draft || !settings.drafts) return ''
      const controller = draft = new AbortController()
      try { return await processor.run(model, samples, controller.signal) }
      catch { return '' } // Drafts are disposable, final recognition reports any error.
      finally { if (draft === controller) draft = null }
    }
    if (accurate()) {
      try { return await processor.run(largeFile, samples) }
      catch { win.webContents.send('speechWarning', 'Large v3 failed. Using the live model for this phrase.') }
    }
    draft?.abort()
    return processor.run(model, samples)
  })
  handle('identify', (side, samples) => voices?.identify(side, samples) ?? side)
  handle('cancelDraft', () => draft?.abort())
  handle('replaceTranscript', text => files.replaceTranscript(text))
  handle('saveText', text => files.saveText(text))
  handle('startText', text => files.startTranscript(text))
  handle('beginAudio', () => files.beginAudio())
  handle('appendAudio', bytes => files.appendAudio(Buffer.from(bytes)))
  handle('addLine', line => files.addLine(line))
  handle('splitText', header => {
    if (active !== 'transcribe') throw Error('Start transcription first.')
    files.finishTranscript()
    return files.startTranscript(header)
  })
  handle('finishText', async () => {
    endProcessor()
    files.finishTranscript()
    const current = voices
    voices = null
    await current?.close()
  })
  handle('copyText', text => clipboard.writeText(text))
  handle('sampleCall', () => fs.promises.readFile(path.join(demoFolder, 'transcript.txt'), 'utf8'))
  handle('sampleAudio', async () => Uint8Array.from(await fs.promises.readFile(path.join(demoFolder, 'call.wav'))).buffer)
  handle('quit', () => app.quit())
}

async function selectSource(request, callback) {
  try {
    const options = await desktopCapturer.getSources({ types: ['screen', 'window'],
      thumbnailSize: { width: 240, height: 150 } })
    let source = options[0]
    // PipeWire shows the desktop portal's chooser and returns one source.
    if (options.length > 1) {
      const id = await new Promise(resolve => {
        choose = resolve
        win.webContents.send('choices', options.map(s => ({
          id: s.id, name: s.name, image: s.thumbnail.toDataURL()
        })))
      })
      choose = null
      source = options.find(s => s.id === id)
    }
    if (!source) return callback(null)
    win.hide()
    await new Promise(resolve => setTimeout(resolve, 350))
    callback({ video: source, ...(mac && request.audioRequested && { audio: 'loopback' }) })
  } catch (error) {
    console.error(error.message)
    callback(null)
  }
}

async function start() {
  settings = { paths: {}, cursor: true, center: false, minimized: true, history: false, keepImages: true, keepFiles: true, keys, fps: 30, login: false, paste: false,
    computeDevice: 'auto', cpuThreads: 0, drafts: true, speakers: false, accuracy: false, saveSound: false, autoSave: false, shotDelay: false, autoMp4: false, saveLive: false, microphone: '', output: '', capacity: 10, background: false, shortcuts: false,
    language: 'auto', model: '', folder: '', splitAfter: 60, phone: null, helpdesk: { enabled: false, url: '', agent: '', name: '' } }
  // Read only current preferences. Older profiles may include retired settings.
  const saved = readJson(config, {})
  for (const key of Object.keys(settings)) if (Object.hasOwn(saved, key)) settings[key] = saved[key]
  Object.assign(settings, compute.preferences(settings))
  settings.keys = Object.fromEntries(Object.entries(keys).map(([k,v]) => [k,settings.keys?.[k] || v]))
  settings.enabled = Object.fromEntries(Object.keys(keys).map(k => [k,saved.enabled?.[k] ?? !k.endsWith('Window')]))
  settings.capacity = Math.min(30, Math.max(5, Number(settings.capacity) || 10))
  if (settings.folder) root = settings.folder
  files = library(root, settings.paths)
  if (wayland) settings.paste = false
  tree = readJson(snippets, examples())
  listSnippets(tree)
  const icon = nativeImage.createFromPath(path.join(__dirname, 'generated/icon.png'))
  win = new BrowserWindow({ width: 1160, height: 810, minWidth: 800, minHeight: 590,
    show: false, icon, autoHideMenuBar: true, webPreferences: {
      preload: path.join(__dirname, 'preload.cjs'), sandbox: true, contextIsolation: true,
      nodeIntegration: false, backgroundThrottling: false, partition: 'toolbox'
    } })
  const wc = win.webContents
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    ...(mac ? [{ role: 'appMenu' }] : [{ role: 'fileMenu' }]),
    { role: 'editMenu' }, { role: 'windowMenu' }
  ]))
  wc.on('will-prevent-unload', event => {
    if (dialog.showMessageBoxSync(win, {
      message: 'Discard unsaved changes?', detail: 'You have an unsaved snippet or transcript.',
      buttons: ['Keep editing', 'Discard'], defaultId: 0, cancelId: 0
    }) === 1) event.preventDefault()
    else quitting = false
  })
  wc.setWindowOpenHandler(() => ({ action: 'deny' }))
  wc.on('will-navigate', event => event.preventDefault())
  wc.session.setPermissionRequestHandler((sender, permission, cb, details) => {
    cb(sender === wc && (permission === 'display-capture' ||
      (permission === 'media' && !details.mediaTypes?.includes('video'))))
  })
  wc.session.setDisplayMediaRequestHandler(selectSource)
  // Reload would drop the renderer's active MediaStreams and unsaved edits.
  wc.on('before-input-event', (event, key) => {
    if (key.key === 'F5' || ((key.control || key.meta) && key.code === 'KeyR')) event.preventDefault()
  })
  wc.session.protocol.handle('toolbox', request => {
    try {
      const url = new URL(request.url)
      const name = decodeURIComponent(url.pathname.slice(1))
      if (url.host !== 'media' || name.endsWith('.txt') || files.active(name)) throw Error()
      const file = pathToFileURL(files.resolve(name))
      return net.fetch(file.href, { headers: request.headers })
    } catch { return new Response(null, {status:404}) }
  })
  audio = computerAudio((...args) => wc.send(...args))
  secrets = secretStore(app.getPath('userData'), safeStorage)
  await secrets.load('helpdesk')
  link = helpdeskLink({ version, onChange: status => {
    // A pasted key learns its agent from welcome: keep it, so the next start says who is connected.
    if (status.agent && status.agent !== settings.helpdesk.agent)
      update({ helpdesk: { ...settings.helpdesk, agent: status.agent, name: '' } })
    wc.send('helpdesk', status)
  }, onGlossary: terms => {
    glossary = terms
    processor?.setPrompt(promptText())
  } })
  configureLink()
  clips = monitor(settings, () => { wc.send('changed'); quick.refresh() })
  if (wayland) bridge = require('./portal.cjs').portal(settings, clips.observe, message => {
    if (!bridge.status().connected) settings.paste = false
    wc.send('preferences', state())
    wc.send('portalNotice', message)
  })
  quick = picker(win, settings, clips, () => listSnippets(tree), bridge)
  editing = editors({ icon, settings: () => settings, save: bytes => files.saveImage(bytes), copy: clips.image,
    saved: () => win.isDestroyed() || wc.send('library'),
    closed: () => { if (quitting && !editing.count()) app.quit() },
    kept: () => { quitting = false } })
  connect()
  if (!smoke) {
    const createTray = () => {
      tray = new Tray(icon.resize({ width: 18, height: 18 }))
      tray.setToolTip(app.name)
      tray.on('click', () => show())
      menu()
    }
    if (nativeWayland) {
      const controller = new AbortController()
      win.once('closed', () => controller.abort())
      waitForTray(createTray, controller.signal)
    } else createTray()
    register()
    const timer = setInterval(clips.poll, 800)
    win.on('closed', () => clearInterval(timer))
    win.on('focus', clips.poll)
  }
  win.on('closed', () => {
    bridge?.stop()
    link.close()
    quick.destroy()
    audio.stop()
    endProcessor()
    tester?.stop()
    voices?.close()
    downloading?.abort()
  })
  win.on('close', event => {
    if (downloading && (quitting || !settings.background) && !wc.isCrashed() &&
        dialog.showMessageBoxSync(win, { message: 'Cancel the model download and quit?',
          buttons: ['Keep downloading', 'Quit'], defaultId: 0, cancelId: 0 }) === 0) {
      event.preventDefault()
      quitting = false
      return
    }
    if (active && !wc.isCrashed()) {
      event.preventDefault()
      choose?.(null)
      quitting = false
      show('busy')
    } else if (!quitting && settings.background) {
      event.preventDefault()
      choose?.(null)
      win.hide()
    } else if (editing.count()) {
      // Close the screenshot windows first; each one asks about unsaved work, then Toolbox quits.
      event.preventDefault()
      quitting = true
      editing.closeAll()
    }
  })
  await win.loadFile(path.join(__dirname, 'index.html'))
  if (smoke) {
    if (app.isPackaged && !await installed(cli,['--help'])) throw Error('Could not start whisper-cli')
    runtime() // Check that the platform binding and its shared library load.
    const result = await wc.executeJavaScript(`(async () => {
      await window.ready
      if (document.querySelectorAll('#snippets .row').length !== 3) throw Error('Missing snippets')
      for (const tab of document.querySelectorAll('nav button')) tab.click()
      if (document.querySelector('#settings').hidden) throw Error('Navigation failed')
      if (document.querySelectorAll('#keys button').length !== Object.keys(data.defaults).length) throw Error('Shortcut settings failed')
      for (const item of document.querySelectorAll('#settingsTabs button')) {
        item.click()
        if (document.getElementById(item.dataset.page + 'Page').hidden) throw Error('Settings navigation failed')
      }
      await applyState(api.editFolder(null, 'Work / Staff'))
      renderFolders()
      if (!$('folders').querySelector('option[value="Work / Staff"]')) throw Error('Nested folders failed')
      await api.devices()
      await applyState(api.state())
      if (!$('computeDevice').querySelector('option[value="cpu"]')) throw Error('CPU selection unavailable')
      $('computeDevice').value = 'cpu'
      $('cpuThreads').value = '1'
      $('language').value = 'no'
      await saveSettings()
      if (data.settings.computeDevice !== 'cpu' || data.settings.cpuThreads !== 1) throw Error('Hardware preferences failed')
      if (data.settings.language !== 'no') throw Error('Speech settings failed')
      for (const choice of document.querySelectorAll('[data-call]')) {
        const bytes = await api.practiceAudio(choice.dataset.call)
        const buffer = await new OfflineAudioContext(2,1,16000).decodeAudioData(bytes)
        if (buffer.numberOfChannels !== 2 || buffer.duration < 58) throw Error('Invalid practice recording')
      }
      await loadDemo()
      if (timeline.children.length !== 1) throw Error('Demo should follow playback')
      $('chapters').children[4].click()
      if (timeline.children.length !== 22) throw Error('Full transcript unavailable')
      if ((await api.sampleAudio()).byteLength < 3000000) throw Error('Wattn audio missing')
      if (callAudio.readyState < 1) await new Promise((resolve,reject) => {
        const timer = setTimeout(() => reject(Error('Could not load demo audio')), 5000)
        callAudio.onloadedmetadata = () => { clearTimeout(timer); resolve() }
      })
      if (!(callAudio.duration > 70 && callAudio.duration < 72)) throw Error('Invalid demo audio')
      openTranscript('')
    })().catch(error => String(error.stack || error))`)
    if (result) throw Error(result)
    const editor = await editing.edit(nativeImage.createFromBitmap(Buffer.alloc(180 * 120 * 4, 128), { width: 180, height: 120 }).toPNG())
    await editor.webContents.executeJavaScript("ready.then(() => $('saveImage').onclick())")
    const [saved] = files.list()
    if (!saved?.name.endsWith('.png') || !fs.statSync(files.resolve(saved.name)).size) throw Error('Screenshot roundtrip failed')
    await new Promise(resolve => { editor.once('closed', resolve); editor.close() })
    console.log('Haakony Toolbox smoke test passed')
    app.quit()
  } else if (!(process.argv.includes('--login') && settings.background)) launch(process.argv, startToken)
}

if (!app.requestSingleInstanceLock({ token: process.env.XDG_ACTIVATION_TOKEN })) app.quit()
else {
  app.on('second-instance', (_, argv, _cwd, extra) => launch(argv, extra?.token))
  app.on('activate', () => show())
  app.on('before-quit', () => { quitting = true })
  app.on('will-quit', () => globalShortcut.unregisterAll())
  app.on('window-all-closed', () => app.quit())
  app.whenReady().then(start).catch(error => {
    if (smoke) console.error(error)
    else dialog.showErrorBox('Could not open Haakony Toolbox', error.message + '\nCheck ' + app.getPath('userData'))
    app.exit(1)
  })
}
