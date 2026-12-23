//! The quick picker (picker.html), pasting into the app that was in front, and the global
//! shortcuts: a port of picker() and paste() in desktop.cjs and register() in main.cjs.

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use serde_json::{Value, json};
use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};

use crate::toolbox::Toolbox;

const WIDTH: f64 = 520.0;
const HEIGHT: f64 = 460.0;

#[derive(Default)]
pub struct Quick {
    /// The window to paste into, when the picker was opened over another app.
    target: std::sync::Mutex<Option<String>>,
    choosing: AtomicBool,
    /// Whether the picker has had focus since it opened: only then does losing it close it.
    pub focused: AtomicBool,
}

fn picker(app: &AppHandle) -> Option<WebviewWindow> {
    app.get_webview_window("picker")
}

/// Sends the copies and snippets to the picker.
pub fn refresh(app: &AppHandle, toolbox: &Toolbox, reset: bool) {
    let Some(window) = picker(app) else { return };
    let mut entries = toolbox.clips.list().as_array().cloned().unwrap_or_default();
    let tree = toolbox.tree.lock().unwrap().clone();
    for (index, mut snippet) in crate::snippets::list_snippets(&tree).into_iter().enumerate() {
        snippet["snippet"] = json!(index);
        entries.push(snippet);
    }
    let paste = toolbox.quick.target.lock().unwrap().is_some();
    let _ = window.emit_to("picker", "action", json!({ "entries": entries, "reset": reset, "paste": paste }));
}

pub async fn open(app: &AppHandle, toolbox: &Arc<Toolbox>) -> Result<(), String> {
    if let Some(window) = picker(app)
        && window.is_visible().unwrap_or(false)
    {
        let _ = window.emit_to("picker", "action", "next");
        return Ok(());
    }
    if toolbox.quick.choosing.load(Ordering::SeqCst) {
        return Ok(());
    }
    let main_focused = app.get_webview_window("main").and_then(|w| w.is_focused().ok()).unwrap_or(false);
    let paste = toolbox.setting("paste").as_bool().unwrap_or(false);
    let target = if !paste || main_focused {
        None
    } else if toolbox.wayland {
        toolbox.portal.target().then(|| PORTAL.to_string())
    } else {
        tauri::async_runtime::spawn_blocking(foreground).await.ok().flatten()
    };
    *toolbox.quick.target.lock().unwrap() = target;
    let window = match picker(app) {
        Some(window) => window,
        None => WebviewWindowBuilder::new(app, "picker", WebviewUrl::App("picker.html".into()))
            .title("Quick picker")
            .background_throttling(tauri::utils::config::BackgroundThrottlingPolicy::Disabled)
            .inner_size(WIDTH, HEIGHT)
            .resizable(false)
            .decorations(false)
            .always_on_top(true)
            .skip_taskbar(true)
            .visible(false)
            .initialization_script(crate::SHIM)
            .on_page_load(|window, payload| {
                // The first entries go out once picker.js listens; later opens send them at once.
                if payload.event() == tauri::webview::PageLoadEvent::Finished {
                    let app = window.app_handle().clone();
                    tauri::async_runtime::spawn(async move {
                        tokio::time::sleep(Duration::from_millis(200)).await;
                        if let Some(toolbox) = app.try_state::<Arc<Toolbox>>() {
                            refresh(&app, &toolbox, true);
                        }
                    });
                }
            })
            .build()
            .map_err(|e| e.to_string())?,
    };
    if !toolbox.wayland {
        place(app, &window, toolbox.setting("center").as_bool().unwrap_or(false));
    }
    refresh(app, toolbox, true);
    toolbox.quick.focused.store(false, Ordering::SeqCst);
    let _ = window.show();
    let _ = window.set_focus();
    if toolbox.clips.poll(&toolbox.keep()) {
        let _ = app.emit("changed", ());
        refresh(app, toolbox, false);
    }
    Ok(())
}

