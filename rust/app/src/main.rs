//! Haakony Toolbox in Tauri: the screens from desktop/app in the system web view, with the work
//! that Electron's main process did (settings, snippets, the HelpDesk link, speech) in Rust.
#![cfg_attr(all(not(debug_assertions), windows), windows_subsystem = "windows")]
// json! takes a step for every setting (toolbox::load_settings).
#![recursion_limit = "256"]

mod applog;
mod call;
mod capture;
mod channels;
mod clip_types;
mod clips;
mod compute;
mod editors;
mod external;
mod ipc;
mod leave;
mod library;
mod login;
mod media;
#[cfg(target_os = "linux")]
mod package;
mod portal;
mod quick;
mod recorder;
mod models;
mod secrets;
mod snip;
mod snippets;
mod switching;
mod speech;
mod toolbox;
mod tuning;
mod update;
#[cfg(target_os = "linux")]
mod wayland;

use std::path::PathBuf;
use std::sync::{Arc, Mutex};

use helpdesk_link::{Event, LinkHandle};
use serde_json::{Value, json};
use tauri::menu::{CheckMenuItem, Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{Emitter, Manager, WebviewWindow, WebviewWindowBuilder, WindowEvent};

#[cfg(windows)]
use crate::toolbox::read_json;
use crate::toolbox::{Paths, Toolbox, read_own};

pub const SHIM: &str = include_str!("shim.js");
const SMOKE_TEST: &str = include_str!("smoke.js");
const CALL_TEST: &str = include_str!("calltest.js");
const SAMPLE_TEST: &str = include_str!("sampletest.js");
const DEMO_TEST: &str = include_str!("demotest.js");

/// Output from --call-test; `exit` ends the app.
#[tauri::command]
async fn test_report(app: tauri::AppHandle, text: String, exit: bool) {
    println!("{text}");
    if exit {
        leave::sent(&app).await;
        let profile = std::env::temp_dir().join(format!("toolbox-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(profile);
        std::process::exit(if text.starts_with("FAILED") { 1 } else { 0 });
    }
}

/// The first time the Rust app starts on a PC that ran the Windows (.NET) app, the HelpDesk
/// address and key from that app carry over, so the agent does not pair again.
#[cfg(windows)]
fn windows_carry_over(data: &std::path::Path, settings: &mut serde_json::Map<String, Value>, secrets: &secrets::Secrets) {
    let has_url = settings.get("helpdesk").and_then(|h| h.get("url")).and_then(Value::as_str).is_some_and(|u| !u.is_empty());
    if has_url {
        return;
    }
    let Some(helpdesk) = read_json(&data.join("config.json")).and_then(|c| toolbox::dotnet_helpdesk(&c)) else { return };
    if secrets.get("helpdesk").is_empty() {
        if let Some(key) = secrets::dotnet_helpdesk_key() {
            let _ = secrets.set("helpdesk", &key);
        }
    }
    settings.insert("helpdesk".into(), Value::Object(helpdesk));
    let _ = toolbox::write_json(&data.join("settings.json"), &settings);
}

fn user_data(smoke: Option<&PathBuf>) -> PathBuf {
    if let Some(profile) = smoke {
        return profile.clone();
    }
    // Electron's userData, so settings and snippets carry over from the Electron build.
    dirs::config_dir().unwrap_or_else(std::env::temp_dir).join("Haakony Toolbox")
}

/// A file the installer put beside the app or among its resources: Contents/Resources on macOS,
/// /usr/lib/Haakony Toolbox on Linux, the install folder on Windows.
pub fn resource(name: &str) -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    let dir = exe.parent()?;
    [dir.to_path_buf(), dir.join("../Resources"), dir.join("../lib/Haakony Toolbox")]
        .into_iter()
        .map(|d| d.join(name))
        .find(|p| p.is_file())
}

/// The tray's "Start at login" item, kept in step with the setting.
pub struct LoginItem(CheckMenuItem<tauri::Wry>);

pub fn sync_login_item(app: &tauri::AppHandle) {
    if let (Some(item), Some(toolbox)) = (app.try_state::<LoginItem>(), app.try_state::<Arc<Toolbox>>()) {
        let _ = item.0.set_checked(toolbox.setting("login").as_bool().unwrap_or(false));
    }
}

pub fn show(window: &WebviewWindow, action: Option<&str>) {
    // Recordings start on the frozen screen, as the Snipping Tool does: the window comes up
    // afterwards.
    if action == Some("record") {
        let _ = window.emit_to("main", "action", "record");
        return;
    }
    let _ = window.unminimize();
    let _ = window.show();
    let _ = window.set_focus();
    if let Some(action) = action {
        let _ = window.emit_to("main", "action", action);
    }
}

#[tauri::command]
fn smoke_result(result: String) {
    let profile = std::env::temp_dir().join(format!("toolbox-test-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(profile);
    if result.is_empty() {
        println!("Haakony Toolbox smoke test passed");
        std::process::exit(0);
    }
    eprintln!("Smoke test failed: {result}");
    std::process::exit(1);
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let call_test = args.iter().any(|a| a == "--call-test");
    let smoke = call_test || args.iter().any(|a| a == "--smoke-test");
    let mac = cfg!(target_os = "macos");
    let wayland = !mac && std::env::var("XDG_SESSION_TYPE").is_ok_and(|v| v == "wayland");
    #[cfg(target_os = "linux")]
    if std::env::var_os("WEBKIT_DISABLE_DMABUF_RENDERER").is_none() && std::path::Path::new("/proc/driver/nvidia").exists() {
        // WebKitGTK shows a blank window on NVIDIA's driver with the DMA-BUF renderer.
        // SAFETY: set before any other thread starts.
        unsafe { std::env::set_var("WEBKIT_DISABLE_DMABUF_RENDERER", "1") };
    }

    let profile = smoke.then(|| {
        let dir = std::env::temp_dir().join(format!("toolbox-test-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        dir
    });
    let data = user_data(profile.as_ref());
    if !smoke && !call_test {
        applog::init(&data.join("logs"));
    }
    let config = data.join("settings.json");
    let (saved, lost_settings) = read_own(&config);
    let saved = saved.unwrap_or(json!({}));
    let mut settings = toolbox::load_settings(&saved, wayland, compute::max_threads());
    if call_test {
        // The test profile is empty: take the model (or download it), and save the transcript and call audio.
        let model = std::env::var("TOOLBOX_TEST_MODEL").unwrap_or_default();
        let finished = std::env::var("TOOLBOX_TEST_FINAL_MODEL").unwrap_or_default();
        for (key, value) in [("model", json!(model)), ("finalModel", json!(finished)), ("language", json!("no")), ("saveLive", json!(true)), ("saveSound", json!(true))] {
            settings.insert(key.into(), value);
        }
    }
    let folder = settings.get("folder").and_then(Value::as_str).filter(|f| !f.is_empty()).map(PathBuf::from);
    // Like Electron's getPath('documents'): ~/Documents when the XDG folder isn't set up.
    let documents = profile
        .clone()
        .or_else(dirs::document_dir)
        .or_else(|| dirs::home_dir().map(|h| h.join("Documents")))
        .unwrap_or_else(std::env::temp_dir);
    let snippets_file = data.join("snippets.json");
    let (tree, lost_snippets) = read_own(&snippets_file);
    let tree = tree.unwrap_or_else(snippets::examples);
    let damaged = [("settings", lost_settings), ("snippets", lost_snippets)].into_iter().filter_map(|(what, name)| Some((what.to_string(), json!(name?)))).collect();
    let root = folder.unwrap_or_else(|| documents.join("Haakony Toolbox"));
    let paths_setting = settings.get("paths").cloned().unwrap_or_default();
    let paths = Paths {
        models: data.join("speech"),
        encoder_cache: data.join("encoder-cache"),
        config,
        snippets: snippets_file,
    };
    let secrets = if smoke || call_test { secrets::Secrets::memory() } else { secrets::Secrets::load(&["helpdesk"]) };
    #[cfg(windows)]
    if !smoke {
        windows_carry_over(&data, &mut settings, &secrets);
    }

    let mut builder = tauri::Builder::default();
    // A second start (a desktop action such as --screenshot, or the login item) goes to the
    // running app, as Electron's second-instance did. Tests run their own copies.
    if !smoke && !call_test {
        builder = builder.plugin(tauri_plugin_single_instance::init(|app, args, _cwd| {
            if let Some(window) = app.get_webview_window("main") {
                match quick::asked(&args) {
                    Some(action) => quick::act(app, action, None),
                    None => show(&window, None),
                }
            }
        }));
    }
    builder
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_updater::Builder::new().build())
        .plugin(
            tauri_plugin_global_shortcut::Builder::new()
                .with_handler(|app, shortcut, event| {
                    if event.state == tauri_plugin_global_shortcut::ShortcutState::Pressed {
                        quick::pressed(app, shortcut.id());
                    }
                })
                .build(),
        )
        .invoke_handler(tauri::generate_handler![ipc::ipc, ipc::ipc_bytes, ipc::ipc_put, snip::snip_call, smoke_result, test_report])
        .register_asynchronous_uri_scheme_protocol("toolbox", |context, request, responder| {
            let app = context.app_handle().clone();
            tauri::async_runtime::spawn_blocking(move || {
                let response = match app.try_state::<Arc<Toolbox>>() {
                    Some(toolbox) => media::serve(&toolbox, &request),
                    None => tauri::http::Response::builder().status(503).body(Vec::new()).expect("response"),
                };
                responder.respond(response);
            });
        })
        .setup(move |app| {
            let handle = app.handle().clone();
            // The window is made here so window.toolbox exists before the screens' scripts run.
            let config = app.config().app.windows.first().cloned().expect("window config");
            let mut builder = WebviewWindowBuilder::from_config(&handle, &config)?.initialization_script(SHIM);
            if call_test {
                let seconds: u32 = std::env::var("TOOLBOX_TEST_SECONDS").ok().and_then(|s| s.parse().ok()).unwrap_or(75);
                // TOOLBOX_TEST_PAIR is a test HelpDesk to pair with through the settings page first.
                let pair = serde_json::to_string(&std::env::var("TOOLBOX_TEST_PAIR").unwrap_or_default()).unwrap_or_default();
                // TOOLBOX_TEST_ENGINE has HelpDesk transcribe the call ("server" or "elevenlabs").
                let engine = serde_json::to_string(&std::env::var("TOOLBOX_TEST_ENGINE").unwrap_or_default()).unwrap_or_default();
                let values = format!("window.__callTestSeconds = {seconds}; window.__callTestPair = {pair}; window.__callTestEngine = {engine}");
                // TOOLBOX_TEST_SAMPLE plays that sample call instead of listening to a live one.
                let sample = std::env::var("TOOLBOX_TEST_SAMPLE").unwrap_or_default();
                // TOOLBOX_TEST_DEMO waits for HelpDesk to start demo conversations.
                let script = if std::env::var_os("TOOLBOX_TEST_DEMO").is_some() {
                    DEMO_TEST
                } else if sample.is_empty() {
                    CALL_TEST
                } else {
                    SAMPLE_TEST
                };
                let values = format!("{values}; window.__callTestSample = {}", serde_json::to_string(&sample).unwrap_or_default());
                builder = builder.initialization_script(values).initialization_script(script);
            } else if smoke {
                builder = builder.initialization_script(SMOKE_TEST);
            }
            let window = builder.build()?;
            if smoke {
                println!("smoke: window built");
            }
            // The link task reports status and glossary changes to the screens.
            let events = {
                let handle = handle.clone();
                move |event: Event| {
                    let Some(toolbox) = handle.try_state::<Arc<Toolbox>>() else { return };
                    match event {
                        Event::Status(status) => {
                            let agent = status.agent.clone();
                            let current = toolbox.helpdesk();
                            let mut next = current.clone();
                            if !agent.is_empty() && current.get("agent").and_then(Value::as_str) != Some(agent.as_str()) {
                                // A pasted key learns its agent from welcome: keep it for the next start.
                                next.insert("agent".into(), json!(agent));
                                next.insert("name".into(), json!(""));
                            }
                            // The key audio is sealed with is remembered the first time HelpDesk
                            // offers it, until the next Connect (see external::key).
                            if let Some(offer) = &status.speech
                                && !current.contains_key("speechKey")
                                && external::decode(&offer.key).is_some()
                            {
                                next.insert("speechKey".into(), json!(offer.key));
                            }
                            if next != current {
                                let _ = toolbox.update(serde_json::Map::from_iter([("helpdesk".into(), Value::Object(next))]));
                            }
                            toolbox.set_link_status(status);
                            let _ = handle.emit("helpdesk", toolbox.link_json());
                        }
                        Event::Glossary(terms) => {
                            *toolbox.glossary.lock().unwrap() = terms;
                            let prompt = toolbox.prompt_text();
                            if let Some(processor) = toolbox.speech.processor.lock().unwrap().as_mut() {
                                processor.set_prompt(&prompt);
                            }
                        }
                        // The screens decide: they know what is running and ask before the first one.
                        Event::Demo(start) => {
                            let _ = handle.emit("helpdeskDemo", start);
                        }
                    }
                }
            };
            let link = tauri::async_runtime::block_on(async { LinkHandle::spawn(toolbox::VERSION, events) });
            let toolbox = Arc::new(Toolbox {
                paths,
                mac,
                wayland,
                settings: Mutex::new(settings),
                tree: Mutex::new(tree),
                damaged,
                player: Default::default(),
                secrets,
                link,
                link_status: Mutex::new(Default::default()),
                glossary: Mutex::new(Vec::new()),
                inventory: Mutex::new(None),
                active: Mutex::new(String::new()),
                library: Mutex::new(Arc::new(library::Library::new(root, paths_setting))),
                speech: speech::Speech::default(),
                route: Default::default(),
                phrases: Arc::new(Mutex::new(call::Phrases::default())),
                practice: Mutex::default(),
                session: Mutex::new(None),
                demo: Default::default(),
                pairing: Mutex::new(None),
                pairing_page: Mutex::new(String::new()),
                clips: Default::default(),
                quick: Default::default(),
                bound: Default::default(),
                unavailable: Default::default(),
                testing: smoke || call_test,
                downloading: Mutex::new(None),
                tester: Mutex::new(None),
                recording: Mutex::new(None),
                switcher: Default::default(),
                portal: Default::default(),
            });
            #[cfg(target_os = "linux")]
            {
                let source = Arc::downgrade(&toolbox);
                match media::player::start(move || source.upgrade().map(|toolbox| toolbox.library())) {
                    Ok(base) => drop(toolbox.player.set(base)),
                    Err(error) => applog::write(&format!("sound and video can't be played: {error}")),
                }
            }
            app.manage(toolbox.clone());
            app.manage(snip::Snip::default());
            app.manage(editors::Editors::default());
            app.manage(leave::Leave::default());
            tauri::async_runtime::spawn({
                let toolbox = toolbox.clone();
                async move { ipc::configure_link(&toolbox).await }
            });

            if smoke {
                return Ok(());
            }
            // A recording that was cut off, right away and once more when a fresh one has gone quiet.
            {
                let toolbox = toolbox.clone();
                let window = window.clone();
                std::thread::spawn(move || {
                    for wait in [2, 75] {
                        std::thread::sleep(std::time::Duration::from_secs(wait));
                        if recorder::recover(&toolbox.library()) {
                            let _ = window.emit("library", ());
                        }
                    }
                });
            }
            // Clipboard history: read the clipboard every 800 ms, as main.cjs does.
            {
                let toolbox = toolbox.clone();
                let window = window.clone();
                std::thread::spawn(move || loop {
                    std::thread::sleep(std::time::Duration::from_millis(800));
                    if toolbox.clips.poll(&toolbox.keep()) {
                        let _ = window.emit("changed", ());
                    }
                });
            }
            let open = MenuItem::with_id(app, "open", "Open Haakony Toolbox", true, None::<&str>)?;
            let shot_item = MenuItem::with_id(app, "screenshot", "Take screenshot", true, None::<&str>)?;
            let later_item = MenuItem::with_id(app, "screenshotDelay", "Take screenshot in 3 seconds", true, None::<&str>)?;
            let settings_item = MenuItem::with_id(app, "settings", "Settings", true, None::<&str>)?;
            let log_item = MenuItem::with_id(app, "log", "Open error log", true, None::<&str>)?;
            let update_item = MenuItem::with_id(app, "update", "Check for updates", login::PACKAGED, None::<&str>)?;
            let quit = MenuItem::with_id(app, "quit", "Quit Haakony Toolbox", true, None::<&str>)?;
            let login_on = toolbox.setting("login").as_bool().unwrap_or(false);
            let login_item = CheckMenuItem::with_id(app, "login", "Start at login", login::PACKAGED, login_on, None::<&str>)?;
            let separator = PredefinedMenuItem::separator(app)?;
            let menu = Menu::with_items(app, &[&open, &shot_item, &later_item, &settings_item, &separator, &login_item, &update_item, &log_item, &separator, &quit])?;
            app.manage(LoginItem(login_item));
            if !smoke {
                update::start(app.handle());
            }
            TrayIconBuilder::with_id("main")
                .icon(app.default_window_icon().cloned().expect("app icon"))
                .tooltip("Haakony Toolbox")
                .menu(&menu)
                .show_menu_on_left_click(false)
                .on_menu_event(|app, event| {
                    let Some(window) = app.get_webview_window("main") else { return };
                    match event.id.as_ref() {
                        "open" => show(&window, None),
                        "settings" => show(&window, Some("settings")),
                        action @ ("screenshot" | "screenshotDelay") => quick::act(app, action, None),
                        "login" => {
                            let toolbox = app.state::<Arc<Toolbox>>();
                            let wanted = !toolbox.setting("login").as_bool().unwrap_or(false);
                            let mut change = serde_json::Map::new();
                            change.insert("login".into(), serde_json::json!(wanted));
                            match toolbox.update(change) {
                                Ok(state) => {
                                    let _ = window.emit("preferences", state);
                                }
                                Err(error) => {
                                    use tauri_plugin_dialog::DialogExt;
                                    app.dialog().message(error).title("Start at login").kind(tauri_plugin_dialog::MessageDialogKind::Error).show(|_| {});
                                }
                            }
                            sync_login_item(app);
                        }
                        "update" => {
                            let app = app.clone();
                            tauri::async_runtime::spawn(async move { update::check(&app, true).await });
                        }
                        "log" => {
                            if let Some(file) = applog::path() {
                                if !file.exists() {
                                    applog::write("log opened");
                                }
                                let _ = open::that_detached(&file);
                            }
                        }
                        "quit" => leave::quit(app),
                        _ => {}
                    }
                })
                .on_tray_icon_event(|tray, event| {
                    if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event
                        && let Some(window) = tray.app_handle().get_webview_window("main")
                    {
                        show(&window, None);
                    }
                })
                .build(app)?;
            quick::register(app.handle(), &toolbox);
            // tools/portal-test.sh: the Wayland clipboard session against a fake portal, without
            // clicking through Settings.
            if toolbox.wayland && std::env::var_os("TOOLBOX_TEST_PORTAL").is_some() {
                let (handle, toolbox) = (app.handle().clone(), toolbox.clone());
                if let Err(error) = toolbox.portal.start(&handle, &toolbox) {
                    eprintln!("portal test: {error}");
                }
                // And turns on paste once the portal has given a keyboard, as Settings would.
                std::thread::spawn(move || {
                    for _ in 0..50 {
                        if toolbox.portal.target() {
                            toolbox.settings.lock().unwrap().insert("paste".into(), serde_json::json!(true));
                            return;
                        }
                        std::thread::sleep(std::time::Duration::from_millis(100));
                    }
                });
            }
            let background = toolbox.setting("background").as_bool().unwrap_or(false);
            let launch = quick::asked(&args);
            // Started for a screenshot, Toolbox's own window would only be in it.
            let shot = launch.is_some_and(|a| a.starts_with("screenshot"));
            if !shot && !(args.iter().any(|a| a == "--login") && background) {
                show(&window, None);
            }
            if let Some(action) = launch {
                quick::act(app.handle(), action, None);
            }
            Ok(())
        })
        .on_window_event(|window, event| {
            if window.label() == "picker" {
                // Close on blur, as the Electron popup does, once it has had focus at all.
                if let (WindowEvent::Focused(focused), Some(toolbox)) = (event, window.try_state::<Arc<Toolbox>>()) {
                    if *focused {
                        toolbox.quick.focused.store(true, std::sync::atomic::Ordering::SeqCst);
                    } else if toolbox.quick.focused.load(std::sync::atomic::Ordering::SeqCst) {
                        let _ = window.hide();
                    }
                }
                return;
            }
            let app = window.app_handle();
            if window.label().starts_with("editor-") {
                match event {
                    WindowEvent::CloseRequested { api, .. } if editors::closing(app, window.label()) => api.prevent_close(),
                    WindowEvent::Destroyed => editors::closed(app, window.label()),
                    _ => {}
                }
                return;
            }
            if window.label().starts_with("snip-") {
                if let WindowEvent::CloseRequested { .. } = event {
                    app.state::<snip::Snip>().cancel();
                }
                return;
            }
            if let WindowEvent::CloseRequested { api, .. } = event {
                let Some(toolbox) = window.try_state::<Arc<Toolbox>>() else { return };
                api.prevent_close();
                if toolbox.setting("background").as_bool().unwrap_or(false) && !leave::busy(app) {
                    let _ = window.hide();
                } else {
                    // Not just closed: the hidden quick picker would keep Toolbox running without it.
                    leave::quit(app);
                }
            }
        })
        .run(tauri::generate_context!())
        .expect("error while running Haakony Toolbox");
    if let Some(profile) = profile {
        let _ = std::fs::remove_dir_all(profile);
    }
}
