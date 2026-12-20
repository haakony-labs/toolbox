const { contextBridge, ipcRenderer } = require('electron')

const api = {}
for (const channel of [
  'windowKeys', 'waylandSession', 'quick', 'pick', 'dismiss', 'readText', 'readImage', 'copyFile', 'reveal', 'trash', 'chooseFolder',
  'startSound', 'stopSound', 'tools', 'devices', 'testDevice', 'cancelDeviceTest', 'download', 'cancelDownload', 'clearSpeech', 'forgetModel',
  'beginAudio', 'appendAudio', 'startText', 'addLine', 'splitText', 'finishText',
  'state', 'settings', 'history', 'remove', 'clear', 'copy', 'snippet', 'edit', 'editFolder', 'sources', 'show', 'minimize',
  'activity', 'copyImage', 'begin', 'append', 'end', 'list', 'open', 'folder', 'convert',
  'model', 'speech', 'identify', 'cancelDraft', 'replaceTranscript', 'saveText', 'copyText', 'practiceAudio', 'sampleCall', 'sampleAudio', 'quit',
  'phoneDevices', 'setPhone', 'helpdeskConfig', 'helpdeskToken', 'helpdeskTest', 'helpdeskOpen', 'helpdesk',
  'helpdeskConnect', 'helpdeskCancel', 'snip', 'editImage'
]) api[channel] = (...args) => ipcRenderer.invoke(channel, ...args)

for (const channel of ['action', 'choices', 'changed', 'progress', 'sound', 'soundError', 'speechWarning', 'cpuFallback', 'portalNotice', 'preferences', 'helpdesk', 'helpdeskPairing', 'library'])
  api[channel + 'Event'] = fn => ipcRenderer.on(channel, (_, data) => fn(data))
contextBridge.exposeInMainWorld('toolbox', api)
