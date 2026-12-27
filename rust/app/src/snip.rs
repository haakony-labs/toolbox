//! Screenshots and recording areas chosen like the Windows Snipping Tool (and CaptureOverlay in
//! the .NET app): the screens are frozen first, then an overlay on each screen lets the user drag
//! an area, click a window, or press Enter for the whole screen. Esc or a right-click cancels.
//! A screenshot then opens in an editor window of its own (editors.rs).
//!
//! Each screen gets its own overlay window (`snip-<n>`, desktop/app/snip.html), so screens with
//! different scaling each draw at their own resolution. Wayland says nothing about where other
//! apps' windows are, so there a click takes the whole screen.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use image::RgbaImage;
use serde_json::{Value, json};
use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};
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
    /// The screen the pointer was last on.
    over: Option<usize>,
    /// When the overlays came up.
    since: Option<Instant>,
    /// The desktop's leave to take the keyboard, for the overlay under the pointer (Wayland).
    token: Option<String>,
}

#[derive(Default)]
pub struct Snip {
    session: Mutex<Session>,
    busy: AtomicBool,
}

/// Held while a capture is being taken: one at a time.
struct Busy<'a>(&'a AtomicBool);

impl Drop for Busy<'_> {
    fn drop(&mut self) {
        self.0.store(false, Ordering::SeqCst);
    }
}

impl Snip {
    fn begin(&self) -> Option<Busy<'_>> {
        (!self.busy.swap(true, Ordering::SeqCst)).then_some(Busy(&self.busy))
    }

    fn answer(&self, chosen: Chosen) {
        if let Some(done) = self.session.lock().unwrap().done.take() {
            let _ = done.send(chosen);
        }
    }

    /// Ends the choice without one.
    pub fn cancel(&self) {
        self.answer(None);
    }
}

/// A chosen area and the screen it is on.
struct Picked {
    index: usize,
    screen: Screen,
    area: [u32; 4],
}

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

/// Which part of a picture of the whole desktop each screen is. `screens` are x, y, width and
/// height on the desktop.
#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
fn parts(width: u32, height: u32, screens: &[[i32; 4]]) -> Vec<[u32; 4]> {
    let left = screens.iter().map(|s| s[0]).min().unwrap_or(0);
    let top = screens.iter().map(|s| s[1]).min().unwrap_or(0);
    let right = screens.iter().map(|s| s[0] + s[2]).max().unwrap_or(0);
    let bottom = screens.iter().map(|s| s[1] + s[3]).max().unwrap_or(0);
    let across = |x: i32| (f64::from(x - left) * f64::from(width) / f64::from((right - left).max(1))).round() as u32;
    let along = |y: i32| (f64::from(y - top) * f64::from(height) / f64::from((bottom - top).max(1))).round() as u32;
    screens.iter().map(|[x, y, w, h]| [across(*x), along(*y), across(x + w) - across(*x), along(y + h) - along(*y)]).collect()
}

/// Freezes every screen on Wayland: the desktop takes one picture of them all, which is cut up.
#[cfg(target_os = "linux")]
async fn freeze_wayland(app: &AppHandle) -> Result<Vec<Screen>, String> {
    let screens = crate::wayland::screens(app).await?;
    let picture = crate::wayland::screenshot().await?;
    let cut = move || {
        let areas = parts(picture.width(), picture.height(), &screens);
        let screen = |(n, [x, y, w, h]): (usize, [u32; 4])| Screen {
            source: format!("screen:{n}"),
            image: image::imageops::crop_imm(&picture, x, y, w, h).to_image(),
            windows: Vec::new(),
        };
        areas.into_iter().enumerate().map(screen).collect::<Vec<_>>()
    };
    let screens = tauri::async_runtime::spawn_blocking(cut).await.map_err(|e| e.to_string())?;
    if screens.is_empty() {
        return Err("No screen could be captured.".into());
    }
    Ok(screens)
}

/// TOOLBOX_TRACE=1 also logs how far a capture has come.
fn trace(step: &str) {
    if std::env::var_os("TOOLBOX_TRACE").is_some() {
        eprintln!("snip {step} {}", chrono::Local::now().format("%H:%M:%S%.3f"));
    }
}

fn wayland(app: &AppHandle) -> bool {
    app.try_state::<std::sync::Arc<crate::toolbox::Toolbox>>().is_some_and(|t| t.wayland)
}

/// Makes the overlay for screen `index`, still hidden.
fn overlay(app: &AppHandle, index: usize) -> Result<WebviewWindow, String> {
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
        .focused(true);
    // On Wayland the picture is also under the page, see wayland::Backdrop.
    #[cfg(target_os = "linux")]
    let window = window.transparent(wayland(app));
    window.build().map_err(|e| e.to_string())
}

