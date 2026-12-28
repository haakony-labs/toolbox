//! The app's state and the settings logic from main.cjs (start, state, update).

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};

use helpdesk_link::{LinkHandle, Status};
use serde_json::{Map, Value, json};

use crate::secrets::Secrets;
use crate::snippets::{self, Folder};

pub const VERSION: &str = env!("CARGO_PKG_VERSION");
pub const LANGUAGES: &[&str] = &["auto", "en", "no", "sv", "da", "de", "fr", "es"];

pub struct Paths {
    /// settings.json in Electron's userData folder, so settings and snippets carry over.
    pub config: PathBuf,
    pub snippets: PathBuf,
    pub models: PathBuf,
    /// OpenVINO's compiled copies of NPU encoders (encoder-cache, as Electron names it).
    pub encoder_cache: PathBuf,
}

pub struct Toolbox {
    pub paths: Paths,
    pub mac: bool,
    pub wayland: bool,
    pub settings: Mutex<Map<String, Value>>,
    pub tree: Mutex<Folder>,
    /// What `read_own` set aside at start: { "settings": name, "snippets": name }.
    pub damaged: Map<String, Value>,
    /// Where Linux plays sound and video from (media.rs), not set elsewhere.
    pub player: OnceLock<String>,
    pub secrets: Secrets,
    pub link: LinkHandle,
    pub link_status: Mutex<Status>,
    pub glossary: Mutex<Vec<String>>,
    pub inventory: Mutex<Option<crate::compute::Inventory>>,
    pub active: Mutex<String>,
    pub library: Mutex<std::sync::Arc<crate::library::Library>>,
    pub speech: crate::speech::Speech,
    /// Where phone calls are transcribed when it isn't here.
    pub route: crate::external::Route,
    pub phrases: std::sync::Arc<Mutex<crate::call::Phrases>>,
    /// The recording of the sample call that is playing.
    pub practice: Mutex<Vec<u8>>,
    pub session: Mutex<Option<crate::call::Session>>,
    /// A demo conversation started from HelpDesk is running.
    pub demo: std::sync::atomic::AtomicBool,
    pub pairing: Mutex<Option<helpdesk_link::Pairing>>,
    /// The browser page where the pairing under way is approved, to open it again.
    pub pairing_page: Mutex<String>,
    pub clips: crate::clips::Clips,
    pub quick: crate::quick::Quick,
    /// Active global shortcuts: the plugin's shortcut id (on Wayland just a number) to action.
    pub bound: Mutex<std::collections::HashMap<u32, String>>,
    /// Why an enabled shortcut is not active, by action (for the settings page). For an active one,
    /// the other keys the desktop gave it.
    pub unavailable: Mutex<Map<String, Value>>,
    /// Smoke and call tests: no global shortcuts.
    pub testing: bool,
    /// Set while a model downloads; storing true cancels it.
    pub downloading: Mutex<Option<std::sync::Arc<std::sync::atomic::AtomicBool>>>,
    /// Set while the device test runs; storing true cancels it.
    pub tester: Mutex<Option<std::sync::Arc<std::sync::atomic::AtomicBool>>>,
    pub switcher: crate::switching::Switcher,
    /// The Wayland clipboard session (portal.py), when turned on.
    pub portal: crate::portal::Bridge,
    /// The screen recording in progress.
    pub recording: crate::recorder::Slot,
}

#[cfg_attr(not(windows), allow(dead_code))]
pub fn read_json(file: &Path) -> Option<Value> {
    serde_json::from_slice(&fs::read(file).ok()?).ok()
}

/// Reads one of the user's own files. One that is there but can't be read is set aside under
/// another name: the next save would otherwise replace what was in it. The second value is that name.
pub fn read_own<T: serde::de::DeserializeOwned>(file: &Path) -> (Option<T>, Option<String>) {
    let error = match fs::read(file) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return (None, None),
        Err(e) => e.to_string(),
        // Notepad can put a byte order mark first. The log gets the place of the fault, never the text.
        Ok(bytes) => match serde_json::from_slice(bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&bytes)) {
            Ok(value) => return (Some(value), None),
            Err(e) => format!("{:?} error at line {} column {}", e.classify(), e.line(), e.column()),
        },
    };
    let stem = file.file_stem().unwrap_or_default().to_string_lossy();
    let name = format!("{stem} damaged {}.json", crate::library::stamp());
    crate::applog::write(&format!("could not read {}: {error}; kept as {name}", file.display()));
    let _ = fs::rename(file, file.with_file_name(&name));
    (None, Some(name))
}

