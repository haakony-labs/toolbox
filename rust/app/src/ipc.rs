//! The renderer's calls (window.toolbox.*), routed by channel name as ipcMain.handle does in
//! main.cjs. Channels not ported yet answer with an error the screens show as a notice.

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

use helpdesk_link::{CallStart, Config, FinalLine};
use serde_json::{Map, Value, json};
use tauri::{AppHandle, Emitter, Manager, State};

use crate::snippets::{self, Place, SnippetValue};
use crate::toolbox::{LANGUAGES, Toolbox};

fn arg(args: &[Value], index: usize) -> Value {
    args.get(index).cloned().unwrap_or(Value::Null)
}

fn text(value: &Value, max: usize) -> String {
    value.as_str().map(|s| s.chars().take(max).collect()).unwrap_or_default()
}

fn flag(value: &Value) -> bool {
    match value {
        Value::Bool(b) => *b,
        Value::Null => false,
        Value::Number(n) => n.as_f64().is_some_and(|n| n != 0.0),
        Value::String(s) => !s.is_empty(),
        _ => true,
    }
}

fn place(value: Value) -> Result<Option<Place>, String> {
    if value.is_null() {
        return Ok(None);
    }
    serde_json::from_value(value).map(Some).map_err(|_| "Unexpected item.".to_string())
}

fn shortcut_valid(value: &str) -> bool {
    let function = |key: &str, range: std::ops::RangeInclusive<u32>| {
        key.strip_prefix('F')
            .and_then(|digits| digits.parse::<u32>().ok().filter(|n| n.to_string() == digits))
            .is_some_and(|n| range.contains(&n))
    };
    if function(value, 13..=24) {
        return true;
    }
    let mut parts: Vec<&str> = value.split('+').collect();
    let Some(key) = parts.pop() else { return false };
    let key_ok = (key.len() == 1 && key.chars().all(|c| c.is_ascii_uppercase() || c.is_ascii_digit())) || function(key, 1..=24);
    key_ok && !parts.is_empty() && parts.iter().all(|m| matches!(*m, "CommandOrControl" | "Alt" | "Shift" | "Super"))
}

/// The settings form, checked the way the `settings` handler in main.cjs checks it.
fn settings_changes(toolbox: &Toolbox, s: &Value) -> Result<Map<String, Value>, String> {
    let defaults = crate::toolbox::keys(toolbox.wayland);
    let mut bindings = Map::new();
    let mut enabled = Map::new();
    for name in defaults.keys() {
        let value = s["keys"][name].as_str().unwrap_or_default();
        if !shortcut_valid(value) {
            return Err("Invalid shortcut".into());
        }
        bindings.insert(name.clone(), json!(value));
        enabled.insert(name.clone(), json!(flag(&s["enabled"][name])));
    }
    let unique: std::collections::HashSet<&Value> = bindings.values().collect();
    if unique.len() != defaults.len() {
        return Err("Choose a different shortcut for each tool.".into());
    }
    let number = |key: &str| s[key].as_f64().or_else(|| s[key].as_str().and_then(|v| v.parse().ok()));
    let fps = number("fps").filter(|f| [15.0, 30.0, 60.0].contains(f)).unwrap_or(30.0) as u64;
    let split = number("splitAfter").filter(|f| [0.0, 30.0, 60.0, 120.0, 300.0].contains(f)).unwrap_or(60.0) as u64;
    let capacity = number("capacity").filter(|c| *c != 0.0).unwrap_or(10.0).clamp(5.0, 30.0) as u64;
    let language = s["language"].as_str().filter(|l| LANGUAGES.contains(l)).unwrap_or("auto");
    let engine = s["speechEngine"].as_str().and_then(helpdesk_speech::Engine::parse).map_or("local", |e| e.as_str());
    // A running session keeps its processor choice.
    let busy = !toolbox.active.lock().unwrap().is_empty();
    let source = if busy { Value::Object(toolbox.settings()) } else { s.clone() };
    let (device, threads) = crate::compute::preferences(source.as_object().unwrap_or(&Map::new()), crate::compute::max_threads());
    let before = toolbox.settings();
    let saved = |key: &str| before.get(key).cloned().unwrap_or(Value::Null);
    let final_device = source["finalDevice"].as_str().filter(|d| crate::compute::valid_device(d)).unwrap_or("auto").to_string();
    // Only a model Toolbox downloaded or one picked with the file dialog; anything else keeps what was saved.
    let known = |value: &Value| {
        value.as_str().filter(|p| !p.is_empty()).is_some_and(|p| {
            let listed = crate::models::MODELS.iter().any(|(id, ..)| crate::models::model_file(&toolbox.paths.models, id) == Path::new(p));
            (listed || saved("model") == p || saved("finalModel") == p) && Path::new(p).is_file()
        })
    };
    let model = if known(&source["model"]) { source["model"].clone() } else { saved("model") };
    // "" turns finished lines off. A form without the field leaves them, and "Best accuracy" from before 0.18, alone.
    let (final_model, accuracy) = match source.get("finalModel") {
        Some(chosen) if chosen == "" || known(chosen) => (chosen.clone(), json!(false)),
        _ => (saved("finalModel"), saved("accuracy")),
    };
    let speaker = toolbox.paths.models.join("campplus.onnx");
    let changes = json!({
        "keys": bindings, "enabled": enabled,
        "minimized": flag(&s["minimized"]), "cursor": flag(&s["cursor"]), "center": flag(&s["center"]),
        "keepImages": flag(&s["keepImages"]), "keepFiles": flag(&s["keepFiles"]), "login": flag(&s["login"]),
        "paste": (!toolbox.wayland || toolbox.portal.target()) && flag(&s["paste"]), "fps": fps,
        "microphone": text(&s["microphone"], 512), "output": text(&s["output"], 512),
        "computeDevice": device, "cpuThreads": threads,
        "drafts": flag(&s["drafts"]), "speakers": flag(&s["speakers"]) && speaker.exists(),
        "accuracy": accuracy, "saveSound": flag(&s["saveSound"]),
        "model": model, "finalModel": final_model, "finalDevice": final_device,
        "liveAuto": flag(&source["liveAuto"]), "finalAuto": flag(&source["finalAuto"]),
        "autoSave": flag(&s["autoSave"]), "shotDelay": flag(&s["shotDelay"]), "autoMp4": flag(&s["autoMp4"]), "saveLive": flag(&s["saveLive"]),
        "splitAfter": split, "history": flag(&s["history"]), "capacity": capacity,
        "shortcuts": flag(&s["shortcuts"]), "background": flag(&s["background"]), "language": language, "speechEngine": engine
    });
    Ok(changes.as_object().cloned().unwrap_or_default())
}

pub async fn configure_link(toolbox: &Toolbox) {
    let helpdesk = toolbox.helpdesk();
    let get = |key: &str| helpdesk.get(key).and_then(Value::as_str).unwrap_or_default().to_string();
    let config = Config {
        enabled: helpdesk.get("enabled").and_then(Value::as_bool).unwrap_or(false),
        url: get("url"),
        agent: get("agent"),
        token: toolbox.secrets.get("helpdesk"),
    };
    let enabled = config.enabled;
    let status = match toolbox.link.configure(config).await {
        Ok(status) => status,
        Err(_) => toolbox.link.configure(Config::default()).await.unwrap_or_default(),
    };
    toolbox.set_link_status(status);
    if !enabled {
        toolbox.glossary.lock().unwrap().clear();
    }
}

