//! Updates from the app's GitHub releases (Tauri's updater). Installed copies check a minute after
//! starting and then every six hours, and when asked from the tray or Settings. A new version is
//! offered in the main window, beside what the user is doing: a dialog of its own took the keyboard,
//! so that a space or Enter typed at that moment restarted Toolbox. Nothing is downloaded until the
//! user says yes, and nothing installed during a call or a recording. The updater verifies each
//! download against the public key in tauri.conf.json.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use serde_json::json;
use tauri::{AppHandle, Emitter, Manager};
use tauri_plugin_dialog::{DialogExt, MessageDialogButtons, MessageDialogKind};
use tauri_plugin_updater::{Update, UpdaterExt};
use tokio::sync::oneshot;

use crate::leave::busy;

pub const RELEASES: &str = "https://github.com/haakony-labs/toolbox/releases";

/// The version the user answered "Later" to; it isn't offered again until the next start.
static LATER: Mutex<Option<String>> = Mutex::new(None);
/// An update is being asked about, downloaded or installed.
static UNDER_WAY: AtomicBool = AtomicBool::new(false);
/// Whoever waits for the user to press Install or Later in the main window.
static ASKED: Mutex<Option<oneshot::Sender<bool>>> = Mutex::new(None);

/// Checks in the background, only in installed (release) builds.
pub fn start(app: &AppHandle) {
    if !crate::login::PACKAGED {
        return;
    }
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(Duration::from_secs(60)).await;
        loop {
            check(&app, false).await;
            tokio::time::sleep(Duration::from_secs(6 * 3600)).await;
        }
    });
}

async fn ask(app: &AppHandle, title: &str, text: String, yes: &str, no: &str) -> bool {
    let (sender, receiver) = oneshot::channel();
    app.dialog()
        .message(text)
        .title(title)
        .buttons(MessageDialogButtons::OkCancelCustom(yes.into(), no.into()))
        .show(move |answer| {
            let _ = sender.send(answer);
        });
    receiver.await.unwrap_or(false)
}

fn tell(app: &AppHandle, title: &str, text: String, kind: MessageDialogKind) {
    app.dialog().message(text).title(title).kind(kind).show(|_| {});
}

const TITLE: &str = "Haakony Toolbox update";

/// Offers `version` in the main window and waits for the answer, however long it takes. `state` is
/// "available", or "ready" once it is downloaded.
async fn offered(app: &AppHandle, version: &str, state: &str) -> bool {
    let (sender, receiver) = oneshot::channel();
    *ASKED.lock().unwrap() = Some(sender);
    progress(app, version, state, None);
    let install = receiver.await.unwrap_or(false);
    if !install {
        *LATER.lock().unwrap() = Some(version.to_string());
    }
    install
}

/// The answer from the main window: install, or later.
pub fn answer(install: bool) {
    if let Some(waiting) = ASKED.lock().unwrap().take() {
        let _ = waiting.send(install);
    }
}

/// The newer version there is, if any.
async fn find(app: &AppHandle) -> Result<Option<Update>, String> {
    let found = match app.updater() {
        Ok(updater) => updater.check().await.map_err(|e| e.to_string()),
        Err(e) => Err(e.to_string()),
    };
    found.inspect_err(|error| crate::applog::write(&format!("update check failed: {error}")))
}

/// Looks for a new version. `manual` (from the tray) opens the main window, where it is offered, and
/// also reports "up to date" and errors.
pub async fn check(app: &AppHandle, manual: bool) {
    let window = app.get_webview_window("main").filter(|_| manual);
    match find(app).await {
        Ok(Some(update)) => {
            if let Some(window) = window {
                crate::show(&window, None);
            }
            offer(app, update, manual).await
        }
        Ok(None) if manual => tell(app, TITLE, format!("You have the newest version, {}.", env!("CARGO_PKG_VERSION")), MessageDialogKind::Info),
        Err(error) if manual => tell(app, TITLE, format!("Could not check for updates: {error}"), MessageDialogKind::Error),
        _ => {}
    }
}