/// Writes through a temporary file, readable only by the user, as writeJson in core.cjs does.
pub fn write_json(file: &Path, value: &impl serde::Serialize) -> Result<(), String> {
    let error = |e: std::io::Error| format!("Could not save {}: {e}", file.display());
    if let Some(parent) = file.parent() {
        fs::create_dir_all(parent).map_err(error)?;
    }
    let temporary = file.with_extension("json.tmp");
    let text = serde_json::to_string_pretty(value).map_err(|e| e.to_string())?;
    {
        let mut options = fs::OpenOptions::new();
        options.write(true).create(true).truncate(true);
        #[cfg(unix)]
        std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
        let mut handle = options.open(&temporary).map_err(error)?;
        std::io::Write::write_all(&mut handle, text.as_bytes()).map_err(error)?;
        // On the disk before it takes the old one's place, or losing power now leaves an empty file.
        handle.sync_all().map_err(error)?;
    }
    fs::rename(&temporary, file).map_err(error)
}

pub fn keys(wayland: bool) -> Map<String, Value> {
    let mut keys = Map::new();
    for (name, key) in [
        ("clipboard", "CommandOrControl+Alt+V"),
        ("screenshot", "CommandOrControl+Alt+S"),
        ("screenshotDelay", "CommandOrControl+Alt+Shift+S"),
        ("record", "CommandOrControl+Alt+R"),
        ("transcribe", "CommandOrControl+Alt+T"),
    ] {
        keys.insert(name.into(), json!(key));
    }
    if !wayland {
        keys.insert("nextWindow".into(), json!("Alt+F6"));
        keys.insert("previousWindow".into(), json!("Alt+Shift+F6"));
    }
    keys
}

/// Settings as `start()` reads them: defaults, then only the keys a current profile uses.
pub fn load_settings(saved: &Value, wayland: bool, max_threads: usize) -> Map<String, Value> {
    let defaults = keys(wayland);
    let mut settings = json!({
        "paths": {}, "cursor": true, "center": false, "minimized": true, "history": false, "keepImages": true,
        "keepFiles": true, "keys": defaults, "fps": 30, "login": false, "paste": false, "computeDevice": "auto",
        "cpuThreads": 0, "drafts": true, "speakers": false, "accuracy": false, "saveSound": false, "autoSave": false, "shotDelay": false,
        "finalModel": "", "finalDevice": "auto", "liveAuto": false, "finalAuto": false, "benchmarks": null,
        "autoMp4": false, "saveLive": false, "microphone": "", "output": "", "capacity": 10, "background": false,
        "shortcuts": false, "language": "auto", "model": "", "folder": "", "splitAfter": 60, "phone": null,
        "speechEngine": "local", "helpdesk": { "enabled": false, "url": "", "agent": "", "name": "" }
    });
    let settings = settings.as_object_mut().expect("object");
    if let Value::Object(saved) = saved {
        for (key, value) in settings.iter_mut() {
            if let Some(found) = saved.get(key) {
                *value = found.clone();
            }
        }
    }
    // A new profile starts on Automatic; one with a chosen model keeps it until told otherwise.
    if saved.get("liveAuto").is_none() {
        let fresh = settings["model"] == "";
        settings.insert("liveAuto".into(), json!(fresh));
        settings.insert("finalAuto".into(), json!(fresh));
    }
    let (device, threads) = crate::compute::preferences(settings, max_threads);
    settings.insert("computeDevice".into(), json!(device));
    settings.insert("cpuThreads".into(), json!(threads));
    let saved_keys = settings.get("keys").cloned().unwrap_or_default();
    let mut bindings = Map::new();
    let mut enabled = Map::new();
    for (name, default) in &defaults {
        let chosen = saved_keys.get(name).and_then(Value::as_str).filter(|s| !s.is_empty());
        bindings.insert(name.clone(), chosen.map_or(default.clone(), |s| json!(s)));
        let on = saved.get("enabled").and_then(|e| e.get(name)).and_then(Value::as_bool);
        enabled.insert(name.clone(), json!(on.unwrap_or(!name.ends_with("Window"))));
    }
    settings.insert("keys".into(), Value::Object(bindings));
    settings.insert("enabled".into(), Value::Object(enabled));
    let capacity = settings.get("capacity").and_then(Value::as_f64).unwrap_or(10.0);
    settings.insert("capacity".into(), json!(capacity.clamp(5.0, 30.0) as u64));
    if wayland {
        settings.insert("paste".into(), json!(false));
    }
    settings.clone()
}