/// Samples sent by the screens: an array (imports), a phrase reference from a live session
/// ({ ref: { phrase, input } }) or a part of the sample call that is playing
/// ({ sample: { channel, from, to } }).
fn samples_of(toolbox: &Toolbox, value: &Value) -> Result<Vec<f32>, String> {
    if let Some(list) = value.as_array() {
        if list.is_empty() || list.len() > toolbox_speech::MAX_SAMPLES {
            return Err("Invalid audio chunk.".into());
        }
        return list.iter().map(|v| v.as_f64().map(|f| f as f32).ok_or_else(|| "Invalid audio chunk.".to_string())).collect();
    }
    let part = &value["sample"];
    if let (Some(channel), Some(from), Some(to)) = (part["channel"].as_u64(), part["from"].as_u64(), part["to"].as_u64()) {
        return crate::models::sample_part(&toolbox.practice.lock().unwrap(), channel as usize, from as usize, to as usize);
    }
    let reference = &value["ref"];
    let (Some(phrase), Some(input)) = (reference["phrase"].as_u64(), reference["input"].as_u64()) else {
        return Err("Invalid audio chunk.".into());
    };
    toolbox
        .phrases
        .lock()
        .unwrap()
        .get(phrase, input as usize)
        .ok_or_else(|| "That phrase is no longer kept.".to_string())
}

fn warner(app: &AppHandle, model: &Path) -> crate::speech::Warn {
    let app = app.clone();
    let model = model.to_path_buf();
    Box::new(move |message, file| {
        crate::applog::notify(&app, "speechWarning", message);
        if file == model {
            let _ = app.emit("cpuFallback", ());
        }
    })
}

/// Finished lines go through their own model (often Large v3) while the live model keeps drafting.
fn accurate(toolbox: &Toolbox) -> bool {
    toolbox.final_model().is_some()
}

enum Pick {
    Folder,
    Model,
}

/// A folder, or a whisper.cpp model file; None when the dialog is closed.
async fn pick(app: &AppHandle, what: Pick) -> Option<PathBuf> {
    use tauri_plugin_dialog::DialogExt;
    let (tx, rx) = tokio::sync::oneshot::channel();
    let mut dialog = app.dialog().file();
    if let Some(window) = app.get_webview_window("main") {
        dialog = dialog.set_parent(&window);
    }
    let done = move |path: Option<tauri_plugin_dialog::FilePath>| {
        let _ = tx.send(path.and_then(|p| p.into_path().ok()));
    };
    match what {
        Pick::Folder => dialog.set_can_create_directories(true).pick_folder(done),
        Pick::Model => dialog.set_title("Choose a whisper.cpp model").add_filter("Whisper GGML model", &["bin"]).pick_file(done),
    }
    rx.await.ok().flatten()
}

/// A PNG in the library, by name.
fn capture_file(toolbox: &Toolbox, name: &Value) -> Result<PathBuf, String> {
    let name = text(name, 200);
    if !name.ends_with(".png") {
        return Err("Select a PNG image.".into());
    }
    toolbox.library().resolve(&name)
}

async fn save_dialog(app: &AppHandle, parent: &str) -> Option<PathBuf> {
    use tauri_plugin_dialog::DialogExt;
    let (tx, rx) = tokio::sync::oneshot::channel();
    // Named after the time, so the next one doesn't ask to replace this one.
    let name = format!("Screenshot {}.png", chrono::Local::now().format("%Y-%m-%d %H.%M.%S"));
    let mut dialog = app.dialog().file().set_file_name(name).add_filter("PNG", &["png"]).add_filter("JPEG", &["jpg", "jpeg"]);
    if let Some(window) = app.get_webview_window(parent) {
        dialog = dialog.set_parent(&window);
    }
    dialog.save_file(move |path| {
        let _ = tx.send(path.and_then(|p| p.into_path().ok()));
    });
    rx.await.ok().flatten()
}

/// Whether a picture saved under this name is a JPEG, or None for a name that says neither: it
/// then gets ".png", so other programs open it.
fn picture_kind(path: &Path) -> Option<bool> {
    match path.extension().and_then(|e| e.to_str()).unwrap_or_default().to_ascii_lowercase().as_str() {
        "jpg" | "jpeg" => Some(true),
        "png" => Some(false),
        _ => None,
    }
}

/// Lists the compute devices into toolbox.inventory. Callers that arrive while a scan runs share
/// its result, like scanDevices in main.cjs: two workers listing Metal devices at once can hang.
async fn scan_devices(toolbox: &Arc<Toolbox>) -> Result<(), String> {
    static SCAN: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
    static SCANS: AtomicU64 = AtomicU64::new(0);
    let before = SCANS.load(Ordering::SeqCst);
    let _scan = SCAN.lock().await;
    if SCANS.load(Ordering::SeqCst) != before && toolbox.inventory.lock().unwrap().is_some() {
        return Ok(());
    }
    let trace = std::env::var_os("TOOLBOX_TRACE").is_some();
    let (worker, npu) = (crate::compute::gpu_worker_path(), crate::compute::npu_worker_path());
    if trace {
        eprintln!("devices: listing with {worker:?} and {npu:?}");
    }
    let inventory = blocking(move || crate::compute::discover(worker.as_deref(), npu.as_deref())).await?;
    *toolbox.inventory.lock().unwrap() = Some(inventory);
    SCANS.fetch_add(1, Ordering::SeqCst);
    if trace {
        eprintln!("devices: listed");
    }
    Ok(())
}

/// A practice-call file from the screens built into the app (samples/wattn/...).
fn sample(app: &AppHandle, name: &str) -> Result<Vec<u8>, String> {
    app.asset_resolver()
        .get(format!("samples/wattn/{name}"))
        .map(|asset| asset.bytes)
        .ok_or_else(|| "The practice recordings are missing from this build.".to_string())
}

/// Runs 8 seconds of the practice call on the chosen device, with no CPU fallback, as
/// testDevice in main.cjs does.
async fn device_test(app: &AppHandle, toolbox: &Arc<Toolbox>) -> Result<Value, String> {
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let busy = !toolbox.active.lock().unwrap().is_empty() || toolbox.downloading.lock().unwrap().is_some();
        let inventory_missing = toolbox.inventory.lock().unwrap().is_none();
        let mut tester = toolbox.tester.lock().unwrap();
        if busy || tester.is_some() || inventory_missing {
            return Err("Wait for the current task to finish.".into());
        }
        *tester = Some(cancel.clone());
    }
    let mut settings = toolbox.settings();
    settings.insert("language".into(), json!("no"));
    let (options, device) = {
        let inventory = toolbox.inventory.lock().unwrap();
        let inventory = inventory.as_ref().expect("checked above");
        let processor = crate::speech::Processor::new(&settings, inventory, "no", &toolbox.paths.encoder_cache, None);
        let model = PathBuf::from(settings.get("model").and_then(Value::as_str).unwrap_or_default());
        let device = crate::compute::describe(&settings, inventory)["current"]["name"].clone();
        (processor.test_options(&model), device)
    };
    let wav = sample(app, "audio/01-regning.wav");
    let stop = cancel.clone();
    let result = blocking(move || -> Result<Value, String> {
        let mut options = options?;
        options.cancel = Some(stop.clone());
        if !options.model.is_file() {
            return Err("Download or choose a Whisper model in Settings first.".into());
        }
        let samples = crate::models::test_sample(&wav?)?;
        let start = std::time::Instant::now();
        let cancelled = |e: toolbox_speech::Error| if e.0 == toolbox_speech::client::CANCELLED { Ok(json!({ "cancelled": true })) } else { Err(e.0) };
        let mut worker = match toolbox_speech::Worker::start(&options) {
            Ok(worker) => worker,
            Err(e) => return cancelled(e),
        };
        if stop.load(Ordering::SeqCst) {
            return Ok(json!({ "cancelled": true }));
        }
        let text = match worker.transcribe(&samples) {
            Ok(text) => text,
            Err(e) => return cancelled(e),
        };
        worker.stop();
        if stop.load(Ordering::SeqCst) {
            return Ok(json!({ "cancelled": true }));
        }
        if text.trim().is_empty() {
            return Err("No words recognized in the test sample.".into());
        }
        Ok(json!({ "seconds": start.elapsed().as_secs_f64(), "text": text }))
    })
    .await;
    toolbox.tester.lock().unwrap().take();
    let mut answer = result??;
    if answer.get("seconds").is_some() {
        answer["device"] = device;
    }
    Ok(answer)
}

