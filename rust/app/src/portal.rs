//! The opt-in Wayland clipboard session, a port of portal.cjs. GNOME has no clipboard protocol a
//! background app may read, so with the user's OK the XDG RemoteDesktop portal gives clipboard
//! access (and, if allowed, a keyboard to paste with). desktop/portal.py talks to the portal, the
//! same helper the Electron build runs; this side picks what to read and records it.

use std::io::{BufRead, BufReader, Write};
use std::path::PathBuf;
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use base64::Engine;
use serde_json::{Value, json};
use tauri::{AppHandle, Emitter, Manager};

use crate::clips::{Keep, is_private};
use crate::toolbox::Toolbox;

const FILE_TYPES: [&str; 2] = ["text/uri-list", "x-special/gnome-copied-files"];

/// The type to read for a copy, as `format` in portal.cjs; None when it isn't kept.
pub fn format(types: &[String], keep: &Keep) -> Option<String> {
    if !keep.history || is_private(types) {
        return None;
    }
    if let Some(files) = types.iter().find(|t| FILE_TYPES.contains(&t.as_str())) {
        return keep.files.then(|| files.clone());
    }
    if types.iter().any(|t| t == "image/png") {
        return keep.images.then(|| "image/png".to_string());
    }
    types
        .iter()
        .find(|t| t.eq_ignore_ascii_case("text/plain") || t.eq_ignore_ascii_case("text/plain;charset=utf-8"))
        .or_else(|| types.iter().find(|t| *t == "UTF8_STRING"))
        .cloned()
}

struct Session {
    child: Child,
    stdin: ChildStdin,
    generation: u64,
}

#[derive(Default)]
pub struct Bridge {
    session: Mutex<Option<Session>>,
    generation: AtomicU64,
    ready: AtomicBool,
    keyboard: AtomicBool,
}

fn helper() -> Option<PathBuf> {
    let bundled = std::env::current_exe().ok().and_then(|exe| {
        let dir = exe.parent()?;
        [dir.join("portal.py"), dir.join("../lib/haakony-toolbox/portal.py")].into_iter().find(|p| p.is_file())
    });
    bundled.or_else(|| {
        let source = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../desktop/portal.py");
        source.is_file().then_some(source)
    })
}

impl Bridge {
    pub fn status(&self) -> Value {
        let running = self.session.lock().unwrap().is_some();
        let ready = self.ready.load(Ordering::SeqCst);
        json!({ "connected": ready, "pending": running && !ready, "keyboard": self.keyboard.load(Ordering::SeqCst) })
    }

    /// Whether paste can go through the portal's keyboard.
    pub fn target(&self) -> bool {
        self.keyboard.load(Ordering::SeqCst) && self.session.lock().unwrap().is_some()
    }

    pub fn stop(&self) {
        if let Some(mut session) = self.session.lock().unwrap().take() {
            let _ = session.child.kill();
            let _ = session.child.wait();
        }
        self.generation.fetch_add(1, Ordering::SeqCst);
        self.ready.store(false, Ordering::SeqCst);
        self.keyboard.store(false, Ordering::SeqCst);
    }

    fn send(&self, message: &Value) {
        if let Some(session) = self.session.lock().unwrap().as_mut() {
            let _ = writeln!(session.stdin, "{message}");
        }
    }

    pub fn paste(&self, back: usize) -> Result<(), String> {
        if !self.target() {
            return Err("Wayland access ended. Press Ctrl+V.".into());
        }
        self.send(&json!({ "paste": back }));
        Ok(())
    }

    pub fn start(&self, app: &AppHandle, toolbox: &Arc<Toolbox>) -> Result<(), String> {
        self.stop();
        if !toolbox.keep().history {
            return Err("Enable clipboard history first.".into());
        }
        let script = helper().ok_or("The Wayland clipboard helper is missing.")?;
        // The system Python, which has the GTK bindings (TOOLBOX_PORTAL_PYTHON for tests).
        let python = std::env::var_os("TOOLBOX_PORTAL_PYTHON").unwrap_or_else(|| "/usr/bin/python3".into());
        let mut child = Command::new(python)
            .arg("-I")
            .arg("-u")
            .arg(&script)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|e| format!("Could not start the Wayland clipboard helper: {e}"))?;
        let stdin = child.stdin.take().ok_or("No helper input.")?;
        let stdout = child.stdout.take().ok_or("No helper output.")?;
        let generation = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        *self.session.lock().unwrap() = Some(Session { child, stdin, generation });
        let (app, toolbox) = (app.clone(), toolbox.clone());
        std::thread::Builder::new()
            .name("wayland-portal".into())
            .spawn(move || read(app, toolbox, stdout, generation))
            .map_err(|e| e.to_string())?;
        Ok(())
    }

    fn current(&self, generation: u64) -> bool {
        self.session.lock().unwrap().as_ref().is_some_and(|s| s.generation == generation)
    }
}

