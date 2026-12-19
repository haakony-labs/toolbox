const { app, BrowserWindow, screen, dialog } = require('electron')
const fs = require('node:fs')
const path = require('node:path')
const { execFile } = require('node:child_process')
const run = require('node:util').promisify(execFile)

const mac = process.platform === 'darwin'
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))

function login(enable) {
  if (!app.isPackaged) throw Error('Launch the packaged version to enable startup.')
  if (mac) return app.setLoginItemSettings({ openAtLogin: enable })
  const folder = path.join(app.getPath('appData'), 'autostart')
  const file = path.join(folder, 'haakony-toolbox.desktop')
  if (!enable) return fs.rmSync(file, { force: true })
  fs.mkdirSync(folder, { recursive: true })
  const exe = process.execPath.replaceAll('%', '%%').replace(/["`$\\]/g, '\\\\$&')
  fs.writeFileSync(file, '[Desktop Entry]\nType=Application\nName=Haakony Toolbox\nExec="' + exe + '" --login\n')
}

async function foreground() {
  const result = mac
    ? await run('osascript', ['-e', 'tell application "System Events" to get unix id of first process whose frontmost is true'])
    : await run('xdotool', ['getactivewindow'])
  return result.stdout.trim()
}

async function paste(target, moves) {
  await delay(240)
  if (!target || await foreground() !== target) throw Error('Focus changed. Paste the copied entry manually.')
  const back = Math.min(moves || 0, 500)
  if (mac) {
    await run('osascript', ['-e', 'tell application "System Events" to keystroke "v" using command down'])
    if (back) await run('osascript', ['-e', 'repeat ' + back + ' times', '-e', 'tell application "System Events" to key code 123', '-e', 'end repeat'])
  } else {
    const args = ['key', '--window', target, 'ctrl+v']
    if (back) args.push('key', '--window', target, '--repeat', String(back), 'Left')
    await run('xdotool', args)
  }
}

function picker(main, settings, clips, snippets, bridge) {
  let popup, target, choosing = false
  function refresh(reset = false) {
    if (!popup || popup.isDestroyed()) return
    const entries = clips.list().concat(snippets().map((s, snippet) => ({ ...s, snippet })))
    popup.webContents.send('action', { entries, reset, paste: !!target })
  }
  async function open() {
    if (popup?.isVisible()) return popup.webContents.send('action', 'next')
    if (choosing) return
    target = null
    if (settings.paste && !main.isFocused())
      target = bridge ? bridge.target() : await foreground().catch(() => null)
    if (!popup) {
      popup = new BrowserWindow({
        width: 520, height: 460, show: false, resizable: false, frame: false, alwaysOnTop: true,
        skipTaskbar: true, webPreferences: { preload: path.join(__dirname, 'preload.cjs'),
          sandbox: true, contextIsolation: true, nodeIntegration: false, partition: 'quick' }
      })
      popup.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
      popup.webContents.on('will-navigate', event => event.preventDefault())
      popup.on('blur', () => popup?.hide())
      popup.on('closed', () => { popup = null })
      await popup.loadFile(path.join(__dirname, 'picker.html'))
    }
    if (process.env.XDG_SESSION_TYPE !== 'wayland') {
      const mouse = screen.getCursorScreenPoint()
      const area = screen.getDisplayNearestPoint(mouse).workArea
      if (settings.center) popup.setPosition(Math.round(area.x + (area.width-520)/2), Math.round(area.y + (area.height-460)/2))
      else popup.setPosition(Math.max(area.x, Math.min(mouse.x, area.x + area.width - 520)),
        Math.max(area.y, Math.min(mouse.y, area.y + area.height - 460)))
    }
    refresh(true)
    popup.show()
    popup.focus()
    await clips.poll()
  }
  return {
    refresh, open,
    owns: sender => popup && sender === popup.webContents.mainFrame,
    dismiss: () => popup?.hide(),
    destroy: () => popup?.destroy(),
    async pick(id, index) {
      if (choosing || !popup?.isFocused()) return
      choosing = true
      try {
        const back = id ? await clips.copy(id) : await clips.snippet(snippets()[index].text)
        popup.hide()
        if (target && settings.paste) {
          try {
            if (bridge) {
              await delay(240)
              if (BrowserWindow.getFocusedWindow()) throw Error('Focus is still on Toolbox. Press Ctrl+V in the destination.')
              bridge.paste(target, back)
            } else await paste(target, back)
          } catch (err) { dialog.showErrorBox('Copied to clipboard', err.message) }
        }
      } finally { choosing = false }
    }
  }
}
module.exports = { login, picker }