async fn blocking<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static) -> Result<T, String> {
    tauri::async_runtime::spawn_blocking(work).await.map_err(|e| e.to_string())
}

fn end_processor(toolbox: &Toolbox) {
    toolbox.speech.cancel_draft.store(true, Ordering::SeqCst);
    let model = PathBuf::from(toolbox.setting("model").as_str().unwrap_or_default());
    if let Some(summary) = crate::speech::session_summary(&toolbox.speech, &model) {
        crate::applog::write(&summary);
    }
    toolbox.speech.processor.lock().unwrap().take();
}

async fn speech(app: &AppHandle, toolbox: Arc<Toolbox>, args: &[Value]) -> Result<Value, String> {
    let practice = *toolbox.active.lock().unwrap() == "practice";
    let model = PathBuf::from(toolbox.setting("model").as_str().unwrap_or_default());
    let warn = warner(app, &model);
    let input = arg(args, 0);
    if input.is_null() {
        end_processor(&toolbox);
        let settings = toolbox.settings();
        let inventory_missing = toolbox.inventory.lock().unwrap().is_none();
        if inventory_missing {
            scan_devices(&toolbox).await?;
        }
        let language = if practice { "no".to_string() } else { toolbox.language() };
        let mut processor = {
            let inventory = toolbox.inventory.lock().unwrap();
            crate::speech::Processor::new(&settings, inventory.as_ref().expect("discovered"), &language, &toolbox.paths.encoder_cache, toolbox.final_model())
        };
        let prompt = toolbox.prompt_text();
        processor.set_prompt(&prompt);
        // A call transcribed outside needs no model here; one that is here starts if it has to.
        let outside = !practice && crate::external::is_open(&toolbox);
        let processor = if outside { processor } else { blocking(move || processor.worker(&model, &warn).map(|_| processor)).await?? };
        {
            let mut slot = toolbox.speech.processor.lock().unwrap();
            let processor = slot.insert(processor);
            // HelpDesk's words may have come while the model loaded.
            let latest = toolbox.prompt_text();
            if latest != prompt {
                processor.set_prompt(&latest);
            }
        }
        let speech = toolbox.clone();
        if let Err(error) = blocking(move || crate::speech::open_detector(&speech.speech)).await? {
            crate::applog::write(&format!("sound without speech is transcribed too: {error}"));
        }
        toolbox.speech.voices.lock().unwrap().take();
        if !practice && settings.get("speakers").and_then(Value::as_bool).unwrap_or(false) {
            let file = toolbox.paths.models.join("campplus.onnx");
            let opened = match crate::speech::onnx_runtime() {
                Some(library) => blocking(move || toolbox_speakers::model::Recognizer::open(&library, &file)).await?,
                None => Err("ONNX Runtime is missing from this build.".into()),
            };
            match opened {
                Ok(voices) => *toolbox.speech.voices.lock().unwrap() = Some(voices),
                Err(error) => {
                    crate::applog::notify(app, "speechWarning", format!("Speaker labels are off: {error}"));
                }
            }
        }
        return Ok(Value::Null);
    }
    if toolbox.speech.processor.lock().unwrap().is_none() {
        return Err("Start transcription first.".into());
    }
    let preview = arg(args, 1);
    let quick = preview.as_str() == Some("quick");
    let live = flag(&preview) && !quick;
    // The live model's whole sentence is replaced soon too. With the language on automatic it takes
    // the full pass, which hears the language for the live text that follows.
    let light = live || (quick && (practice || toolbox.language() != "auto"));
    let samples = match samples_of(&toolbox, &input) {
        // A slow pass outlived the audio kept for it; a newer one follows.
        Err(_) if live => return Ok(json!("")),
        samples => samples?,
    };
    // Only the microphone is never a phone line.
    let telephone = input["ref"]["input"].as_u64().and_then(|i| toolbox.phrases.lock().unwrap().side(i as usize)) != Some(helpdesk_speech::Side::Agent);
    let (heard, sound) = (toolbox.clone(), samples.clone());
    if !blocking(move || crate::speech::spoken(&heard.speech, &sound, telephone)).await? {
        if !flag(&preview) {
            toolbox.speech.unspoken.fetch_add(1, Ordering::SeqCst);
        }
        return Ok(json!(""));
    }
    let run = |model: PathBuf, warn: crate::speech::Warn| {
        let toolbox = toolbox.clone();
        let samples = samples.clone();
        blocking(move || crate::speech::run(&toolbox.speech, &model, &samples, light, &warn))
    };
    // A sample call runs like a real one, except that its audio never leaves this PC.
    if quick && !practice && crate::external::is_open(&toolbox) {
        return Ok(json!(""));
    }
    let end = !flag(&preview);
    if !practice
        && (end || toolbox.setting("drafts").as_bool().unwrap_or(true))
        && let Some(text) = crate::external::transcribe(app, &toolbox, &input, &samples, end).await
    {
        return Ok(json!(text));
    }
    // The whole sentence from the live model at once, shown while Large v3 corrects it.
    if quick {
        return if accurate(&toolbox) { run(model, warn).await?.map(Value::String) } else { Ok(json!("")) };
    }
    if flag(&preview) {
        let speech = &toolbox.speech;
        if !toolbox.setting("drafts").as_bool().unwrap_or(true) || speech.drafting.swap(true, Ordering::SeqCst) {
            return Ok(json!(""));
        }
        speech.cancel_draft.store(false, Ordering::SeqCst);
        let result = run(model, warn).await;
        speech.drafting.store(false, Ordering::SeqCst);
        // Drafts are disposable; final recognition reports any error.
        let text = result.ok().and_then(Result::ok).unwrap_or_default();
        return Ok(json!(if speech.cancel_draft.load(Ordering::SeqCst) { String::new() } else { text }));
    }
    if let Some(finished) = toolbox.final_model() {
        match run(finished, warner(app, &model)).await? {
            Ok(text) => return Ok(json!(text)),
            Err(_) => {
                crate::applog::notify(app, "speechWarning", "The finished-lines model failed. Using the live model for this phrase.");
            }
        }
    }
    toolbox.speech.cancel_draft.store(true, Ordering::SeqCst);
    run(model, warn).await?.map(Value::String)
}

/// Inputs for a live session from the labels the screen asks for and the Speech settings.
fn session_inputs(toolbox: &Toolbox, labels: &[String], phone: bool) -> Result<Vec<crate::call::Input>, String> {
    use toolbox_audio::capture::Source;
    let setting = |key: &str| toolbox.setting(key).as_str().filter(|s| !s.is_empty()).map(String::from);
    let phone_device = toolbox.setting("phone");
    if phone && phone_device["input"].as_str().is_none_or(str::is_empty) {
        return Err("Choose a phone device in Speech settings first.".into());
    }
    labels
        .iter()
        .map(|label| {
            let source = match (label.as_str(), phone) {
                ("Me", true) => Source::Microphone(phone_device["input"].as_str().map(String::from)),
                ("Them", true) => Source::Loopback(phone_device["id"].as_str().map(String::from)),
                ("Me", false) => Source::Microphone(setting("microphone")),
                ("Them", false) => match setting("output") {
                    Some(device) => Source::Microphone(Some(device)),
                    None => Source::Loopback(None),
                },
                _ => return Err("Unknown input.".to_string()),
            };
            Ok(crate::call::Input { label: label.clone(), source })
        })
        .collect()
}

