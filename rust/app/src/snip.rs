//! Screenshots and recording areas chosen like the Windows Snipping Tool (and CaptureOverlay in
//! the .NET app): the screens are frozen first, then an overlay on each screen lets the user drag
//! an area, click a window, or press Enter for the whole screen. Esc or a right-click cancels.
//!
//! Each screen gets its own overlay window (`snip-<n>`, desktop/app/snip.html), so screens with
//! different scaling each draw at their own resolution. Wayland can't place windows like this,
//! so it keeps the chooser.

use std::sync::Mutex;
use std::time::Duration;

use image::RgbaImage;
use serde_json::{Value, json};
use tauri::{AppHandle, Manager, WebviewUrl, WebviewWindowBuilder};
use tokio::sync::oneshot;

/// One frozen screen.
struct Screen {
    /// `screen:<id>`, as capture::monitor and the recorder take it.
    source: String,
    image: RgbaImage,
    /// Windows of other apps on this screen, in image pixels, topmost first.
    windows: Vec<[u32; 4]>,
}

/// A screen's index and the area chosen on it, in its image pixels.
type Chosen = Option<(usize, [u32; 4])>;

#[derive(Default)]
struct Session {
    purpose: String,
    screens: Vec<Screen>,
    done: Option<oneshot::Sender<Chosen>>,
    /// The chosen screen and area, kept for snip_image.
    chosen: Chosen,
}

#[derive(Default)]
pub struct Snip(Mutex<Session>);

/// Where the windows of other apps are, cut to each screen and scaled to its image.
fn windows_on(monitor: &xcap::Monitor, image: &RgbaImage, windows: &[[i32; 4]]) -> Vec<[u32; 4]> {
    let (Ok(mx), Ok(my), Ok(mw), Ok(mh)) = (monitor.x(), monitor.y(), monitor.width(), monitor.height()) else { return Vec::new() };
    let scale = image.width() as f64 / mw.max(1) as f64;
    let mut found = Vec::new();
    for [x, y, w, h] in windows {
        let left = (*x).max(mx);
        let top = (*y).max(my);
        let right = (x + w).min(mx + mw as i32);
        let bottom = (y + h).min(my + mh as i32);
        if right - left < 8 || bottom - top < 8 {
            continue;
        }
        let px = |v: i32| (v as f64 * scale).round().max(0.0) as u32;
        found.push([px(left - mx), px(top - my), px(right - left), px(bottom - top)]);
    }
    found
}

/// Freezes every screen and notes the windows on it.
fn freeze() -> Result<Vec<Screen>, String> {
    let monitors = xcap::Monitor::all().map_err(|e| format!("Could not list the screens: {e}"))?;
    let own = std::process::id();
    let windows: Vec<[i32; 4]> = xcap::Window::all()
        .unwrap_or_default()
        .into_iter()
        .filter(|w| w.pid().ok() != Some(own) && !w.is_minimized().unwrap_or(true))
        .filter_map(|w| Some([w.x().ok()?, w.y().ok()?, w.width().ok()? as i32, w.height().ok()? as i32]))
        .filter(|[_, _, w, h]| *w >= 40 && *h >= 40)
        .collect();
    let mut screens = Vec::new();
    for monitor in &monitors {
        let (Ok(id), Ok(image)) = (monitor.id(), monitor.capture_image()) else { continue };
        let windows = windows_on(monitor, &image, &windows);
        screens.push(Screen { source: format!("screen:{id}"), image, windows });
    }
    if screens.is_empty() {
        return Err("No screen could be captured. On macOS, allow Screen Recording for Haakony Toolbox in System Settings.".into());
    }
    Ok(screens)
}

/// Places an overlay over screen `index`. macOS gives screen positions in points, the others in pixels.
fn overlay(app: &AppHandle, index: usize, monitor: &xcap::Monitor) -> Result<(), String> {
    let label = format!("snip-{index}");
    if let Some(old) = app.get_webview_window(&label) {
        let _ = old.destroy();
    }
    let window = WebviewWindowBuilder::new(app, &label, WebviewUrl::App(format!("snip.html#{index}").into()))
        .title("Screen capture")
        .decorations(false)
        .always_on_top(true)
        .skip_taskbar(true)
        .resizable(false)
        .shadow(false)
        .visible(false)
        .focused(true)
        .build()
        .map_err(|e| e.to_string())?;
    let (x, y) = (monitor.x().unwrap_or(0), monitor.y().unwrap_or(0));
    let (w, h) = (monitor.width().unwrap_or(800), monitor.height().unwrap_or(600));
    // The position first, so the size is set in that screen's scaling.
    if cfg!(target_os = "macos") {
        let _ = window.set_position(tauri::LogicalPosition::new(x, y));
        let _ = window.set_size(tauri::LogicalSize::new(w, h));
    } else {
        let _ = window.set_position(tauri::PhysicalPosition::new(x, y));
        let _ = window.set_size(tauri::PhysicalSize::new(w, h));
    }
    let _ = window.show();
    let _ = window.set_focus();
    Ok(())
}

fn close_overlays(app: &AppHandle) {
    for (label, window) in app.webview_windows() {
        if label.starts_with("snip-") {
            let _ = window.destroy();
        }
    }
}

