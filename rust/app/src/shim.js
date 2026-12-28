// window.toolbox for the Tauri build: the same calls and events preload.cjs gives the Electron
// build, so the screens in desktop/app run unchanged. The lists match preload.cjs (see channels.rs).
(() => {
  const internals = () => window.__TAURI_INTERNALS__
  // Typed arrays and buffers go over as plain arrays of numbers.
  const plain = value => ArrayBuffer.isView(value) ? Array.from(value)
    : value instanceof ArrayBuffer ? Array.from(new Uint8Array(value)) : value
  const calls = [
    'windowKeys', 'waylandSession', 'quick', 'pick', 'dismiss', 'readText', 'readImage', 'copyFile',
    'reveal', 'trash', 'saveAs', 'chooseFolder', 'startSound', 'stopSound', 'tools', 'devices', 'testDevice',
    'cancelDeviceTest', 'download', 'cancelDownload', 'clearSpeech', 'forgetModel', 'beginAudio',
    'appendAudio', 'startText', 'addLine', 'splitText', 'finishText', 'state', 'settings', 'history',
    'remove', 'clear', 'copy', 'snippet', 'edit', 'editFolder', 'sources', 'show', 'minimize', 'activity',
    'saveImage', 'copyImage', 'begin', 'append', 'end', 'list', 'open', 'folder', 'convert', 'model',
    'speech', 'identify', 'cancelDraft', 'replaceTranscript', 'saveText', 'copyText', 'practiceAudio',
    'sampleCall', 'sampleAudio', 'quit', 'phoneDevices', 'setPhone', 'helpdeskConfig', 'helpdeskToken',
    'helpdeskTest', 'helpdeskOpen', 'helpdesk', 'helpdeskConnect', 'helpdeskCancel'
  ]
  const events = [
    'action', 'choices', 'changed', 'progress', 'sound', 'soundError', 'speechWarning', 'cpuFallback',
    'portalNotice', 'preferences', 'helpdesk', 'helpdeskPairing'
  ]
  // Only in this build: sound is captured in Rust and phrases arrive by reference.
  const native = ['audioDevices', 'listenStart', 'listenFlush', 'listenRecord', 'screenSources', 'grabScreen', 'shot', 'snip', 'editCapture', 'editorImage', 'editorReady', 'editorClose', 'pauseShortcuts', 'helpdeskRefresh', 'helpdeskPairPage', 'benchmark',
    'startRecording', 'pauseRecording', 'stopRecording', 'speechRoute', 'helpdeskDemo', 'unsaved', 'typing', 'leave', 'checkUpdate', 'answerUpdate']
  // These answer with bytes; readImage gives a Uint8Array as Electron's Buffer did.
  const bytes = { practiceAudio: buffer => buffer, sampleAudio: buffer => buffer, readImage: buffer => new Uint8Array(buffer), grabScreen: buffer => new Uint8Array(buffer), editorImage: buffer => buffer }
  // These send a picture as the bytes it is, not as numbers in JSON.
  const pictures = ['saveImage', 'saveAs', 'copyImage']
  const failed = error => { throw Error(typeof error === 'string' ? error : error?.message || String(error)) }
  const api = { native: true, mediaBase: /Windows/.test(navigator.userAgent) ? 'http://toolbox.localhost/media/' : 'toolbox://media/' }
  for (const channel of [...calls, ...native])
    api[channel] = pictures.includes(channel) ? png => internals().invoke('ipc_put', png, { headers: { channel } }).catch(failed)
      : channel in bytes
      ? (...args) => internals().invoke('ipc_bytes', { channel, args: args.map(plain) }).then(bytes[channel], failed)
      : (...args) => internals().invoke('ipc', { channel, args: args.map(plain) }).catch(failed)
  for (const channel of [...events, 'phrase', 'recordingEnded', 'speechRoute', 'helpdeskDemo', 'benchmarkProgress', 'library', 'updateProgress'])
    api[channel + 'Event'] = fn => internals().invoke('plugin:event|listen', {
      event: channel, target: { kind: 'WebviewWindow', label: internals().metadata.currentWebview.label },
      handler: internals().transformCallback(event => fn(event.payload))
    })
  Object.defineProperty(window, 'toolbox', { value: Object.freeze(api) })
})()