/// GNOME's same-app switching on Wayland: its state, or turned on or off.
async fn window_keys(toolbox: &Toolbox, change: Value) -> Result<Value, String> {
    #[cfg(target_os = "linux")]
    {
        let gnome = std::env::var("XDG_CURRENT_DESKTOP").is_ok_and(|d| d.to_lowercase().contains("gnome"));
        if !toolbox.wayland || !gnome {
            return Ok(Value::Null);
        }
        let change = change.as_bool();
        blocking(move || {
            let mut exec = |args: &[&str]| crate::switching::gnome::gsettings(args);
            if change.is_some() {
                crate::switching::gnome::bindings(change, &mut exec)?;
            }
            crate::switching::gnome::bindings(None, &mut exec)
        })
        .await?
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = (toolbox, change);
        Ok(Value::Null)
    }
}

fn not_ported(channel: &str) -> String {
    format!("{channel} is not in the Rust build yet.")
}

#[tauri::command]
pub async fn ipc(
    app: AppHandle,
    webview: tauri::Webview,
    toolbox: State<'_, Arc<Toolbox>>,
    channel: String,
    args: Vec<Value>,
) -> Result<Value, String> {
    let toolbox = toolbox.inner().clone();
    // TOOLBOX_TRACE=1 logs each call and its end, to find one that never answers.
    let trace = std::env::var_os("TOOLBOX_TRACE").is_some();
    if trace {
        eprintln!("ipc {channel} from {}", webview.label());
    }
    let name = channel.clone();
    let result = dispatch(app, webview, toolbox, channel, args).await;
    if trace {
        eprintln!("ipc {name} done ({})", if result.is_ok() { "ok" } else { "error" });
    }
    if let Err(error) = &result {
        crate::applog::write(&format!("{name} failed: {error}"));
    }
    result
}