/// Tells the screens: the new state, then the notice.
fn changed(app: &AppHandle, toolbox: &Toolbox, message: &str) {
    if !toolbox.portal.ready.load(Ordering::SeqCst) {
        toolbox.settings.lock().unwrap().insert("paste".into(), json!(false));
    }
    let _ = app.emit_to("main", "preferences", toolbox.state());
    let _ = app.emit_to("main", "portalNotice", message);
}

fn read(app: AppHandle, toolbox: Arc<Toolbox>, stdout: std::process::ChildStdout, generation: u64) {
    let bridge = &toolbox.portal;
    let mut sequence = Value::Null;
    let mut types: Vec<String> = Vec::new();
    for line in BufReader::new(stdout).lines() {
        let Ok(line) = line else { break };
        if !bridge.current(generation) {
            return;
        }
        let keep = toolbox.keep();
        if !keep.history {
            continue;
        }
        let Ok(message) = serde_json::from_str::<Value>(&line) else { continue };
        if message["ready"] == true {
            bridge.ready.store(true, Ordering::SeqCst);
            bridge.keyboard.store(message["keyboard"] == true, Ordering::SeqCst);
            changed(&app, &toolbox, "Wayland clipboard connected.");
            continue;
        }
        if message["pasteFailed"] == true {
            changed(&app, &toolbox, "Paste permission unavailable. Press Ctrl+V.");
            continue;
        }
        if let Some(list) = message["types"].as_array() {
            sequence = message["sequence"].clone();
            types = list.iter().filter_map(|t| t.as_str().map(String::from)).collect();
            if let Some(mime) = format(&types, &keep) {
                bridge.send(&json!({ "sequence": sequence, "mime": mime }));
            }
            continue;
        }
        let (Some(content), Some(mime)) = (message["content"].as_str(), message["mime"].as_str()) else { continue };
        if message["sequence"] != sequence || format(&types, &keep).as_deref() != Some(mime) {
            continue;
        }
        let Ok(bytes) = base64::engine::general_purpose::STANDARD.decode(content) else { continue };
        if toolbox.clips.observe_external(mime, bytes, &keep) {
            let _ = app.emit("changed", ());
            if let Some(toolbox) = app.try_state::<Arc<Toolbox>>() {
                crate::quick::refresh(&app, &toolbox, false);
            }
        }
    }
    if !bridge.current(generation) {
        return;
    }
    let message = if bridge.ready.load(Ordering::SeqCst) {
        "Wayland clipboard session ended."
    } else {
        "Wayland clipboard access declined or unavailable."
    };
    bridge.stop();
    changed(&app, &toolbox, message);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn keep(images: bool, files: bool) -> Keep {
        Keep { history: true, images, files, capacity: 10 }
    }

    #[test]
    fn picks_what_portal_cjs_picks() {
        let types = |list: &[&str]| list.iter().map(|s| s.to_string()).collect::<Vec<_>>();
        assert_eq!(format(&types(&["text/plain;charset=utf-8", "UTF8_STRING"]), &keep(true, true)).as_deref(), Some("text/plain;charset=utf-8"));
        assert_eq!(format(&types(&["UTF8_STRING"]), &keep(true, true)).as_deref(), Some("UTF8_STRING"));
        assert_eq!(format(&types(&["image/png", "text/plain"]), &keep(true, true)).as_deref(), Some("image/png"));
        assert_eq!(format(&types(&["image/png", "text/plain"]), &keep(false, true)), None);
        assert_eq!(format(&types(&["text/uri-list", "text/plain"]), &keep(true, true)).as_deref(), Some("text/uri-list"));
        assert_eq!(format(&types(&["x-kde-passwordManagerHint", "text/plain"]), &keep(true, true)), None);
        assert_eq!(format(&types(&["text/plain"]), &Keep { history: false, ..keep(true, true) }), None);
    }
}
