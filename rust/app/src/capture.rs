//! Screenshots in Rust: the screens and windows to choose from (as desktopCapturer.getSources
//! gives Electron, with thumbnails), and the chosen one as PNG. WebKitGTK has no usable
//! getDisplayMedia, so the Tauri build does not capture in the web view.

use base64::Engine;
use image::RgbaImage;
use serde_json::{Value, json};

fn png(image: &RgbaImage) -> Result<Vec<u8>, String> {
    let mut out = Vec::new();
    image.write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png).map_err(|e| e.to_string())?;
    Ok(out)
}

fn thumbnail(image: &RgbaImage) -> String {
    let small = image::imageops::thumbnail(image, 320, (320 * image.height() / image.width().max(1)).max(1));
    let bytes = png(&small).unwrap_or_default();
    format!("data:image/png;base64,{}", base64::engine::general_purpose::STANDARD.encode(bytes))
}

/// Screens first, then the windows of other apps that are not minimized.
pub fn sources() -> Result<Value, String> {
    let mut options = Vec::new();
    let monitors = xcap::Monitor::all().map_err(|e| format!("Could not list the screens: {e}"))?;
    let several = monitors.len() > 1;
    for (n, monitor) in monitors.iter().enumerate() {
        let Ok(id) = monitor.id() else { continue };
        let Ok(image) = monitor.capture_image() else { continue };
        let name = if several { format!("Screen {}", n + 1) } else { "Entire screen".to_string() };
        options.push(json!({ "id": format!("screen:{id}"), "name": name, "image": thumbnail(&image) }));
    }
    let own = std::process::id();
    for window in xcap::Window::all().unwrap_or_default() {
        if window.pid().ok() == Some(own) || window.is_minimized().unwrap_or(true) {
            continue;
        }
        let title = window.title().unwrap_or_default();
        let (Ok(id), false) = (window.id(), title.trim().is_empty()) else { continue };
        if window.width().unwrap_or(0) < 40 {
            continue;
        }
        let Ok(image) = window.capture_image() else { continue };
        options.push(json!({ "id": format!("window:{id}"), "name": title, "image": thumbnail(&image) }));
    }
    if options.is_empty() {
        return Err("No screen could be captured. On macOS, allow Screen Recording for Haakony Toolbox in System Settings.".into());
    }
    Ok(Value::Array(options))
}

fn gone() -> String {
    "That screen or window is no longer there.".to_string()
}

/// A screen by the id `sources` gave it (`screen:<n>`).
pub fn monitor(id: &str) -> Result<xcap::Monitor, String> {
    let id: u32 = id.strip_prefix("screen:").and_then(|n| n.parse().ok()).ok_or_else(gone)?;
    xcap::Monitor::all().map_err(|e| e.to_string())?.into_iter().find(|m| m.id().ok() == Some(id)).ok_or_else(gone)
}

/// A window by the id `sources` gave it (`window:<n>`).
pub fn window(id: &str) -> Result<xcap::Window, String> {
    let id: u32 = id.strip_prefix("window:").and_then(|n| n.parse().ok()).ok_or_else(gone)?;
    xcap::Window::all().map_err(|e| e.to_string())?.into_iter().find(|w| w.id().ok() == Some(id)).ok_or_else(gone)
}

/// The chosen screen or window as PNG.
pub fn grab(id: &str) -> Result<Vec<u8>, String> {
    let image = if id.starts_with("screen:") {
        monitor(id)?.capture_image().map_err(|e| format!("Could not capture the screen: {e}"))?
    } else if id.starts_with("window:") {
        window(id)?.capture_image().map_err(|e| format!("Could not capture the window: {e}"))?
    } else {
        return Err(gone());
    };
    png(&image)
}