/// At the mouse pointer, kept on its screen, or centred on that screen.
fn place(app: &AppHandle, window: &WebviewWindow, center: bool) {
    let Ok(mouse) = app.cursor_position() else { return };
    let Ok(Some(monitor)) = window.monitor_from_point(mouse.x, mouse.y) else { return };
    let scale = monitor.scale_factor();
    let area = monitor.work_area();
    let (x0, y0) = (area.position.x as f64, area.position.y as f64);
    let (w, h) = (area.size.width as f64, area.size.height as f64);
    let (pw, ph) = (WIDTH * scale, HEIGHT * scale);
    let (x, y) = if center {
        (x0 + (w - pw) / 2.0, y0 + (h - ph) / 2.0)
    } else {
        (mouse.x.min(x0 + w - pw).max(x0), mouse.y.min(y0 + h - ph).max(y0))
    };
    let _ = window.set_position(tauri::PhysicalPosition::new(x.round() as i32, y.round() as i32));
}

pub fn dismiss(app: &AppHandle) {
    if let Some(window) = picker(app) {
        let _ = window.hide();
    }
}

/// Copies the chosen entry and pastes it where the picker was opened.
pub async fn pick(app: &AppHandle, toolbox: &Arc<Toolbox>, id: String, index: Option<usize>) -> Result<Value, String> {
    let Some(window) = picker(app) else { return Ok(Value::Null) };
    if !window.is_focused().unwrap_or(false) || toolbox.quick.choosing.swap(true, Ordering::SeqCst) {
        return Ok(Value::Null);
    }
    let result = async {
        let keep = toolbox.keep();
        let back = if id.is_empty() {
            let tree = toolbox.tree.lock().unwrap().clone();
            let text = index
                .and_then(|i| crate::snippets::list_snippets(&tree).get(i).cloned())
                .and_then(|s| s["text"].as_str().map(str::to_string))
                .ok_or("This snippet is no longer available.")?;
            let toolbox = toolbox.clone();
            tauri::async_runtime::spawn_blocking(move || toolbox.clips.snippet(&text, &keep)).await.map_err(|e| e.to_string())??
        } else {
            let toolbox = toolbox.clone();
            tauri::async_runtime::spawn_blocking(move || toolbox.clips.copy(&id, &keep).map(|_| 0)).await.map_err(|e| e.to_string())??
        };
        let _ = app.emit("changed", ());
        let _ = window.hide();
        let target = toolbox.quick.target.lock().unwrap().clone();
        if let Some(target) = target.filter(|_| toolbox.setting("paste").as_bool().unwrap_or(false)) {
            let pasted = if target == PORTAL {
                tokio::time::sleep(Duration::from_millis(240)).await;
                let focused = app.webview_windows().values().any(|w| w.is_focused().unwrap_or(false));
                if focused { Err("Focus is still on Toolbox. Press Ctrl+V in the destination.".to_string()) } else { toolbox.portal.paste(back) }
            } else {
                tauri::async_runtime::spawn_blocking(move || paste(&target, back)).await.map_err(|e| e.to_string())?
            };
            if let Err(message) = pasted {
                use tauri_plugin_dialog::DialogExt;
                app.dialog().message(message).title("Copied to clipboard").show(|_| {});
            }
        }
        Ok::<_, String>(Value::Null)
    }
    .await;
    toolbox.quick.choosing.store(false, Ordering::SeqCst);
    result
}

/// The paste target on Wayland: the portal's keyboard, not a window.
const PORTAL: &str = "portal";

fn run(program: &str, args: &[&str]) -> Result<String, String> {
    let out = std::process::Command::new(program).args(args).output().map_err(|e| format!("{program}: {e}"))?;
    if !out.status.success() {
        return Err(String::from_utf8_lossy(&out.stderr).trim().to_string());
    }
    Ok(String::from_utf8_lossy(&out.stdout).trim().to_string())
}

/// The window in front, as a string that paste() compares.
#[cfg(target_os = "linux")]
pub fn foreground() -> Option<String> {
    run("xdotool", &["getactivewindow"]).ok().filter(|s| !s.is_empty())
}

#[cfg(target_os = "macos")]
pub fn foreground() -> Option<String> {
    run("osascript", &["-e", "tell application \"System Events\" to get unix id of first process whose frontmost is true"]).ok()
}

#[cfg(windows)]
pub fn foreground() -> Option<String> {
    // SAFETY: no arguments; returns the foreground window handle or null.
    let window = unsafe { windows_sys::Win32::UI::WindowsAndMessaging::GetForegroundWindow() };
    (!window.is_null()).then(|| (window as usize).to_string())
}