/// Freezes the screens, shows the overlays and waits for a choice. `purpose` is "shot" or
/// "record". Returns `{ source, area, full }`, or null when cancelled.
pub async fn choose(app: &AppHandle, purpose: &str) -> Result<Value, String> {
    let snip = app.state::<Snip>();
    if snip.0.lock().unwrap().done.is_some() {
        return Err("A capture is already being chosen.".into());
    }
    // Toolbox itself stays out of the picture.
    let mut hid = false;
    for label in ["main", "picker"] {
        if let Some(window) = app.get_webview_window(label)
            && window.is_visible().unwrap_or(false)
        {
            let _ = window.hide();
            hid = true;
        }
    }
    if hid {
        tokio::time::sleep(Duration::from_millis(250)).await;
    }
    let screens = tauri::async_runtime::spawn_blocking(freeze).await.map_err(|e| e.to_string())??;
    let (sender, receiver) = oneshot::channel();
    *snip.0.lock().unwrap() = Session { purpose: purpose.into(), screens, done: Some(sender), chosen: None };
    {
        // Monitors hold OS handles that can't cross the await below (not Send on Windows).
        let monitors = xcap::Monitor::all().map_err(|e| e.to_string())?;
        for (index, screen) in snip.0.lock().unwrap().screens.iter().enumerate() {
            let id = screen.source.trim_start_matches("screen:").parse::<u32>().ok();
            if let Some(monitor) = monitors.iter().find(|m| m.id().ok() == id) {
                overlay(app, index, monitor)?;
            }
        }
    }
    let chosen = receiver.await.unwrap_or(None);
    close_overlays(app);
    let mut session = snip.0.lock().unwrap();
    session.done = None;
    let Some((index, area)) = chosen else {
        *session = Session::default();
        return Ok(Value::Null);
    };
    let screen = &session.screens[index];
    let full = area == [0, 0, screen.image.width(), screen.image.height()];
    let answer = json!({ "source": screen.source, "area": area, "full": full });
    session.chosen = Some((index, area));
    Ok(answer)
}

/// The chosen area of the frozen screen as PNG. The frozen screens are let go after this.
pub fn image(app: &AppHandle) -> Result<Vec<u8>, String> {
    let snip = app.state::<Snip>();
    let session = std::mem::take(&mut *snip.0.lock().unwrap());
    let (index, [x, y, w, h]) = session.chosen.ok_or("Nothing was captured.")?;
    let cropped = image::imageops::crop_imm(&session.screens[index].image, x, y, w, h).to_image();
    let mut out = Vec::new();
    cropped.write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png).map_err(|e| e.to_string())?;
    Ok(out)
}

/// Keeps an area inside the image; None when nothing is left.
fn clamp(area: [u32; 4], width: u32, height: u32) -> Option<[u32; 4]> {
    let [x, y, w, h] = area;
    let (x, y) = (x.min(width), y.min(height));
    let (w, h) = (w.min(width - x), h.min(height - y));
    (w >= 2 && h >= 2).then_some([x, y, w, h])
}

/// What the overlays call: their screen (`image`, as width, height and RGBA bytes), its windows
/// and purpose (`info`), and the choice (`done`, with an area, or none to cancel).
#[tauri::command]
pub fn snip_call(webview: tauri::Webview, app: AppHandle, call: String, area: Option<[u32; 4]>) -> Result<tauri::ipc::Response, String> {
    let Some(index) = webview.label().strip_prefix("snip-").and_then(|n| n.parse::<usize>().ok()) else {
        return Err("Unexpected sender".into());
    };
    let snip = app.state::<Snip>();
    let mut session = snip.0.lock().unwrap();
    let screen = session.screens.get(index).ok_or("This capture has ended.")?;
    let (width, height) = screen.image.dimensions();
    match call.as_str() {
        "image" => {
            let mut bytes = Vec::with_capacity(8 + screen.image.as_raw().len());
            bytes.extend_from_slice(&width.to_le_bytes());
            bytes.extend_from_slice(&height.to_le_bytes());
            bytes.extend_from_slice(screen.image.as_raw());
            Ok(tauri::ipc::Response::new(bytes))
        }
        "info" => {
            let info = json!({ "width": width, "height": height, "windows": screen.windows, "purpose": session.purpose, "screens": session.screens.len() });
            Ok(tauri::ipc::Response::new(info.to_string()))
        }
        "done" => {
            let chosen = area.and_then(|a| clamp(a, width, height)).map(|a| (index, a));
            if let Some(done) = session.done.take() {
                let _ = done.send(chosen);
            }
            Ok(tauri::ipc::Response::new("null".to_string()))
        }
        _ => Err("Unknown call.".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn areas_stay_inside_the_screen() {
        assert_eq!(clamp([10, 10, 50, 50], 100, 100), Some([10, 10, 50, 50]));
        assert_eq!(clamp([90, 90, 50, 50], 100, 100), Some([90, 90, 10, 10]));
        assert_eq!(clamp([99, 0, 50, 50], 100, 100), None);
        assert_eq!(clamp([200, 200, 5, 5], 100, 100), None);
    }
}
