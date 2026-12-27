//! Updates from the app's GitHub releases (Tauri's updater). Installed copies check a minute after
//! starting and then every six hours, and when asked from the tray or Settings. A new version is offered in a dialog;
//! nothing is downloaded until the user says yes, and never during a call or a recording. The
//! updater verifies each download against the public key in tauri.conf.json.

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

/// The newer version there is, if any.
async fn find(app: &AppHandle) -> Result<Option<Update>, String> {
    let found = match app.updater() {
        Ok(updater) => updater.check().await.map_err(|e| e.to_string()),
        Err(e) => Err(e.to_string()),
    };
    found.inspect_err(|error| crate::applog::write(&format!("update check failed: {error}")))
}

/// Looks for a new version. `manual` (from the tray) also reports "up to date" and errors.
pub async fn check(app: &AppHandle, manual: bool) {
    match find(app).await {
        Ok(Some(update)) => offer(app, update, manual).await,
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

/// Asks whether to install `update`, one question at a time.
async fn offer(app: &AppHandle, update: Update, manual: bool) {
    if !manual && (busy(app) || LATER.lock().unwrap().as_deref() == Some(update.version.as_str())) {
        return;
    }
    if app.state::<crate::editors::Editors>().count() > 0 {
        // Restarting would drop unsaved screenshots.
        if manual {
            tell(app, TITLE, format!("Haakony Toolbox {} is available. Close the open screenshots first.", update.version), MessageDialogKind::Info);
        }
        return;
    }
    if UNDER_WAY.swap(true, Ordering::SeqCst) {
        return;
    }
    let version = update.version.clone();
    accept(app, update).await;
    progress(app, &version, "", None);
    UNDER_WAY.store(false, Ordering::SeqCst);
}

async fn accept(app: &AppHandle, update: Update) {
    let text = format!(
        "Haakony Toolbox {} is available. You have {}.\n\nInstall it and restart Toolbox now?",
        update.version, update.current_version
    );
    if !ask(app, TITLE, text, "Install and restart", "Later").await {
        *LATER.lock().unwrap() = Some(update.version.clone());
        return;
    }
    crate::applog::write(&format!("installing {}", update.version));
    match install(app, &update).await {
        Ok(true) => app.restart(),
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

/// Waits until nothing is lost by restarting: a call can have begun, or a screenshot been opened,
/// while the update was downloading. False when the user would rather wait with it.
async fn settled(app: &AppHandle, version: &str) -> bool {
    let in_use = || busy(app) || app.state::<crate::editors::Editors>().count() > 0;
    if in_use() {
        progress(app, version, "waiting", None);
        while in_use() {
            tokio::time::sleep(Duration::from_secs(1)).await;
        }
        let text = format!("Haakony Toolbox {version} is downloaded.\n\nInstall it and restart Toolbox now?");
        if !ask(app, TITLE, text, "Install and restart", "Later").await {
            *LATER.lock().unwrap() = Some(version.to_string());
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