/// Places and shows an overlay. macOS gives screen positions in points, the others in pixels.
fn place(window: &WebviewWindow, monitor: &xcap::Monitor) {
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
}

async fn overlays(app: &AppHandle, sources: &[String]) -> Result<(), String> {
    if wayland(app) {
        // These show once their picture is drawn, see `ready`.
        #[cfg(target_os = "linux")]
        for index in 0..sources.len() {
            let under = crate::wayland::Backdrop::new(&app.state::<Snip>().session.lock().unwrap().screens[index].image);
            crate::wayland::cover(app, &overlay(app, index)?, index, under).await?;
        }
        return Ok(());
    }
    let monitors = xcap::Monitor::all().map_err(|e| e.to_string())?;
    for (index, source) in sources.iter().enumerate() {
        let id = source.trim_start_matches("screen:").parse::<u32>().ok();
        if let Some(monitor) = monitors.iter().find(|m| m.id().ok() == id) {
            place(&overlay(app, index)?, monitor);
        }
    }
    Ok(())
}

fn close_overlays(app: &AppHandle) {
    for (label, window) in app.webview_windows() {
        if label.starts_with("snip-") {
            let _ = window.destroy();
        }
    }
}

/// Has the desktop ask whether Toolbox may take screenshots, if it never did (Wayland).
async fn permit(app: &AppHandle, token: &mut Option<String>) -> Result<(), String> {
    #[cfg(target_os = "linux")]
    if wayland(app) {
        return crate::wayland::permit(app, token).await;
    }
    let _ = (app, token);
    Ok(())
}

/// Takes Toolbox out of the picture when it is in front. True when its window was hidden, so it
/// can come back. Behind other windows it is part of the screen like any other app.
async fn step_aside(app: &AppHandle) -> bool {
    let mut hid = [false, false];
    for (hidden, label) in hid.iter_mut().zip(["main", "picker"]) {
        if let Some(window) = app.get_webview_window(label)
            && window.is_visible().unwrap_or(false)
            && (label == "picker" || window.is_focused().unwrap_or(false))
        {
            *hidden = window.hide().is_ok();
        }
    }
    if hid.contains(&true) {
        // The desktop fades the window out.
        tokio::time::sleep(Duration::from_millis(if wayland(app) { 400 } else { 250 })).await;
    }
    hid[0]
}

/// Freezes the screens, shows the overlays and waits for a choice. None when cancelled.
async fn pick(app: &AppHandle, purpose: &str, token: Option<String>) -> Result<Option<Picked>, String> {
    let snip = app.state::<Snip>();
    let screens = if wayland(app) {
        #[cfg(target_os = "linux")]
        let screens = freeze_wayland(app).await?;
        #[cfg(not(target_os = "linux"))]
        let screens = Vec::new();
        screens
    } else {
        tauri::async_runtime::spawn_blocking(freeze).await.map_err(|e| e.to_string())??
    };
    trace("frozen");
    let sources: Vec<String> = screens.iter().map(|s| s.source.clone()).collect();
    let (sender, receiver) = oneshot::channel();
    *snip.session.lock().unwrap() = Session { purpose: purpose.into(), screens, done: Some(sender), over: None, since: Some(Instant::now()), token };
    let shown = overlays(app, &sources).await;
    let chosen = if shown.is_ok() { receiver.await.unwrap_or(None) } else { None };
    close_overlays(app);
    let mut session = std::mem::take(&mut *snip.session.lock().unwrap());
    shown?;
    Ok(chosen.map(|(index, area)| Picked { index, screen: session.screens.swap_remove(index), area }))
}

/// A screenshot, from the freeze to its editor window. `delay` gives three seconds first, to open
/// a menu or hover over something. Asked for again while the overlays are up, it closes them.
pub async fn shot(app: &AppHandle, delay: bool, mut token: Option<String>) -> Result<(), String> {
    let snip = app.state::<Snip>();
    let Some(_busy) = snip.begin() else {
        let since = snip.session.lock().unwrap().since;
        // Not at once: that would be a double press.
        if since.is_some_and(|s| s.elapsed() > Duration::from_millis(1500)) {
            snip.cancel();
        }
        return Ok(());
    };
    trace("started");
    permit(app, &mut token).await?;
    let hidden = step_aside(app).await;
    if delay {
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
    let picked = pick(app, "shot", token).await;
    if hidden && let Some(window) = app.get_webview_window("main") {
        let _ = window.show();
    }
    let Some(Picked { index, screen, area: [x, y, w, h] }) = picked? else { return Ok(()) };
    let png = move || {
        let mut out = Vec::new();
        let cropped = image::imageops::crop_imm(&screen.image, x, y, w, h).to_image();
        cropped.write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png).map(|_| out).map_err(|e| e.to_string())
    };
    let png = tauri::async_runtime::spawn_blocking(png).await.map_err(|e| e.to_string())??;
    crate::editors::open(app, png, Some(index), false)
}