fn status_json(status: &Status) -> Value {
    json!({
        "revision": status.revision, "state": status.state.as_str(), "agent": status.agent, "call": status.call, "screen": status.screen,
        "paused": status.paused, "error": status.error, "refused": status.refused, "warning": status.warning, "pending": status.pending,
        "engines": status.speech.as_ref().map(|offer| offer.engines.clone())
    })
}

/// The HelpDesk settings of the Windows (.NET) app's config.json, in this app's shape. Sending is
/// on only if both "Activate HelpDesk features" and "Send calls to HelpDesk" were on there.
#[cfg_attr(not(windows), allow(dead_code))]
pub fn dotnet_helpdesk(config: &Value) -> Option<Map<String, Value>> {
    let field = |key: &str| config.get(key).and_then(Value::as_str).unwrap_or_default().to_string();
    let url = helpdesk_link::check_url(&field("helpDeskUrl")).ok()?.url;
    let on = |key: &str| config.get(key).and_then(Value::as_bool).unwrap_or(false);
    let helpdesk = json!({
        "enabled": on("helpDeskFeatures") && on("helpDeskEnabled"), "url": url,
        "agent": field("helpDeskAgent").chars().take(64).collect::<String>(),
        "name": field("helpDeskName").chars().take(100).collect::<String>()
    });
    helpdesk.as_object().cloned()
}

impl Toolbox {
    pub fn library(&self) -> std::sync::Arc<crate::library::Library> {
        self.library.lock().unwrap().clone()
    }

    /// Glossary terms from the HelpDesk container, as Whisper's initial prompt.
    pub fn prompt_text(&self) -> String {
        let terms = self.glossary.lock().unwrap();
        if terms.is_empty() {
            return String::new();
        }
        let joined: String = terms.join(", ").chars().take(600).collect();
        format!("{joined}.")
    }

    pub fn settings(&self) -> Map<String, Value> {
        self.settings.lock().unwrap().clone()
    }

    pub fn setting(&self, key: &str) -> Value {
        self.settings.lock().unwrap().get(key).cloned().unwrap_or(Value::Null)
    }

    /// The language to transcribe. HelpDesk's demo conversation is in Norwegian whatever is chosen.
    pub fn language(&self) -> String {
        if self.demo.load(std::sync::atomic::Ordering::SeqCst) {
            return "no".into();
        }
        self.setting("language").as_str().unwrap_or("auto").into()
    }

    pub fn helpdesk(&self) -> Map<String, Value> {
        self.setting("helpdesk").as_object().cloned().unwrap_or_default()
    }

    /// Keeps the newest status: events and answers from the link arrive in any order.
    pub fn set_link_status(&self, status: Status) {
        let mut current = self.link_status.lock().unwrap();
        if status.revision >= current.revision {
            *current = status;
        }
    }

    /// The link's status for the screens, with why audio can't go to this HelpDesk.
    pub fn link_json(&self) -> Value {
        let mut status = status_json(&self.link_status.lock().unwrap());
        status["audioRefused"] = json!(crate::external::refused(self));
        status
    }

