// Screenshot editor windows: every screenshot opens in a window of its own, as on Windows.
const fs = require('node:fs')
const path = require('node:path')
const { BrowserWindow, dialog, ipcMain, nativeImage, screen } = require('electron')

function editors({ icon, settings, save, copy, saved, closed, kept }) {
  const open = new Map()

  function owner(event) {
    const entry = open.get(event.sender.id)
    if (!entry || event.senderFrame !== event.sender.mainFrame) throw Error('Unexpected sender')
    return entry
  }
  const handle = (name, fn) => ipcMain.handle('editor:' + name, (event, ...args) => fn(owner(event), ...args))
  handle('image', entry => entry.image)
  handle('state', () => ({ settings: { autoSave: !!settings().autoSave } }))
  handle('saveImage', async (_, bytes) => {
    const name = await save(Buffer.from(bytes))
    saved()
    return name
  })
  handle('copyImage', (_, bytes) => copy(bytes))
  handle('saveAs', async (entry, bytes) => {
    const result = await dialog.showSaveDialog(entry.win, { defaultPath: 'Screenshot.png',
      filters: [{ name: 'PNG', extensions: ['png'] }, { name: 'JPEG', extensions: ['jpg', 'jpeg'] }] })
    if (result.canceled) return false
    const image = nativeImage.createFromBuffer(Buffer.from(bytes))
    await fs.promises.writeFile(result.filePath, /[.]jpe?g$/i.test(result.filePath) ? image.toJPEG(94) : image.toPNG(), { mode: 0o600 })
    return true
  })
  // The page answers a close request after asking about, or auto-saving, an unsaved screenshot.
  handle('close', (entry, close) => {
    if (!close) return kept()
    entry.closing = true
    entry.win.close()
  })

  function edit(bytes) {
    const image = Buffer.from(bytes)
    const { width, height } = nativeImage.createFromBuffer(image).getSize()
    const area = screen.getDisplayNearestPoint(screen.getCursorScreenPoint()).workArea
    const fit = (size, extra, min, max) => Math.round(Math.max(min, Math.min(size + extra, max)))
    const win = new BrowserWindow({
      width: fit(width, 48, 760, area.width * 0.9), height: fit(height, 150, 460, area.height * 0.9),
      minWidth: 560, minHeight: 360, show: false, icon, autoHideMenuBar: true, title: 'Screenshot - Haakony Toolbox',
      webPreferences: { preload: path.join(__dirname, 'editor-preload.cjs'), sandbox: true, contextIsolation: true,
        nodeIntegration: false, partition: 'toolbox' }
    })
    const wc = win.webContents
    const entry = { win, image, closing: false }
    open.set(wc.id, entry)
    wc.setWindowOpenHandler(() => ({ action: 'deny' }))
    wc.on('will-navigate', event => event.preventDefault())
    win.on('close', event => {
      if (entry.closing || wc.isCrashed()) return
      event.preventDefault()
      wc.send('action', 'close')
    })
    win.on('closed', () => {
      open.delete(wc.id)
      closed()
    })
    win.once('ready-to-show', () => {
      win.show()
      win.focus()
    })
    return win.loadFile(path.join(__dirname, 'editor.html')).then(() => win)
  }

  return {
    edit,
    count: () => open.size,
    closeAll: () => { for (const { win } of open.values()) win.close() }
  }
}

module.exports = { editors }
