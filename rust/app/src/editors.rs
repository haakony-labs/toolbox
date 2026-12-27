//! Screenshot editor windows (desktop/app/editor.html): every screenshot opens in a window of its
//! own, `editor-<n>`, so several can be open at once. The page asks before an unsaved screenshot
//! is closed, or saves it when "Save screenshots when the editor closes" is on; quitting asks each of them first.

use std::collections::BTreeMap;
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};

use serde_json::{Value, json};
use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindowBuilder};

struct Entry {
    png: Vec<u8>,
    /// The page has drawn its picture, so it can answer a request to close.
    ready: bool,
    /// The picture was opened from the library, where it stays as it is.
    library: bool,
    /// The file this window saved, which saving again replaces.
    saved: Option<String>,
}

#[derive(Default)]
pub struct Editors {
    next: AtomicU32,
    open: Mutex<BTreeMap<String, Entry>>,
    quitting: AtomicBool,
}

impl Editors {
    pub fn count(&self) -> usize {
        self.open.lock().unwrap().len()
    }

    /// The picture an editor window is for.
    pub fn image(&self, label: &str) -> Option<Vec<u8>> {
        self.open.lock().unwrap().get(label).map(|e| e.png.clone())
    }
}

/// A window size for a picture: room for the toolbar around it, at most 90 % of the screen.
fn fit(picture: (f64, f64), screen: (f64, f64)) -> (f64, f64) {
    let side = |size: f64, extra: f64, least: f64, screen: f64| (size + extra).min(screen * 0.9).max(least).round();
    (side(picture.0, 48.0, 760.0, screen.0), side(picture.1, 150.0, 460.0, screen.1))
}

/// Opens a PNG in a new editor window. `screen` is the screen it was taken on, as snip.rs counts
/// them; without it the window goes where the pointer or Toolbox is.
/// `library` is for a picture that is saved there already.
pub fn open(app: &AppHandle, png: Vec<u8>, screen: Option<usize>, library: bool) -> Result<(), String> {
    let (width, height) = image::ImageReader::new(std::io::Cursor::new(&png))
        .with_guessed_format()
        .map_err(|e| e.to_string())?
        .into_dimensions()
        .map_err(|_| "This picture could not be opened.")?;
    let editors = app.state::<Editors>();
    let wayland = app.try_state::<std::sync::Arc<crate::toolbox::Toolbox>>().is_some_and(|t| t.wayland);
    // Wayland knows no pointer position, but counts the screens as the overlays do.
    let pointer = if wayland { None } else { app.cursor_position().ok().and_then(|p| app.monitor_from_point(p.x, p.y).ok().flatten()) };
    let taken = screen.filter(|_| wayland).and_then(|n| app.available_monitors().ok()?.into_iter().nth(n));
    let monitor = pointer.or(taken).or_else(|| app.primary_monitor().ok().flatten()).or_else(|| app.available_monitors().ok()?.into_iter().next());
    let scale = monitor.as_ref().map_or(1.0, |m| m.scale_factor());
    let room = monitor.as_ref().map_or((1280.0, 800.0), |m| {
        let size = m.work_area().size.to_logical::<f64>(scale);
        (size.width, size.height)
    });
    let (w, h) = fit((f64::from(width) / scale, f64::from(height) / scale), room);
    let label = format!("editor-{}", editors.next.fetch_add(1, Ordering::SeqCst) + 1);
    editors.open.lock().unwrap().insert(label.clone(), Entry { png, ready: false, library, saved: None });
    let mut builder = WebviewWindowBuilder::new(app, &label, WebviewUrl::App("editor.html".into()))
        .title("Screenshot - Haakony Toolbox")
        .inner_size(w, h)
        .min_inner_size(560.0, 360.0)
        .visible(false)
        .initialization_script(crate::SHIM);
    if let Some(monitor) = monitor.filter(|_| !wayland) {
        let area = monitor.work_area().position.to_logical::<f64>(scale);
        // A little lower for each one that is open, so none hides another.
        let step = 28.0 * ((editors.count() - 1) % 8) as f64;
        builder = builder.position(area.x + ((room.0 - w) / 2.0).max(0.0) + step, area.y + ((room.1 - h) / 2.0).max(0.0) + step);
    }
    if let Err(error) = builder.build() {
        editors.open.lock().unwrap().remove(&label);
        return Err(error.to_string());
    }
    Ok(())
}

