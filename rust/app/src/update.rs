//! Updates from the app's GitHub releases (Tauri's updater). Installed copies check a minute after
//! starting and then every six hours, and from the tray. A new version is offered in a dialog;
//! nothing is downloaded until the user says yes, and never during a call or a recording. The
//! updater verifies each download against the public key in tauri.conf.json.

use std::sync::{Arc, Mutex};
use std::time::Duration;

use tauri::AppHandle;
use tauri::Manager;
use tauri_plugin_dialog::{DialogExt, MessageDialogButtons, MessageDialogKind};
use tauri_plugin_updater::UpdaterExt;
use tokio::sync::oneshot;

use crate::toolbox::Toolbox;

pub const RELEASES: &str = "https://github.com/haakony-labs/toolbox/releases";

/// The version the user answered "Later" to; it isn't offered again until the next start.
static LATER: Mutex<Option<String>> = Mutex::new(None);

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

fn busy(app: &AppHandle) -> bool {
    app.try_state::<Arc<Toolbox>>()
        .is_some_and(|t| !t.active.lock().unwrap().is_empty() || t.recording.lock().unwrap().is_some())
}

/// Looks for a new version. `manual` (from the tray) also reports "up to date" and errors.
pub async fn check(app: &AppHandle, manual: bool) {
    const TITLE: &str = "Haakony Toolbox update";
    let found = match app.updater() {
        Ok(updater) => updater.check().await.map_err(|e| e.to_string()),
        Err(e) => Err(e.to_string()),
    };
    let update = match found {
        Ok(Some(update)) => update,
        Ok(None) => {
            if manual {
                tell(app, TITLE, format!("You have the newest version, {}.", env!("CARGO_PKG_VERSION")), MessageDialogKind::Info);
            }
            return;
        }
        Err(error) => {
            crate::applog::write(&format!("update check failed: {error}"));
            if manual {
                tell(app, TITLE, format!("Could not check for updates: {error}"), MessageDialogKind::Error);
            }
            return;
        }
    };
    if !manual && (busy(app) || LATER.lock().unwrap().as_deref() == Some(update.version.as_str())) {
        return;
    }
    let text = format!(
        "Haakony Toolbox {} is available. You have {}.\n\nInstall it and restart Toolbox now?",
        update.version, update.current_version
    );
    if app.state::<crate::editors::Editors>().count() > 0 {
        // Restarting would drop unsaved screenshots.
        if manual {
            tell(app, TITLE, format!("Haakony Toolbox {} is available. Close the open screenshots first.", update.version), MessageDialogKind::Info);
        }
        return;
    }
    if !ask(app, TITLE, text, "Install and restart", "Later").await {
        *LATER.lock().unwrap() = Some(update.version.clone());
        return;
    }
    crate::applog::write(&format!("installing {}", update.version));
    match install(&update).await {
        Ok(true) => app.restart(),
        Ok(false) => crate::applog::write("update cancelled at the password prompt"),
        Err(error) => {
            crate::applog::write(&format!("update failed: {error}"));
            let text = format!("The update could not be installed: {error}\n\nOpen the download page?");
            if ask(app, TITLE, text, "Open downloads", "Close").await {
                let _ = open::that_detached(RELEASES);
            }
        }
    }
}

/// Downloads the update, checks its signature and installs it. False when the user closed the
/// password prompt.
async fn install(update: &tauri_plugin_updater::Update) -> Result<bool, String> {
    let bytes = update.download(|_, _| {}, || {}).await.map_err(|e| e.to_string())?;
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
