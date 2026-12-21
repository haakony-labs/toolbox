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
  const api = {}
  for (const channel of calls)
    api[channel] = (...args) => internals().invoke('ipc', { channel, args: args.map(plain) })
      .catch(error => { throw Error(typeof error === 'string' ? error : error?.message || String(error)) })
  for (const channel of events)
    api[channel + 'Event'] = fn => internals().invoke('plugin:event|listen', {
      event: channel, target: { kind: 'Any' },
      handler: internals().transformCallback(event => fn(event.payload))
    })
  Object.defineProperty(window, 'toolbox', { value: Object.freeze(api) })
})()
