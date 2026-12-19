const { execFile } = require('node:child_process')
const run = require('node:util').promisify(execFile)
const command = async (tool, ...args) => (await run(tool,args,{timeout:4000})).stdout.trim()

function configureWayland(commandLine) {
  const features = new Set(commandLine.getSwitchValue('enable-features').split(',').filter(Boolean))
  features.add('GlobalShortcutsPortal')
  commandLine.appendSwitch('enable-features', [...features].join(','))
  const native = ['', 'auto', 'wayland'].includes(commandLine.getSwitchValue('ozone-platform'))
  // Chromium 156 probes Vulkan for WebGPU even when the compositor uses GL.
  if (native && !commandLine.hasSwitch('use-webgpu-adapter'))
    commandLine.appendSwitch('use-webgpu-adapter', 'opengles')
  return native
}

// On Wayland, Electron falls back to an unusable GTK status icon if no
// StatusNotifierWatcher exists. Give the shell time to start at login.
function waitForTray(create, signal, exec = execFile) {
  exec('gdbus', ['wait', '--session', '--timeout', '10', 'org.kde.StatusNotifierWatcher'],
    { signal }, error => {
      // Portable builds may lack gdbus. Let Electron try its own detection there.
      if (!signal.aborted && (!error || error.code === 'ENOENT')) create()
    })
}

// GNOME handles Alt release, grouping, MRU and restoring minimized windows itself.
// Preserve the user's bindings. Add or remove only the explicitly requested pair.
const schema = 'org.gnome.desktop.wm.keybindings'
const shortcuts = { 'switch-group':'<Alt>F6', 'switch-group-backward':'<Shift><Alt>F6' }
async function gnomeBindings(change, exec = command) {
  const entries = []
  for (const [name, accelerator] of Object.entries(shortcuts)) {
    const raw = await exec('gsettings','get',schema,name)
    if (!/^(?:@as )?\[(?:'[a-zA-Z_0-9<>+.-]+'(?:, )?)*\]$/.test(raw))
      throw Error('Edit this shortcut in GNOME keyboard settings.')
    const before = JSON.parse(raw.replace(/^@as /,'').replaceAll("'",'"'))
    const has = before.includes(accelerator)
    const after = change ? [...new Set([...before, accelerator])] : before.filter(x => x !== accelerator)
    entries.push({name, before, after, has})
  }
  const count = entries.filter(e => e.has).length
  if (change === undefined) return { enabled: count === 2, mixed: count === 1, keys: entries[0].before }
  if (count === 1) throw Error('This shortcut is already customized. Use GNOME keyboard settings.')
  if (change === (count === 2)) return
  const set = (entry, value) => exec('gsettings','set',schema,entry.name,JSON.stringify(value))
  await set(entries[0],entries[0].after)
  try { await set(entries[1],entries[1].after) }
  catch (err) { await set(entries[0],entries[0].before); throw err }
}

// After each activation the chosen window moves to the front. Advancing the
// index on repeat presses visits each of the original MRU entries exactly once.
function switcher(mac, exec = command, now = Date.now) {
  let when = 0, previous, index = 1, busy = false
  function position(app, reverse) {
    const time = now()
    index = !reverse && app === previous && time - when < 1100 ? index + 1 : 1
    previous = reverse ? undefined : app
    when = time
    return reverse ? -1 : index
  }
  async function apple(reverse, minimized) {
    const pid = await exec('osascript','-e','tell application "System Events" to get unix id of first process whose frontmost is true')
    if (!/^\d+$/.test(pid)) return
    const i = position(pid, reverse)
    const source = [
      'tell application "System Events"',
      'set frontApp to first application process whose frontmost is true',
      'if unix id of frontApp is not ' + pid + ' then return',
      'tell frontApp',
      'set candidates to {}',
      'repeat with win in windows',
      'try',
      'if subrole of win is "AXStandardWindow" then',
      minimized ? 'set end of candidates to contents of win' :
        'if not (value of attribute "AXMinimized" of win) then set end of candidates to contents of win',
      'end if', 'end try', 'end repeat',
      'set n to count of candidates', 'if n < 2 then return',
      'set chosen to ' + (i < 0 ? 'n' : String(i + 1)),
      'if chosen > n then set chosen to n', 'set targetWindow to item chosen of candidates',
      'try', 'set value of attribute "AXMinimized" of targetWindow to false', 'end try',
      'perform action "AXRaise" of targetWindow', 'end tell', 'end tell'
    ].join('\n')
    await exec('osascript','-e',source)
  }
  async function x11(reverse, minimized) {
    const root = await exec('xprop','-root','_NET_ACTIVE_WINDOW','_NET_CLIENT_LIST_STACKING')
    const [active, stack] = root.split('\n').map(line => line.match(/0x[0-9a-f]+/ig) || [])
    const focused = active[0]
    if (!focused || !stack?.includes(focused)) return
    const windows = await Promise.all(stack.reverse().map(async id => {
      try {
        const props = await exec('xprop','-id',id,'WM_CLASS','_NET_WM_WINDOW_TYPE','_NET_WM_STATE')
        const app = props.match(/WM_CLASS[^\n]+, "([^"]+)"/)?.[1]
        if (app && props.includes('_NET_WM_WINDOW_TYPE_NORMAL') &&
          !props.includes('_NET_WM_STATE_SKIP_TASKBAR') && (minimized || !props.includes('_NET_WM_STATE_HIDDEN'))) return {id,app}
      } catch { /* window closed */ }
    }))
    const app = windows.find(w => w?.id === focused)?.app
    if (!app) return
    const matches = windows.filter(w => w?.app === app && w.id !== focused)
    if (!matches.length) return
    const i = position(app, reverse)
    const target = matches.at(i < 0 ? -1 : Math.min(i,matches.length)-1)
    const check = await exec('xprop','-root','_NET_ACTIVE_WINDOW')
    if (check.match(/0x[0-9a-f]+/i)?.[0] === focused) await exec('xdotool','windowactivate',target.id)
  }
  return async (reverse, minimized) => {
    if (busy) return
    busy = true
    try { await (mac ? apple : x11)(reverse, minimized) }
    finally { busy = false }
  }
}
module.exports = { switcher, gnomeBindings, configureWayland, waitForTray }
