const { contextBridge, ipcRenderer } = require('electron')

const api = {}
for (const channel of ['image', 'state', 'saveImage', 'saveAs', 'copyImage', 'close'])
  api[channel] = (...args) => ipcRenderer.invoke('editor:' + channel, ...args)
api.actionEvent = fn => ipcRenderer.on('action', (_, data) => fn(data))
contextBridge.exposeInMainWorld('toolbox', api)