async fn dispatch(app: AppHandle, webview: tauri::Webview, toolbox: Arc<Toolbox>, channel: String, args: Vec<Value>) -> Result<Value, String> {
    if !crate::channels::CALLS.contains(&channel.as_str()) && !crate::channels::NATIVE_CALLS.contains(&channel.as_str()) {
        return Err("Unknown call.".into());
    }
    // The picker may only choose, close and remove entries, as handle() in main.cjs allows. A
    // screenshot editor may save and copy its picture, and says when it is shown and closed.
    let from = webview.label().to_string();
    let from_editor = from.starts_with("editor-");
    let allowed = match from.as_str() {
        "main" => !["editorReady", "editorClose"].contains(&channel.as_str()),
        "picker" => ["pick", "dismiss", "remove"].contains(&channel.as_str()),
        _ => from_editor && ["state", "editorReady", "editorClose"].contains(&channel.as_str()),
    };
    if !allowed {
        return Err("Unexpected sender".into());
    }
    let window = app.get_webview_window("main");
    match channel.as_str() {
        "state" if from_editor => Ok(crate::editors::state(&app, &toolbox, &from)),
        "state" => Ok(toolbox.state()),
        "settings" => {
            let changes = settings_changes(&toolbox, &arg(&args, 0))?;
            let updated = toolbox.update(crate::tuning::with_automatic(&toolbox, changes));
            crate::sync_login_item(&app);
            updated?;
            crate::quick::register(&app, &toolbox);
            crate::quick::refresh(&app, &toolbox, false);
            Ok(toolbox.state())
        }
        "quick" => crate::quick::open(&app, &toolbox).await.map(|_| Value::Null),
        "pick" => {
            let index = arg(&args, 1).as_u64().map(|i| i as usize);
            crate::quick::pick(&app, &toolbox, text(&arg(&args, 0), 100), index).await
        }
        "dismiss" => {
            crate::quick::dismiss(&app);
            Ok(Value::Null)
        }
        "windowKeys" => window_keys(&toolbox, arg(&args, 0)).await,
        "waylandSession" => {
            if !toolbox.wayland {
                return Err("Requires Wayland.".into());
            }
            toolbox.settings.lock().unwrap().insert("paste".into(), json!(false));
            if flag(&arg(&args, 0)) {
                toolbox.portal.start(&app, &toolbox)?;
            } else {
                toolbox.portal.stop();
            }
            Ok(toolbox.state())
        }
        "history" => Ok(toolbox.clips.list()),
        "remove" => {
            toolbox.clips.remove(&text(&arg(&args, 0), 100));
            let _ = app.emit("changed", ());
            crate::quick::refresh(&app, &toolbox, false);
            Ok(Value::Null)
        }
        "clear" => {
            toolbox.clips.clear();
            let _ = app.emit("changed", ());
            Ok(Value::Null)
        }
        "copy" => {
            let id = text(&arg(&args, 0), 100);
            let (clips, keep) = (toolbox.clone(), toolbox.keep());
            blocking(move || clips.clips.copy(&id, &keep)).await??;
            let _ = app.emit("changed", ());
            Ok(Value::Null)
        }
        "snippet" => {
            let template = text(&arg(&args, 0), 100_000);
            let (clips, keep) = (toolbox.clone(), toolbox.keep());
            let back = blocking(move || clips.clips.snippet(&template, &keep)).await??;
            let _ = app.emit("changed", ());
            Ok(json!(back))
        }
        "copyFile" => {
            let file = toolbox.library().resolve(&text(&arg(&args, 0), 200))?;
            let (clips, keep) = (toolbox.clone(), toolbox.keep());
            blocking(move || clips.clips.put(crate::clips::Kind::Files, file.display().to_string().into_bytes(), &keep)).await??;
            let _ = app.emit("changed", ());
            Ok(Value::Null)
        }
        "edit" => {
            let old = place(arg(&args, 0))?;
            let value: Option<SnippetValue> =
                if arg(&args, 1).is_null() { None } else { Some(serde_json::from_value(arg(&args, 1)).map_err(|_| "Unexpected snippet.")?) };
            let tree = snippets::edit_snippet(&toolbox.tree.lock().unwrap(), old, value)?;
            toolbox.save_tree(tree)
        }
        "editFolder" => {
            let old = place(arg(&args, 0))?;
            let name = arg(&args, 1);
            let tree = snippets::edit_folder(&toolbox.tree.lock().unwrap(), old, name.as_str())?;
            toolbox.save_tree(tree)
        }
        "show" => {
            if let Some(window) = window {
                let _ = window.unminimize();
                let _ = window.show();
                let _ = window.set_focus();
            }
            Ok(Value::Null)
        }
        "minimize" => {
            if let Some(window) = window {
                let _ = window.minimize();
            }
            Ok(Value::Null)
        }
        "activity" => {
            *toolbox.active.lock().unwrap() = text(&arg(&args, 0), 40);
            Ok(Value::Null)
        }
        "quit" => {
            crate::leave::quit(&app);
            Ok(Value::Null)
        }
        // How many transcripts are not saved, and the answer to the question about them.
        "unsaved" => {
            app.state::<crate::leave::Leave>().set_unsaved(arg(&args, 0).as_u64().unwrap_or(0) as usize);
            Ok(Value::Null)
        }
        "leave" => {
            app.state::<crate::leave::Leave>().answer(flag(&arg(&args, 0)));
            Ok(Value::Null)
        }
        "typing" => {
            app.state::<crate::leave::Leave>().set_typing(flag(&arg(&args, 0)));
            Ok(Value::Null)
        }
        "answerUpdate" => {
            crate::update::answer(flag(&arg(&args, 0)));
            Ok(Value::Null)
        }
        "checkUpdate" => crate::update::look(&app).await.map(|version| json!(version)),
        "copyText" => {
            let value = text(&arg(&args, 0), 10_000_000);
            let (clips, keep) = (toolbox.clone(), toolbox.keep());
            blocking(move || clips.clips.put(crate::clips::Kind::Text, value.into_bytes(), &keep)).await??;
            let _ = app.emit("changed", ());
            Ok(Value::Null)
        }
        "tools" => Ok(json!({
            "speech": crate::compute::worker_path().is_some(),
            "ffmpeg": crate::library::has_ffmpeg(),
            "sound": true
        })),
        "devices" => {
            scan_devices(&toolbox).await?;
            let settings = toolbox.settings();
            let inventory = toolbox.inventory.lock().unwrap();
            Ok(crate::compute::describe(&settings, inventory.as_ref().expect("scanned")))
        }
        "phoneDevices" => Ok(json!(blocking(crate::call::phone_devices).await??)),
        "sampleCall" => String::from_utf8(sample(&app, "transcript.txt")?)
            .map(Value::String)
            .map_err(|_| "The practice transcript is damaged.".to_string()),
        // "Activate HelpDesk features". It can be on before this PC is connected: the screens then
        // ask to connect.
        "helpdeskConfig" => {
            let s = arg(&args, 0);
            let mut helpdesk = toolbox.helpdesk();
            helpdesk.insert("enabled".into(), json!(flag(&s["enabled"])));
            // Kept with the address, so another HelpDesk has to ask again.
            if let Some(demo) = s["demo"].as_bool() {
                helpdesk.insert("demo".into(), json!(demo));
            }
            if !flag(&s["enabled"])
                && let Some(pairing) = toolbox.pairing.lock().unwrap().as_ref()
            {
                pairing.cancel();
            }
            toolbox.update(Map::from_iter([("helpdesk".to_string(), Value::Object(helpdesk))]))?;
            configure_link(&toolbox).await;
            Ok(toolbox.state())
        }
        // An address pairs through the browser; a key line (or a bare key for the saved address) is used as it is.
        "helpdeskConnect" => {
            let saved = toolbox.helpdesk().get("url").and_then(Value::as_str).map(helpdesk_link::base_of).unwrap_or_default();
            let target = helpdesk_link::parse_target(&text(&arg(&args, 0), 2000), &saved)?;
            if let Some(old) = toolbox.pairing.lock().unwrap().take() {
                old.cancel();
            }
            let found = if target.token.is_empty() {
                let pairing = helpdesk_link::Pairing::default();
                *toolbox.pairing.lock().unwrap() = Some(pairing.clone());
                let device = gethostname::gethostname().to_string_lossy().into_owned();
                let (shown, page) = (app.clone(), toolbox.clone());
                let result = pairing
                    .run(&target.base, &device, crate::toolbox::VERSION, move |code| {
                        *page.pairing_page.lock().unwrap() = code.url.clone();
                        let _ = shown.emit("helpdeskPairing", json!({ "code": code.code, "url": code.url }));
                        if std::env::var_os("TOOLBOX_TEST_PAIR").is_none() {
                            let _ = open::that_detached(&code.url);
                        }
                    })
                    .await;
                {
                    let mut current = toolbox.pairing.lock().unwrap();
                    if current.as_ref().is_some_and(|p| p.same(&pairing)) {
                        *current = None;
                        let _ = app.emit("helpdeskPairing", Value::Null);
                    }
                }
                match result {
                    Err(error) if error == helpdesk_link::pair::CANCELLED => return Ok(Value::Null),
                    other => other?,
                }
            } else {
                helpdesk_link::Found { token: target.token.clone(), agent: String::new(), name: String::new() }
            };
            toolbox.secrets.set("helpdesk", &found.token)?;
            let url = helpdesk_link::link_url(&target.base)?.url;
            let helpdesk = json!({ "enabled": true, "url": url, "agent": found.agent, "name": found.name });
            toolbox.update(Map::from_iter([("helpdesk".to_string(), helpdesk)]))?;
            configure_link(&toolbox).await;
            Ok(toolbox.state())
        }
        // Opens the approval page again, for a browser tab that was closed or never seen.
        "helpdeskPairPage" => {
            let page = toolbox.pairing_page.lock().unwrap().clone();
            if toolbox.pairing.lock().unwrap().is_none() || page.is_empty() {
                return Err("The code is no longer waiting. Press Connect to get a new one.".into());
            }
            open::that_detached(&page).map_err(|e| format!("Could not open the browser: {e}"))?;
            Ok(Value::Null)
        }
        "helpdeskCancel" => {
            if let Some(pairing) = toolbox.pairing.lock().unwrap().as_ref() {
                pairing.cancel();
            }
            Ok(Value::Null)
        }
        "helpdeskToken" => {
            let token = text(&arg(&args, 0), 10_000).trim().to_string();
            if token.chars().count() > 512 || token.chars().any(|c| (c as u32) <= 0x20) {
                return Err("Paste the token without spaces.".into());
            }
            toolbox.secrets.set("helpdesk", &token)?;
            configure_link(&toolbox).await;
            Ok(toolbox.state())
        }
        // Connects again now: Try again while offline, and Check again for what HelpDesk allows.
        "helpdeskRefresh" => {
            let status = toolbox.link.reconnect().await;
            toolbox.set_link_status(status);
            Ok(toolbox.link_json())
        }
        "helpdeskTest" => {
            let helpdesk = toolbox.helpdesk();
            let get = |key: &str| helpdesk.get(key).and_then(Value::as_str).unwrap_or_default().to_string();
            helpdesk_link::test_connection(&get("url"), &get("agent"), &toolbox.secrets.get("helpdesk"), crate::toolbox::VERSION)
                .await
                .map(|agent| json!({ "agent": agent }))
        }
        "helpdeskOpen" => {
            // The call's own screen while HelpDesk has one, else HelpDesk's front page.
            let screen = toolbox.link_status.lock().unwrap().screen.clone();
            let home = toolbox.helpdesk().get("url").and_then(Value::as_str).map(helpdesk_link::base_of).unwrap_or_default();
            let page = if screen.is_empty() { home } else { screen };
            let lower = page.to_ascii_lowercase();
            if !(lower.starts_with("http://") || lower.starts_with("https://")) {
                return Err("Connect to HelpDesk first.".into());
            }
            open::that_detached(&page).map_err(|e| format!("Could not open the browser: {e}"))?;
            Ok(Value::Null)
        }
        "helpdesk" => {
            let kind = text(&arg(&args, 0), 20);
            let p = arg(&args, 1);
            let link = &toolbox.link;
            match kind.as_str() {
                "start" => {
                    let lang = text(&p["lang"], 8);
                    let channels = p["channels"].as_array().map(|list| list.iter().map(|c| text(c, 10)).collect());
                    let start = CallStart {
                        lang: if lang.is_empty() { "auto".into() } else { lang },
                        channels: channels.unwrap_or_else(|| vec!["agent".into(), "caller".into()]),
                        device: text(&p["device"], 200),
                        number: text(&p["number"], 32),
                        sample: flag(&p["sample"]),
                        demo: flag(&p["demo"]),
                    };
                    link.start_call(start).await;
                }
                "draft" => link.draft(&text(&p["id"], 64), &text(&p["channel"], 10), &text(&p["text"], 20_000)),
                "final" => link.final_line(FinalLine {
                    id: text(&p["id"], 64),
                    channel: text(&p["channel"], 10),
                    speaker: text(&p["speaker"], 50),
                    t0: p["t0"].as_f64().unwrap_or(f64::NAN),
                    t1: p["t1"].as_f64().unwrap_or(f64::NAN),
                    text: text(&p["text"], 20_000),
                }),
                "rename" => link.rename(&text(&p["from"], 50), &text(&p["to"], 50)),
                "pause" => link.pause_ai(flag(&p["on"])),
                "end" => link.end_call(),
                _ => return Err("Unknown HelpDesk event.".into()),
            }
            let status = link.status().await;
            toolbox.set_link_status(status);
            Ok(toolbox.link_json())
        }
        "list" => Ok(toolbox.library().list()),
        "readText" => toolbox.library().text(&text(&arg(&args, 0), 200)).map(Value::String),
        "saveText" => toolbox.library().save_text(&text(&arg(&args, 0), usize::MAX), arg(&args, 1).as_str()).map(Value::String),
        "startText" => toolbox.library().start_transcript(&text(&arg(&args, 0), usize::MAX)).map(Value::String),
        "addLine" => toolbox.library().add_line(&text(&arg(&args, 0), usize::MAX)).map(|_| Value::Null),
        "replaceTranscript" => toolbox.library().replace_transcript(&text(&arg(&args, 0), usize::MAX)).map(|_| Value::Null),
        "splitText" => {
            if !matches!(toolbox.active.lock().unwrap().as_str(), "transcribe") {
                return Err("Start transcription first.".into());
            }
            let library = toolbox.library();
            library.finish_transcript();
            library.start_transcript(&text(&arg(&args, 0), usize::MAX)).map(Value::String)
        }
        "finishText" => {
            end_processor(&toolbox);
            toolbox.library().finish_transcript();
            toolbox.speech.voices.lock().unwrap().take();
            Ok(Value::Null)
        }
        "beginAudio" => toolbox.library().begin_audio().map(|_| Value::Null),
        "appendAudio" => {
            let bytes: Vec<u8> = serde_json::from_value(arg(&args, 0)).map_err(|_| "Invalid audio.")?;
            toolbox.library().append_audio(&bytes).map(|_| Value::Null)
        }
        "chooseFolder" => {
            if !toolbox.active.lock().unwrap().is_empty() {
                return Err("Finish the active session first.".into());
            }
            let kind = text(&arg(&args, 0), 20);
            let root = toolbox.library().root().to_path_buf();
            if kind == "resetPaths" {
                *toolbox.library.lock().unwrap() = Arc::new(crate::library::Library::new(root, json!({})));
                return toolbox.update(Map::from_iter([("paths".to_string(), json!({}))]));
            }
            let Some(folder) = pick(&app, Pick::Folder).await else { return Ok(toolbox.state()) };
            let mut paths = toolbox.setting("paths");
            if ["Recording", "Transcript", "Screenshot"].contains(&kind.as_str()) {
                if !paths.is_object() {
                    paths = json!({});
                }
                paths[kind.as_str()] = json!(folder.display().to_string());
                *toolbox.library.lock().unwrap() = Arc::new(crate::library::Library::new(root, paths.clone()));
                return toolbox.update(Map::from_iter([("paths".to_string(), paths)]));
            }
            *toolbox.library.lock().unwrap() = Arc::new(crate::library::Library::new(folder.clone(), paths));
            toolbox.update(Map::from_iter([("folder".to_string(), json!(folder.display().to_string()))]))
        }
        "model" => {
            let Some(file) = pick(&app, Pick::Model).await else { return Ok(toolbox.state()) };
            toolbox.update(Map::from_iter([("model".to_string(), json!(file.display().to_string())), ("liveAuto".to_string(), json!(false))]))
        }
        "download" => {
            if !toolbox.active.lock().unwrap().is_empty() {
                return Err("Finish the current session first.".into());
            }
            let id = text(&arg(&args, 0), 40);
            let cancel = Arc::new(AtomicBool::new(false));
            {
                let mut downloading = toolbox.downloading.lock().unwrap();
                if downloading.is_some() {
                    return Err("A download is already running.".into());
                }
                *downloading = Some(cancel.clone());
            }
            let shown = app.clone();
            let progress = move |percent: u64| {
                let _ = shown.emit("progress", percent);
            };
            if id == "npu" {
                // The NPU encoder for a downloaded model, by id, or for the live model, beside it.
                let wanted = text(&arg(&args, 1), 40);
                let model = if crate::models::MODELS.iter().any(|(m, ..)| *m == wanted) {
                    crate::models::model_file(&toolbox.paths.models, &wanted)
                } else {
                    PathBuf::from(toolbox.setting("model").as_str().unwrap_or_default())
                };
                let base = std::env::var("TOOLBOX_ENCODER_BASE").unwrap_or_else(|_| crate::models::ENCODER_BASE.to_string());
                let result = crate::models::download_encoder(&model, &base, &progress, cancel).await;
                toolbox.downloading.lock().unwrap().take();
                result?;
                return Ok(toolbox.state());
            }
            let base = std::env::var("TOOLBOX_MODEL_BASE").unwrap_or_else(|_| crate::models::WHISPER_BASE.to_string());
            let result = crate::models::download(&toolbox.paths.models, &id, &base, &progress, cancel).await;
            toolbox.downloading.lock().unwrap().take();
            let model = result?;
            // The first model becomes the live one; later ones wait to be chosen or tested.
            let first = toolbox.setting("model").as_str().is_none_or(|m| !Path::new(m).is_file());
            let mut changes = Map::new();
            if id == "speaker" {
                changes.insert("speakers".into(), json!(true));
            } else if first {
                changes.insert("model".into(), json!(model.display().to_string()));
            }
            toolbox.update(changes)
        }
        "cancelDownload" => {
            if let Some(cancel) = toolbox.downloading.lock().unwrap().as_ref() {
                cancel.store(true, Ordering::SeqCst);
            }
            Ok(Value::Null)
        }
        "clearSpeech" => {
            if toolbox.downloading.lock().unwrap().is_some() || !toolbox.active.lock().unwrap().is_empty() {
                return Err("Finish the active task first.".into());
            }
            let folder = &toolbox.paths.models;
            let mut files = vec![folder.join(crate::models::SPEAKER_FILE)];
            files.extend(crate::models::MODELS.iter().map(|(id, ..)| crate::models::model_file(folder, id)));
            files.extend(crate::models::encoder_files(folder));
            let current = PathBuf::from(toolbox.setting("model").as_str().unwrap_or_default());
            for file in files.iter().filter(|f| f.exists()) {
                trash::delete(file).map_err(|e| format!("Could not move {} to the trash: {e}", file.display()))?;
            }
            let mut changes = Map::from_iter([("speakers".to_string(), json!(false)), ("accuracy".to_string(), json!(false))]);
            if files.contains(&current) {
                changes.insert("model".into(), json!(""));
            }
            if toolbox.setting("finalModel").as_str().is_some_and(|m| files.contains(&PathBuf::from(m))) {
                changes.insert("finalModel".into(), json!(""));
            }
            toolbox.update(crate::tuning::with_automatic(&toolbox, changes))
        }
        "forgetModel" => {
            let id = text(&arg(&args, 0), 40);
            let busy = toolbox.downloading.lock().unwrap().is_some() || !toolbox.active.lock().unwrap().is_empty();
            let folder = &toolbox.paths.models;
            if id == "speaker" && !busy {
                let file = folder.join(crate::models::SPEAKER_FILE);
                if file.exists() {
                    trash::delete(&file).map_err(|e| e.to_string())?;
                }
                return toolbox.update(Map::from_iter([("speakers".to_string(), json!(false))]));
            }
            if busy || !crate::models::MODELS.iter().any(|(m, ..)| *m == id) {
                return Err("Finish the active task first.".into());
            }
            let file = crate::models::model_file(folder, &id);
            if file.exists() {
                trash::delete(&file).map_err(|e| e.to_string())?;
            }
            let mut changes = Map::new();
            if toolbox.setting("model").as_str() == Some(&*file.display().to_string()) {
                changes.insert("model".into(), json!(""));
            }
            if toolbox.setting("finalModel").as_str() == Some(&*file.display().to_string()) {
                changes.insert("finalModel".into(), json!(""));
            }
            if id == crate::models::LARGE {
                changes.insert("accuracy".into(), json!(false));
            }
            toolbox.update(crate::tuning::with_automatic(&toolbox, changes))
        }
        "testDevice" => device_test(&app, &toolbox).await,
        // Every downloaded model on every device, timed; Automatic uses the picks.
        "benchmark" => crate::tuning::run(&app, &toolbox, sample(&app, "audio/01-regning.wav")?).await,
        "cancelDeviceTest" => {
            if let Some(cancel) = toolbox.tester.lock().unwrap().as_ref() {
                cancel.store(true, Ordering::SeqCst);
            }
            Ok(Value::Null)
        }
        "convert" => {
            let name = text(&arg(&args, 0), 200);
            let format = text(&arg(&args, 1), 8);
            let library = toolbox.library();
            blocking(move || library.convert(&name, &format)).await?.map(Value::String)
        }
        "editCapture" => {
            let file = capture_file(&toolbox, &arg(&args, 0))?;
            let png = blocking(move || std::fs::read(file)).await?.map_err(|e| e.to_string())?;
            crate::editors::open(&app, png, None, true).map(|_| Value::Null)
        }
        "editorReady" => {
            crate::editors::ready(&app, &from);
            Ok(Value::Null)
        }
        "editorClose" => {
            crate::editors::answer(&app, &from, flag(&arg(&args, 0)));
            Ok(Value::Null)
        }
        "reveal" | "open" => {
            let file = toolbox.library().resolve(&text(&arg(&args, 0), 200))?;
            let target = if channel == "reveal" { file.parent().map(Path::to_path_buf).unwrap_or(file) } else { file };
            open::that_detached(&target).map_err(|e| e.to_string())?;
            Ok(Value::Null)
        }
        "trash" => {
            let name = text(&arg(&args, 0), 200);
            let library = toolbox.library();
            if library.active(&name) {
                return Err("This file is still in use.".into());
            }
            trash::delete(library.resolve(&name)?).map_err(|e| format!("Could not move to the trash: {e}"))?;
            Ok(Value::Null)
        }
        "folder" => {
            let which = text(&arg(&args, 0), 40);
            let dir = if which == "config" {
                toolbox.paths.config.parent().map(Path::to_path_buf).unwrap_or_default()
            } else if which == "log" {
                crate::applog::path().and_then(|f| f.parent().map(Path::to_path_buf)).ok_or("There is no log in this build.")?
            } else {
                toolbox.library().directory(&which)
            };
            std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
            open::that_detached(&dir).map_err(|e| e.to_string())?;
            Ok(Value::Null)
        }
        "begin" => toolbox.library().begin_recording().map(|_| Value::Null),
        "append" => {
            let bytes: Vec<u8> = serde_json::from_value(arg(&args, 0)).map_err(|_| "Invalid video.")?;
            toolbox.library().append_recording(&bytes).map(|_| Value::Null)
        }
        "end" => toolbox.library().end_recording().map(|name| json!(name)),
        // HelpDesk's demo conversation: true while one runs here, false when it is over, or why it
        // can't start.
        "helpdeskDemo" => {
            let answer = arg(&args, 0);
            if let Some(on) = answer.as_bool() {
                toolbox.demo.store(on, Ordering::SeqCst);
            } else {
                let reason = serde_json::from_value(answer).map_err(|_| "Unknown reason.")?;
                toolbox.link.refuse_demo(reason);
            }
            Ok(Value::Null)
        }
        "speech" => speech(&app, toolbox.clone(), &args).await,
        "cancelDraft" => {
            toolbox.speech.cancel_draft.store(true, Ordering::SeqCst);
            Ok(Value::Null)
        }
        "identify" => {
            let side = text(&arg(&args, 0), 10);
            if toolbox.speech.voices.lock().unwrap().is_none() {
                return Ok(json!(side));
            }
            let samples = samples_of(&toolbox, &arg(&args, 1))?;
            let toolbox = toolbox.clone();
            blocking(move || match toolbox.speech.voices.lock().unwrap().as_mut() {
                Some(voices) => voices.identify(&side, &samples).map(Value::String),
                None => Ok(json!(side)),
            })
            .await?
        }
        "setPhone" => {
            if !toolbox.active.lock().unwrap().is_empty() {
                return Err("Finish the active session first.".into());
            }
            let id = text(&arg(&args, 0), 512);
            let phone = if id.is_empty() {
                Value::Null
            } else {
                blocking(crate::call::phone_devices).await??.into_iter().find(|d| d["id"] == id.as_str()).ok_or("That device is no longer connected.")?
            };
            toolbox.update(Map::from_iter([("phone".to_string(), phone)]))
        }
        "audioDevices" => blocking(crate::call::devices).await?,
        "screenSources" => blocking(crate::capture::sources).await?,
        // While the settings page records a new shortcut, so the current ones reach it as keys.
        "pauseShortcuts" => {
            if flag(&arg(&args, 0)) {
                crate::quick::pause(&app, &toolbox);
            } else {
                crate::quick::register(&app, &toolbox);
            }
            Ok(Value::Null)
        }
        "shot" => crate::snip::shot(&app, flag(&arg(&args, 0)), None).await.map(|_| Value::Null),
        "snip" => crate::snip::choose(&app).await,
        "startRecording" => {
            if toolbox.recording.lock().unwrap().is_some() {
                return Err("Already recording.".into());
            }
            let options = arg(&args, 0);
            let mut labels = Vec::new();
            if flag(&options["mic"]) {
                labels.push("Me".to_string());
            }
            if flag(&options["computer"]) {
                labels.push("Them".to_string());
            }
            if labels.len() == 2 && toolbox.setting("output").as_str().is_some_and(|o| !o.is_empty()) && toolbox.setting("output") == toolbox.setting("microphone") {
                return Err("Select different inputs for microphone and computer sound.".into());
            }
            let sound = session_inputs(&toolbox, &labels, false)?.into_iter().map(|i| i.source).collect();
            let area = serde_json::from_value::<[f64; 4]>(options["area"].clone()).ok().map(|a| a.map(|n| n.max(0.0).round() as u32));
            let options = crate::recorder::Options {
                source: options["source"].as_str().unwrap_or_default().to_string(),
                area,
                size: serde_json::from_value(options["size"].clone()).ok(),
                fps: options["fps"].as_u64().unwrap_or(30) as u32,
                cursor: flag(&options["cursor"]),
                sound,
            };
            let library = toolbox.library();
            let started = tauri::async_runtime::spawn_blocking(move || crate::recorder::Recording::start(app, library, options))
                .await
                .map_err(|e| e.to_string())??;
            *toolbox.recording.lock().unwrap() = Some(started);
            Ok(Value::Null)
        }
        "pauseRecording" => {
            if let Some(recording) = toolbox.recording.lock().unwrap().as_ref() {
                recording.pause(flag(&arg(&args, 0)));
            }
            Ok(Value::Null)
        }
        "stopRecording" => {
            let recording = toolbox.recording.lock().unwrap().take().ok_or("Not recording.")?;
            let (name, problem) = tauri::async_runtime::spawn_blocking(move || recording.stop()).await.map_err(|e| e.to_string())??;
            if let Some(problem) = &problem {
                crate::applog::write(&format!("recording: {problem}"));
            }
            Ok(json!({ "name": name, "problem": problem }))
        }
        // A phone call opens the route the settings choose; a meeting and the end of a session
        // close it. See external.rs.
        "speechRoute" => {
            if flag(&arg(&args, 0)) {
                return Ok(crate::external::open(&app, &toolbox).await);
            }
            crate::external::close(&toolbox);
            Ok(Value::Null)
        }
        "listenStart" => {
            if toolbox.session.lock().unwrap().is_some() {
                return Err("Transcription is already running.".into());
            }
            let labels: Vec<String> = serde_json::from_value(arg(&args, 0)).map_err(|_| "Unknown input.")?;
            let inputs = session_inputs(&toolbox, &labels, flag(&arg(&args, 1)))?;
            let drafts = toolbox.setting("drafts").as_bool().unwrap_or(true);
            let (phrases, library) = (toolbox.phrases.clone(), toolbox.library());
            let app = app.clone();
            let session = blocking(move || crate::call::Session::start(app, inputs, drafts, phrases, library)).await??;
            *toolbox.session.lock().unwrap() = Some(session);
            Ok(Value::Null)
        }
        "listenFlush" => {
            let session = toolbox.session.lock().unwrap().take();
            if let Some(mut session) = session {
                blocking(move || session.flush()).await?;
            }
            Ok(Value::Null)
        }
        "listenRecord" => {
            let library = toolbox.library();
            if flag(&arg(&args, 0)) { library.begin_wave() } else { library.finish_wave() }.map(|_| Value::Null)
        }
        other => Err(not_ported(other)),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shortcuts_follow_the_main_cjs_pattern() {
        for good in ["CommandOrControl+Alt+V", "Alt+F6", "Alt+Shift+F6", "Super+1", "F13", "F24", "Shift+F12"] {
            assert!(shortcut_valid(good), "{good}");
        }
        for bad in ["V", "F12", "F25", "Ctrl+V", "Alt+v", "Alt+", "Alt+F0", "Alt+F01", "CommandOrControl+Alt+Space"] {
            assert!(!shortcut_valid(bad), "{bad}");
        }
    }
}

/// Pictures from the screens (`channels::PICTURE_CALLS`), sent as the bytes they are: as JSON, a
/// number for each byte, one from a 4K screen took seconds. The call's name is in a header.
#[tauri::command]
pub async fn ipc_put(webview: tauri::Webview, toolbox: State<'_, Arc<Toolbox>>, request: tauri::ipc::Request<'_>) -> Result<Value, String> {
    let from = webview.label().to_string();
    if from != "main" && !from.starts_with("editor-") {
        return Err("Unexpected sender".into());
    }
    let channel = request.headers().get("channel").and_then(|v| v.to_str().ok()).unwrap_or_default().to_string();
    let png = match request.body() {
        tauri::ipc::InvokeBody::Raw(bytes) => bytes.clone(),
        // Where the web view can't send bytes, Tauri sends them as JSON after all.
        tauri::ipc::InvokeBody::Json(value) => serde_json::from_value(value.clone()).map_err(|_| "Invalid image.")?,
    };
    let result = picture(webview.app_handle(), toolbox.inner(), &from, &channel, png).await;
    if let Err(error) = &result {
        crate::applog::write(&format!("{channel} failed: {error}"));
    }
    result
}

async fn picture(app: &AppHandle, toolbox: &Arc<Toolbox>, from: &str, channel: &str, png: Vec<u8>) -> Result<Value, String> {
    match channel {
        "copyImage" => {
            let (clips, keep) = (toolbox.clone(), toolbox.keep());
            blocking(move || clips.clips.put(crate::clips::Kind::Png, png, &keep)).await??;
            let _ = app.emit("changed", ());
            Ok(Value::Null)
        }
        // Saving again in the same editor window replaces what that window saved, so no earlier
        // version (before the blur, say) stays behind in the library.
        "saveImage" => {
            let (library, before) = (toolbox.library(), crate::editors::saved(app, from));
            let name = blocking(move || library.save_image(&png, before.as_deref())).await??;
            crate::editors::set_saved(app, from, &name);
            let _ = app.emit_to("main", "library", ());
            Ok(json!(name))
        }
        "saveAs" => {
            let Some(mut path) = save_dialog(app, from).await else { return Ok(json!(false)) };
            let kind = picture_kind(&path);
            if kind.is_none() {
                let mut name = path.file_name().unwrap_or_default().to_os_string();
                name.push(".png");
                path.set_file_name(&name);
                if path.exists() {
                    return Err(format!("There is a {} already. Choose another name.", name.to_string_lossy()));
                }
            }
            blocking(move || -> Result<(), String> {
                let mut out = Vec::new();
                let bytes = if kind == Some(true) {
                    let image = image::load_from_memory(&png).map_err(|_| "Invalid image.")?;
                    let encoder = image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out, 94);
                    image.to_rgb8().write_with_encoder(encoder).map_err(|e| e.to_string())?;
                    &out
                } else {
                    &png
                };
                crate::library::write_private(&path, bytes)
            })
            .await??;
            Ok(json!(true))
        }
        _ => Err("Unknown call.".into()),
    }
}