/// The page has drawn its picture: now there is something to show.
pub fn ready(app: &AppHandle, label: &str) {
    if let Some(entry) = app.state::<Editors>().open.lock().unwrap().get_mut(label) {
        entry.ready = true;
    }
    if let Some(window) = app.get_webview_window(label) {
        let _ = window.show();
        let _ = window.set_focus();
    }
}

/// The file an editor window saved its picture in, if it has.
pub fn saved(app: &AppHandle, label: &str) -> Option<String> {
    app.state::<Editors>().open.lock().unwrap().get(label)?.saved.clone()
}

pub fn set_saved(app: &AppHandle, label: &str, name: &str) {
    if let Some(entry) = app.state::<Editors>().open.lock().unwrap().get_mut(label) {
        entry.saved = Some(name.to_string());
    }
}

/// The window's close button. True when the page is asked first and answers with `answer`.
pub fn closing(app: &AppHandle, label: &str) -> bool {
    let ready = app.state::<Editors>().open.lock().unwrap().get(label).is_some_and(|e| e.ready);
    if ready {
        let _ = app.emit_to(label, "action", "close");
    }
    ready
}

/// What the page answered: `close`, or keep the unsaved screenshot open.
pub fn answer(app: &AppHandle, label: &str, close: bool) {
    let editors = app.state::<Editors>();
    if !close {
        editors.quitting.store(false, Ordering::SeqCst);
        return;
    }
    // When quitting, the next one comes to the front while this one can still hand it the focus:
    // Wayland raises no window otherwise, and the question would stand there without its picture.
    let next = editors.open.lock().unwrap().keys().find(|l| *l != label).cloned();
    if let Some(next) = next.filter(|_| editors.quitting.load(Ordering::SeqCst)).and_then(|l| app.get_webview_window(&l)) {
        let _ = next.set_focus();
    }
    if let Some(window) = app.get_webview_window(label) {
        let _ = window.destroy();
    }
}

/// A window is gone. Goes on with quitting, if it was closed for that.
pub fn closed(app: &AppHandle, label: &str) {
    let editors = app.state::<Editors>();
    editors.open.lock().unwrap().remove(label);
    if editors.quitting.load(Ordering::SeqCst) {
        quit(app);
    }
}

/// Quits Toolbox, once every editor window has closed. They are asked one at a time, and one that
/// is kept open stops it.
pub fn quit(app: &AppHandle) {
    let editors = app.state::<Editors>();
    let Some(label) = editors.open.lock().unwrap().keys().next().cloned() else {
        let app = app.clone();
        tauri::async_runtime::spawn(async move {
            crate::leave::sent(&app).await;
            app.exit(0);
        });
        return;
    };
    editors.quitting.store(true, Ordering::SeqCst);
    let Some(window) = app.get_webview_window(&label) else { return closed(app, &label) };
    if closing(app, &label) {
        let _ = window.unminimize();
        let _ = window.set_focus();
    } else {
        let _ = window.destroy();
    }
}

/// What an editor page needs of the app's state.
pub fn state(app: &AppHandle, toolbox: &crate::toolbox::Toolbox, label: &str) -> Value {
    let library = app.state::<Editors>().open.lock().unwrap().get(label).is_some_and(|e| e.library);
    json!({ "settings": { "autoSave": toolbox.setting("autoSave").as_bool().unwrap_or(false) }, "library": library })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_fit_the_picture_and_the_screen() {
        assert_eq!(fit((1000.0, 500.0), (1920.0, 1080.0)), (1048.0, 650.0));
        assert_eq!(fit((40.0, 20.0), (1920.0, 1080.0)), (760.0, 460.0));
        assert_eq!(fit((5120.0, 1440.0), (2560.0, 1440.0)), (2304.0, 1296.0));
    }
}