fn paste(target: &str, back: usize) -> Result<(), String> {
    std::thread::sleep(Duration::from_millis(240));
    if foreground().as_deref() != Some(target) {
        return Err("Focus changed. Paste the copied entry manually.".into());
    }
    let back = back.min(500);
    keys(target, back)
}

/// Keys go to the focused window, which paste() has just checked is the target: GTK and many
/// other toolkits ignore keys sent to a window directly (xdotool --window uses XSendEvent).
#[cfg(target_os = "linux")]
fn keys(_target: &str, back: usize) -> Result<(), String> {
    let back = back.to_string();
    let mut args = vec!["key", "--clearmodifiers", "ctrl+v"];
    if back != "0" {
        args.extend(["key", "--clearmodifiers", "--repeat", &back, "Left"]);
    }
    run("xdotool", &args).map(|_| ())
}

#[cfg(target_os = "macos")]
fn keys(_target: &str, back: usize) -> Result<(), String> {
    run("osascript", &["-e", "tell application \"System Events\" to keystroke \"v\" using command down"])?;
    if back > 0 {
        let repeat = format!("repeat {back} times");
        run("osascript", &["-e", &repeat, "-e", "tell application \"System Events\" to key code 123", "-e", "end repeat"])?;
    }
    Ok(())
}

#[cfg(windows)]
fn keys(_target: &str, back: usize) -> Result<(), String> {
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        INPUT, INPUT_0, INPUT_KEYBOARD, KEYBDINPUT, KEYEVENTF_KEYUP, SendInput, VIRTUAL_KEY, VK_CONTROL, VK_LEFT,
    };
    let key = |vk: VIRTUAL_KEY, up: bool| INPUT {
        r#type: INPUT_KEYBOARD,
        Anonymous: INPUT_0 { ki: KEYBDINPUT { wVk: vk, wScan: 0, dwFlags: if up { KEYEVENTF_KEYUP } else { 0 }, time: 0, dwExtraInfo: 0 } },
    };
    let mut inputs = vec![key(VK_CONTROL, false), key(b'V' as VIRTUAL_KEY, false), key(b'V' as VIRTUAL_KEY, true), key(VK_CONTROL, true)];
    for _ in 0..back {
        inputs.push(key(VK_LEFT, false));
        inputs.push(key(VK_LEFT, true));
    }
    // SAFETY: a valid slice of keyboard inputs with the right element size.
    let sent = unsafe { SendInput(inputs.len() as u32, inputs.as_ptr(), std::mem::size_of::<INPUT>() as i32) };
    if sent as usize != inputs.len() {
        return Err("Windows blocked the paste. Press Ctrl+V in the destination.".into());
    }
    Ok(())
}

/// Registers the enabled global shortcuts. Which got their keys is in `toolbox.bound`, why the
/// others did not in `toolbox.unavailable`.
pub fn register(app: &AppHandle, toolbox: &Arc<Toolbox>) {
    let settings = toolbox.settings();
    let on = settings.get("shortcuts").and_then(Value::as_bool).unwrap_or(false) && !toolbox.testing;
    let keys = settings.get("keys").and_then(Value::as_object).cloned().unwrap_or_default();
    let enabled = settings.get("enabled").cloned().unwrap_or_default();
    let wanted: Vec<(String, String)> = keys
        .into_iter()
        .filter(|(action, _)| on && enabled[action].as_bool().unwrap_or(false))
        .filter_map(|(action, key)| Some((action, key.as_str()?.to_string())))
        .collect();
    // On Wayland only the desktop itself sees keys pressed in other apps. The plugin below would
    // register them through XWayland without an error and then never hear them.
    #[cfg(target_os = "linux")]
    if toolbox.wayland {
        let wanted = wanted.into_iter().map(|(action, keys)| crate::wayland::Wanted { action, keys }).collect();
        return crate::wayland::shortcuts(app, toolbox, wanted);
    }
    use tauri_plugin_global_shortcut::{GlobalShortcutExt, Shortcut};
    let shortcuts = app.global_shortcut();
    let _ = shortcuts.unregister_all();
    let mut bound = toolbox.bound.lock().unwrap();
    bound.clear();
    let mut unavailable = toolbox.unavailable.lock().unwrap();
    unavailable.clear();
    for (action, key) in wanted {
        let Ok(shortcut) = key.parse::<Shortcut>() else {
            crate::applog::write(&format!("Shortcut {key} for {action} is not supported here."));
            unavailable.insert(action, json!("Not supported here"));
            continue;
        };
        match shortcuts.register(shortcut) {
            Ok(()) => {
                bound.insert(shortcut.id(), action);
            }
            Err(error) => {
                // Usually another app (or another copy of Toolbox) holds the same keys.
                crate::applog::write(&format!("Shortcut {key} for {action} could not be registered: {error}"));
                unavailable.insert(action, json!("In use by another app"));
            }
        }
    }
}