/// Calls that answer with bytes (an ArrayBuffer in the screens) rather than JSON.
#[tauri::command]
pub async fn ipc_bytes(
    webview: tauri::Webview,
    toolbox: State<'_, Arc<Toolbox>>,
    channel: String,
    args: Vec<Value>,
) -> Result<tauri::ipc::Response, String> {
    let from_editor = webview.label().starts_with("editor-");
    if from_editor != (channel == "editorImage") || !(from_editor || webview.label() == "main") {
        return Err("Unexpected sender".into());
    }
    let toolbox = toolbox.inner().clone();
    let read = |path: PathBuf| std::fs::read(path).map(tauri::ipc::Response::new).map_err(|e| e.to_string());
    let app = webview.app_handle();
    let result = match channel.as_str() {
        "practiceAudio" => {
            let id = text(&arg(&args, 0), 40);
            let call = id.strip_suffix("-natural").unwrap_or(&id);
            if !["01-regning", "02-hytte", "03-faktura", "04-nyttaar", "05-wattmeter"].contains(&call) {
                return Err("Unknown recording.".into());
            }
            let audio = sample(app, &format!("audio/{id}.wav"))?;
            *toolbox.practice.lock().unwrap() = audio.clone();
            Ok(tauri::ipc::Response::new(audio))
        }
        "sampleAudio" => sample(app, "call.wav").map(tauri::ipc::Response::new),
        "editorImage" => app
            .state::<crate::editors::Editors>()
            .image(webview.label())
            .map(tauri::ipc::Response::new)
            .ok_or_else(|| "This screenshot is gone.".to_string()),
        "grabScreen" => {
            let id = text(&arg(&args, 0), 100);
            blocking(move || crate::capture::grab(&id)).await?.map(tauri::ipc::Response::new)
        }
        "readImage" => read(capture_file(&toolbox, &arg(&args, 0))?),
        _ => Err("Unknown call.".into()),
    };
    if let Err(error) = &result {
        crate::applog::write(&format!("{channel} failed: {error}"));
    }
    result
}