    /// The model for finished lines, when it is on, exists and differs from the live model.
    /// Profiles from before 0.18 kept this as "Best accuracy" (Large v3).
    pub fn final_model(&self) -> Option<PathBuf> {
        let settings = self.settings();
        let text = |key: &str| settings.get(key).and_then(Value::as_str).unwrap_or_default().to_string();
        let chosen = text("finalModel");
        let model = if !chosen.is_empty() {
            PathBuf::from(chosen)
        } else if settings.get("accuracy").and_then(Value::as_bool).unwrap_or(false) {
            crate::models::model_file(&self.paths.models, crate::models::LARGE)
        } else {
            return None;
        };
        (model.is_file() && model != Path::new(&text("model"))).then_some(model)
    }

    pub fn state(&self) -> Value {
        let settings = self.settings();
        let tree = self.tree.lock().unwrap();
        let helpdesk = self.helpdesk();
        let url = helpdesk.get("url").and_then(Value::as_str).unwrap_or_default().to_string();
        let mut hd = helpdesk.clone();
        hd.insert("token".into(), json!(!self.secrets.get("helpdesk").is_empty()));
        hd.insert("tokenMode".into(), json!(self.secrets.mode()));
        hd.insert("status".into(), self.link_json());
        hd.insert("base".into(), json!(helpdesk_link::base_of(&url)));
        let warning = if url.is_empty() {
            String::new()
        } else {
            helpdesk_link::check_url(&url).map(|c| c.warning).unwrap_or_default()
        };
        hd.insert("warning".into(), json!(warning));
        let final_model = self.final_model();
        let accurate = final_model.is_some();
        let (compute, compute_final, recommended) = {
            let inventory = self.inventory.lock().unwrap();
            let describe = |s: &Map<String, Value>| inventory.as_ref().map(|inventory| crate::compute::describe(s, inventory));
            let final_settings = crate::speech::final_settings(&settings, final_model.as_deref().unwrap_or(Path::new("")));
            (describe(&settings), describe(&final_settings), crate::tuning::picks(&settings, inventory.as_ref()))
        };
        json!({
            "mac": self.mac,
            "wayland": self.wayland,
            "accurate": accurate,
            "compute": compute,
            // What the last test suggests, and the speeds it asks for.
            "recommended": recommended,
            "speeds": { "live": crate::tuning::LIVE_SPEED, "final": crate::tuning::FINAL_SPEED },
            // The finished-lines model and where it runs (Speech settings, Finished lines).
            "final": { "model": final_model.map(|m| m.display().to_string()).unwrap_or_default(), "compute": compute_final },
            "portal": if self.wayland { self.portal.status() } else { Value::Null },
            "speakerReady": self.paths.models.join("campplus.onnx").exists(),
            "settings": settings,
            "shortcuts": self.bound.lock().unwrap().values().cloned().collect::<Vec<_>>(),
            "unavailable": self.unavailable.lock().unwrap().clone(),
            "folders": snippets::list_folders(&tree),
            "snippets": snippets::list_snippets(&tree),
            "root": self.library().root().display().to_string(),
            "packaged": crate::login::PACKAGED,
            "helpdesk": hd,
            "defaults": keys(self.wayland),
            "version": VERSION,
            "damaged": self.damaged,
            "player": self.player.get(),
            "models": crate::models::MODELS.iter().map(|(id, size, _)| {
                let file = self.paths.models.join(format!("ggml-{id}.bin"));
                // Bytes of NPU files this model still needs, 0 when it has them or none exist.
                let npu = crate::models::encoder_source(&file).filter(|_| crate::compute::encoder_for(&file).is_err()).map_or(0, |e| e.bytes());
                json!({ "id": id, "size": size, "cached": file.exists(), "path": file.display().to_string(), "npuBytes": npu })
            }).collect::<Vec<_>>(),
        })
    }

    /// Saves changes and returns the new state, as `update()` does.
    pub fn update(&self, changes: Map<String, Value>) -> Result<Value, String> {
        {
            let mut settings = self.settings.lock().unwrap();
            if let Some(login) = changes.get("login").and_then(Value::as_bool)
                && settings.get("login").and_then(Value::as_bool) != Some(login)
            {
                crate::login::set(login)?;
            }
            for (key, value) in changes {
                settings.insert(key, value);
            }
            // On Wayland paste needs the portal session, which doesn't outlive the app.
            if self.wayland {
                let mut saved = settings.clone();
                saved.insert("paste".into(), json!(false));
                write_json(&self.paths.config, &saved)?;
                if !self.portal.target() {
                    settings.insert("paste".into(), json!(false));
                }
            } else {
                write_json(&self.paths.config, &*settings)?;
            }
        }
        let keep = self.keep();
        if keep.history {
            self.clips.trim(&keep)
        } else {
            self.clips.clear();
            self.portal.stop();
            self.settings.lock().unwrap().insert("paste".into(), json!(false));
        }
        Ok(self.state())
    }