/// Lets go of the shortcuts while the settings page records one; `register` takes them back.
pub fn pause(app: &AppHandle, toolbox: &Toolbox) {
    #[cfg(target_os = "linux")]
    if toolbox.wayland {
        return crate::wayland::pause();
    }
    use tauri_plugin_global_shortcut::GlobalShortcutExt;
    let _ = toolbox;
    let _ = app.global_shortcut().unregister_all();
}

/// A shortcut from the global-shortcut plugin was pressed.
pub fn pressed(app: &AppHandle, id: u32) {
    let Some(toolbox) = app.try_state::<Arc<Toolbox>>() else { return };
    let action = toolbox.bound.lock().unwrap().get(&id).cloned();
    if let Some(action) = action {
        act(app, &action, None);
    }
}

/// The actions the desktop file and a second start can ask for, as `--clipboard` and so on.
pub const ACTIONS: [&str; 5] = ["clipboard", "screenshot", "screenshotDelay", "record", "transcribe"];

/// The action among a command line's arguments.
pub fn asked(args: &[String]) -> Option<&'static str> {
    ACTIONS.into_iter().find(|action| args.iter().any(|a| a.strip_prefix("--") == Some(*action)))
}

/// Does what a shortcut, the tray or a desktop action asks for: the picker for the clipboard, the
/// capture overlay for a screenshot, otherwise the main window. `token` is the desktop's leave to
/// take the keyboard (Wayland).
pub fn act(app: &AppHandle, action: &str, token: Option<String>) {
    let Some(toolbox) = app.try_state::<Arc<Toolbox>>() else { return };
    let (app, toolbox, action) = (app.clone(), toolbox.inner().clone(), action.to_string());
    tauri::async_runtime::spawn(async move {
        if let "screenshot" | "screenshotDelay" = action.as_str() {
            if let Err(error) = crate::snip::shot(&app, action == "screenshotDelay", token).await {
                use tauri_plugin_dialog::DialogExt;
                crate::applog::write(&format!("screenshot failed: {error}"));
                app.dialog().message(error).title("Screenshot").kind(tauri_plugin_dialog::MessageDialogKind::Error).show(|_| {});
            }
            return;
        }
        #[cfg(target_os = "linux")]
        crate::wayland::activate(&app, token).await;
        #[cfg(not(target_os = "linux"))]
        let _ = token;
        if action == "clipboard" {
            if let Err(error) = open(&app, &toolbox).await {
                eprintln!("Quick picker: {error}");
            }
        } else if action == "nextWindow" || action == "previousWindow" {
            let minimized = toolbox.setting("minimized").as_bool().unwrap_or(true);
            let reverse = action == "previousWindow";
            let switcher = toolbox.clone();
            let done = tauri::async_runtime::spawn_blocking(move || switcher.switcher.switch(reverse, minimized)).await;
            if let Ok(Err(error)) = done {
                use tauri_plugin_dialog::DialogExt;
                let help = if cfg!(target_os = "macos") {
                    "Check Accessibility and Automation access."
                } else if cfg!(windows) {
                    "Windows did not allow it."
                } else {
                    "Install xprop and xdotool for X11."
                };
                eprintln!("Window switching: {error}");
                app.dialog()
                    .message(help)
                    .title("Window switching unavailable")
                    .kind(tauri_plugin_dialog::MessageDialogKind::Error)
                    .show(|_| {});
            }
        } else if let Some(window) = app.get_webview_window("main") {
            crate::show(&window, Some(&action));
        }
    });
}