/// Chooses what to record. Returns `{ source, area, full, size }`, with the size of the picture
/// the area is in, or null when cancelled.
pub async fn choose(app: &AppHandle) -> Result<Value, String> {
    let snip = app.state::<Snip>();
    let _busy = snip.begin().ok_or("A capture is already being chosen.")?;
    permit(app, &mut None).await?;
    step_aside(app).await;
    let Some(Picked { screen, area, .. }) = pick(app, "record", None).await? else { return Ok(Value::Null) };
    let (width, height) = screen.image.dimensions();
    Ok(json!({ "source": screen.source, "area": area, "full": area == [0, 0, width, height], "size": [width, height] }))
}

/// Keeps an area inside the image; None when nothing is left.
fn clamp(area: [u32; 4], width: u32, height: u32) -> Option<[u32; 4]> {
    let [x, y, w, h] = area;
    let (x, y) = (x.min(width), y.min(height));
    let (w, h) = (w.min(width - x), h.min(height - y));
    (w >= 2 && h >= 2).then_some([x, y, w, h])
}

/// The pointer came to an overlay: the keyboard should be there too. GNOME also keeps its top bar
/// over a full-screen window that is not the one in front.
#[cfg(target_os = "linux")]
fn focus(app: &AppHandle, window: WebviewWindow, token: Option<String>) {
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        crate::wayland::activate(&app, token).await;
        let _ = window.set_focus();
    });
}

/// What the overlays call: their screen (`image`, as width, height and RGBA bytes), its windows
/// and purpose (`info`), that they can be shown (`ready`), that the pointer is there (`over`),
/// and the choice: `done` with an area, or none to cancel, and `whole` for the pointer's screen.
#[tauri::command]
pub fn snip_call(webview: tauri::Webview, app: AppHandle, call: String, area: Option<[u32; 4]>) -> Result<tauri::ipc::Response, String> {
    let Some(index) = webview.label().strip_prefix("snip-").and_then(|n| n.parse::<usize>().ok()) else {
        return Err("Unexpected sender".into());
    };
    let nothing = || Ok(tauri::ipc::Response::new("null".to_string()));
    let snip = app.state::<Snip>();
    let mut session = snip.session.lock().unwrap();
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
        "ready" => {
            trace("shown");
            // Elsewhere they are up already.
            if wayland(&app)
                && let Some(window) = app.get_webview_window(webview.label())
            {
                let _ = window.show();
            }
            nothing()
        }
        "over" => {
            session.over = Some(index);
            let _ = app.emit("snip-over", index);
            #[cfg(target_os = "linux")]
            if wayland(&app)
                && let Some(window) = app.get_webview_window(webview.label())
            {
                focus(&app, window, session.token.take());
            }
            nothing()
        }
        "whole" => {
            let index = session.over.unwrap_or(index);
            let chosen = session.screens.get(index).map(|s| (index, [0, 0, s.image.width(), s.image.height()]));
            drop(session);
            snip.answer(chosen);
            nothing()
        }
        "done" => {
            drop(session);
            snip.answer(area.and_then(|a| clamp(a, width, height)).map(|a| (index, a)));
            nothing()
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

    #[test]
    fn one_picture_is_cut_into_the_screens() {
        // Two screens side by side, the second lower: one picture pixel for each desktop pixel.
        assert_eq!(parts(2304, 900, &[[0, 0, 1280, 800], [1280, 132, 1024, 768]]), [[0, 0, 1280, 800], [1280, 132, 1024, 768]]);
        // A desktop that starts left of zero, drawn at twice its size.
        assert_eq!(parts(5760, 2160, &[[0, 0, 1920, 1080], [-960, 0, 960, 540]]), [[1920, 0, 3840, 2160], [0, 0, 1920, 1080]]);
        // Fractional scaling rounds without gaps between the screens.
        let cut = parts(4801, 1350, &[[0, 0, 1920, 1080], [1920, 0, 1921, 1080]]);
        assert_eq!(cut[0][0] + cut[0][2], cut[1][0]);
        assert_eq!(cut[1][0] + cut[1][2], 4801);
    }
}