    /// What the clipboard history keeps, from the settings.
    pub fn keep(&self) -> crate::clips::Keep {
        let settings = self.settings.lock().unwrap();
        let on = |key: &str| settings.get(key).and_then(Value::as_bool).unwrap_or(false);
        crate::clips::Keep {
            history: on("history"),
            images: on("keepImages"),
            files: on("keepFiles"),
            capacity: settings.get("capacity").and_then(Value::as_u64).unwrap_or(10).clamp(5, 30) as usize,
        }
    }

    pub fn save_tree(&self, tree: Folder) -> Result<Value, String> {
        write_json(&self.paths.snippets, &tree)?;
        *self.tree.lock().unwrap() = tree;
        Ok(self.state())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn retired_settings_are_dropped_and_defaults_filled() {
        let saved = json!({ "language": "no", "retired": true, "keys": { "clipboard": "Alt+F1" }, "enabled": { "record": false }, "capacity": 99 });
        let settings = load_settings(&saved, false, 8);
        assert_eq!(settings["language"], "no");
        assert!(!settings.contains_key("retired"));
        assert_eq!(settings["keys"]["clipboard"], "Alt+F1");
        assert_eq!(settings["keys"]["record"], "CommandOrControl+Alt+R");
        assert_eq!(settings["enabled"]["record"], false);
        assert_eq!(settings["enabled"]["nextWindow"], false);
        assert_eq!(settings["capacity"], 30);
        let wayland = load_settings(&json!({ "paste": true }), true, 8);
        assert!(!wayland["keys"].as_object().unwrap().contains_key("nextWindow"));
        assert_eq!(wayland["paste"], false);
    }

    #[test]
    fn a_damaged_file_is_set_aside() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("snippets.json");
        assert_eq!(read_own::<Value>(&file), (None, None));
        write_json(&file, &json!({ "a": 1 })).unwrap();
        assert_eq!(read_own(&file), (Some(json!({ "a": 1 })), None));
        for text in ["", "{\"name\": \"My snip"] {
            fs::write(&file, text).unwrap();
            let (value, kept) = read_own::<Value>(&file);
            assert!(value.is_none() && !file.exists());
            assert_eq!(fs::read_to_string(dir.path().join(kept.unwrap())).unwrap(), text);
        }
        fs::write(&file, b"\xEF\xBB\xBF{}").unwrap();
        assert_eq!(read_own(&file), (Some(json!({})), None));
        // Readable JSON of another shape is no snippet tree either.
        fs::write(&file, "[1]").unwrap();
        assert!(read_own::<Folder>(&file).1.is_some());
    }

    #[test]
    fn windows_app_helpdesk_settings_carry_over() {
        let config = json!({ "helpDeskFeatures": true, "helpDeskEnabled": true, "helpDeskUrl": "wss://helpdesk.minihost.no/ws/toolbox",
            "helpDeskAgent": "kari", "helpDeskName": "Kari Nordmann", "theme": "dark" });
        assert_eq!(
            Value::Object(dotnet_helpdesk(&config).unwrap()),
            json!({ "enabled": true, "url": "wss://helpdesk.minihost.no/ws/toolbox", "agent": "kari", "name": "Kari Nordmann" })
        );
        let off = json!({ "helpDeskFeatures": false, "helpDeskEnabled": true, "helpDeskUrl": "ws://192.168.1.235:8700/ws/toolbox" });
        assert_eq!(dotnet_helpdesk(&off).unwrap()["enabled"], json!(false));
        assert!(dotnet_helpdesk(&json!({ "helpDeskUrl": "" })).is_none());
        assert!(dotnet_helpdesk(&json!({ "helpDeskUrl": "ws://helpdesk.example/ws/toolbox" })).is_none());
    }
}