/// The same from Settings, which says itself how it went: the newer version there is, now offered.
pub async fn look(app: &AppHandle) -> Result<Option<String>, String> {
    let Some(update) = find(app).await? else { return Ok(None) };
    let version = update.version.clone();
    let app = app.clone();
    tauri::async_runtime::spawn(async move { offer(&app, update, true).await });
    Ok(Some(version))
}

/// Tells the main window how far an update has come.
fn progress(app: &AppHandle, version: &str, state: &str, percent: Option<u64>) {
    let _ = app.emit("updateProgress", json!({ "version": version, "state": state, "percent": percent }));
}

/// Offers `update`, one at a time.
async fn offer(app: &AppHandle, update: Update, manual: bool) {
    if !manual && LATER.lock().unwrap().as_deref() == Some(update.version.as_str()) {
        return;
    }
    // Asked about already: the offer is still in the main window.
    if UNDER_WAY.swap(true, Ordering::SeqCst) {
        return;
    }
    let version = update.version.clone();
    accept(app, update).await;
    progress(app, &version, "", None);
    UNDER_WAY.store(false, Ordering::SeqCst);
}

async fn accept(app: &AppHandle, update: Update) {
    if !offered(app, &update.version, "available").await {
        return;
    }
    crate::applog::write(&format!("installing {}", update.version));
    match install(app, &update).await {
        Ok(true) => {
            crate::leave::sent(app).await;
            app.restart()
        }
        Ok(false) => crate::applog::write("update cancelled"),
        Err(error) => {
            crate::applog::write(&format!("update failed: {error}"));
            let text = format!("The update could not be installed: {error}\n\nOpen the download page?");
            if ask(app, TITLE, text, "Open downloads", "Close").await {
                let _ = open::that_detached(RELEASES);
            }
        }
    }
}

/// Waits until nothing is lost by restarting: a call can have begun, a screenshot been opened or a
/// snippet been started while the update was downloading. False when the user would rather wait with it.
async fn settled(app: &AppHandle, version: &str) -> bool {
    let in_use = || busy(app) || app.state::<crate::leave::Leave>().typing() || app.state::<crate::editors::Editors>().count() > 0;
    while in_use() {
        progress(app, version, "waiting", None);
        while in_use() {
            tokio::time::sleep(Duration::from_secs(1)).await;
        }
        if !offered(app, version, "ready").await {
            return false;
        }
    }
    crate::leave::agreed(app).await
}

/// Downloads the update, checks its signature and installs it. False when the user decided to wait
/// or closed the password prompt.
async fn install(app: &AppHandle, update: &Update) -> Result<bool, String> {
    progress(app, &update.version, "downloading", Some(0));
    let (mut done, mut shown) = (0u64, 0u64);
    let part = |length: usize, total: Option<u64>| {
        done += length as u64;
        let percent = total.filter(|t| *t > 0).map_or(0, |t| (done * 100 / t).min(100));
        if percent > shown {
            shown = percent;
            progress(app, &update.version, "downloading", Some(percent));
        }
    };
    let bytes = update.download(part, || {}).await.map_err(|e| e.to_string())?;
    if !settled(app, &update.version).await {
        return Ok(false);
    }
    progress(app, &update.version, "installing", None);
    #[cfg(target_os = "linux")]
    {
        use tauri::utils::{config::BundleType, platform::bundle_type};
        let kind = match bundle_type() {
            Some(BundleType::Rpm) => Some("rpm"),
            Some(BundleType::Deb) => Some("deb"),
            _ => None,
        };
        if let Some(kind) = kind {
            return tauri::async_runtime::spawn_blocking(move || crate::package::install(&bytes, kind)).await.map_err(|e| e.to_string())?;
        }
    }
    update.install(bytes).map_err(|e| e.to_string())?;
    Ok(true)
}
