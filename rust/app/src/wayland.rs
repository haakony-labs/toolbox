//! What Toolbox asks a Wayland desktop for through its portals (xdg-desktop-portal): one picture
//! of all screens, and global shortcuts. Wayland gives apps neither the screen nor other apps'
//! keys, and the X11 ways (xcap's grabs, the global-shortcut plugin) see nothing there.
//!
//! GNOME's side of the shortcuts, as of 51:
//! - It asks once in its "Add Keyboard Shortcuts" dialog and remembers the answer by shortcut id.
//!   A known id keeps the key it got then, so the key is part of our ids: a changed key is asked
//!   for again instead of being ignored.
//! - Both portals know the app by its desktop file's name, given with Registry.Register.

use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};

use futures_util::StreamExt;
use image::RgbaImage;
use serde_json::{Map, Value, json};
use tauri::{AppHandle, Emitter, Manager, WebviewWindow};
use tokio::sync::{oneshot, watch};
use tokio::time::{sleep, timeout};
use zbus::message::Type;
use zbus::{Connection, MatchRule, MessageStream, ObjectPath, OwnedVariant, Variant};

use crate::toolbox::Toolbox;

const PORTAL: &str = "org.freedesktop.portal.Desktop";
const ROOT: &str = "/org/freedesktop/portal/desktop";
const SHORTCUTS: &str = "org.freedesktop.portal.GlobalShortcuts";

type Details = HashMap<String, OwnedVariant>;
type Options<'a> = HashMap<&'a str, Variant<'a>>;

#[derive(Debug, PartialEq)]
enum Failure {
    /// The user or the desktop's settings said no.
    Declined,
    /// The desktop has no such portal, or it stopped answering.
    Broken(String),
}

impl std::fmt::Display for Failure {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        match self {
            Self::Declined => f.write_str("the desktop declined"),
            Self::Broken(error) => f.write_str(error),
        }
    }
}

impl From<zbus::Error> for Failure {
    fn from(error: zbus::Error) -> Self {
        Self::Broken(error.to_string())
    }
}

/// The name of our installed desktop file (tauri's rpm and deb use the product name).
fn app_id() -> Option<&'static str> {
    let data = dirs::data_dir().into_iter();
    let shared = std::env::var("XDG_DATA_DIRS").ok().filter(|v| !v.is_empty()).unwrap_or_else(|| "/usr/local/share:/usr/share".into());
    let folders: Vec<PathBuf> = data.chain(std::env::split_paths(&shared).collect::<Vec<_>>()).collect();
    ["no.haakony.toolbox", "Haakony Toolbox", "haakony-toolbox"]
        .into_iter()
        .find(|id| folders.iter().any(|f| f.join(format!("applications/{id}.desktop")).is_file()))
}

/// A connection the portals know as this app. Without the registration they guess from how the
/// app was started, and the launcher and start at login would count as two apps.
async fn connect() -> Result<Connection, Failure> {
    let bus = Connection::session().await?;
    if let Some(id) = app_id() {
        let none = Options::new();
        let registry = Some("org.freedesktop.host.portal.Registry");
        if let Err(error) = bus.call_method(Some(PORTAL), ROOT, registry, "Register", &(id, none)).await {
            crate::applog::write(&format!("The desktop portal did not register {id}: {error}"));
        }
    }
    Ok(bus)
}

/// A name for a request or session, unique in this process.
fn token() -> String {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    format!("toolbox{}", NEXT.fetch_add(1, Ordering::Relaxed))
}

fn signals(interface: &'static str, member: &'static str) -> zbus::match_rule::Builder<'static> {
    MatchRule::builder().msg_type(Type::Signal).interface(interface).member(member)
}

async fn listen(bus: &Connection, rule: zbus::match_rule::Builder<'static>) -> Result<MessageStream, Failure> {
    Ok(MessageStream::for_match_rule(rule.build()?, bus, None).await?)
}

/// Fires when the portal goes away: what was asked of it will never be answered.
async fn gone(bus: &Connection) -> Result<MessageStream, Failure> {
    listen(bus, signals("org.freedesktop.DBus", "NameOwnerChanged").arg(0, PORTAL).arg(2, "")).await
}

/// Calls a portal method that answers later (often after a dialog) and waits for that answer.
/// `token` is the handle_token in `body`.
async fn ask<B>(bus: &Connection, interface: &str, method: &str, token: &str, body: &B) -> Result<Details, Failure>
where
    B: serde::Serialize + zbus::DynamicType,
{
    let sender = bus.unique_name().map(|n| n.trim_start_matches(':').replace('.', "_")).unwrap_or_default();
    let path = format!("{ROOT}/request/{sender}/{token}");
    let mut gone = gone(bus).await?;
    let mut answers = listen(bus, signals("org.freedesktop.portal.Request", "Response").path(path)).await?;
    bus.call_method(Some(PORTAL), ROOT, Some(interface), method, body).await?;
    let message = tokio::select! {
        Some(Ok(message)) = answers.next() => message,
        _ = gone.next() => return Err(Failure::Broken("The desktop portal stopped.".into())),
    };
    match message.body().deserialize::<(u32, Details)>()? {
        (0, details) => Ok(details),
        _ => Err(Failure::Declined),
    }
}

fn text(details: &Details, key: &str) -> Option<String> {
    details.get(key).and_then(|v| v.downcast_ref::<String>().ok())
}

// ---- One picture of all screens ----

/// Whether the desktop lets Toolbox take pictures: None until the user has been asked.
async fn allowed(bus: &Connection) -> Option<bool> {
    let store = "org.freedesktop.impl.portal.PermissionStore";
    let answer = bus
        .call_method(Some(store), "/org/freedesktop/impl/portal/PermissionStore", Some(store), "Lookup", &("screenshot", "screenshot"))
        .await
        .ok()?;
    let (apps, _) = answer.body().deserialize::<(HashMap<String, Vec<String>>, OwnedVariant)>().ok()?;
    match apps.get(app_id().unwrap_or_default())?.first()?.as_str() {
        "yes" => Some(true),
        "no" => Some(false),
        _ => None,
    }
}

/// The desktop's own screenshot, a file we are to remove.
async fn shoot(bus: &Connection) -> Result<PathBuf, Failure> {
    let token = token();
    let options = Options::from([("handle_token", token.as_str().into()), ("interactive", false.into())]);
    let answer = ask(bus, "org.freedesktop.portal.Screenshot", "Screenshot", &token, &("", options)).await?;
    text(&answer, "uri")
        .and_then(|uri| url::Url::parse(&uri).ok()?.to_file_path().ok())
        .ok_or_else(|| Failure::Broken("The desktop sent no picture.".into()))
}

const REFUSED: &str = "Your desktop does not let Toolbox take screenshots. Allow it in GNOME Settings under Apps, Haakony Toolbox.";

/// `shoot` with what went wrong in words, and an end to the wait.
async fn capture(bus: &Connection) -> Result<PathBuf, String> {
    match timeout(Duration::from_secs(300), shoot(bus)).await {
        Ok(Ok(file)) => Ok(file),
        Ok(Err(Failure::Declined)) => Err(REFUSED.into()),
        Ok(Err(Failure::Broken(error))) => Err(format!("Could not capture the screen: {error}")),
        Err(_) => Err("Could not capture the screen: the desktop did not answer.".into()),
    }
}

/// Has the desktop ask, once, whether Toolbox may take screenshots. GNOME only does so for the
/// app in front, and otherwise refuses without a word, so our window comes up for it.
pub async fn permit(app: &AppHandle, token: &mut Option<String>) -> Result<(), String> {
    let bus = connect().await.map_err(|e| format!("Could not capture the screen: {e}"))?;
    match allowed(&bus).await {
        Some(true) => return Ok(()),
        Some(false) => return Err(REFUSED.into()),
        None => {}
    }
    let window = app.get_webview_window("main").ok_or("Toolbox is closing.")?;
    let hidden = !window.is_visible().unwrap_or(false);
    if !window.is_focused().unwrap_or(false) {
        activate(app, token.take()).await;
        let _ = window.show();
        let _ = window.set_focus();
        for _ in 0..30 {
            if window.is_focused().unwrap_or(false) {
                break;
            }
            sleep(Duration::from_millis(100)).await;
        }
    }
    let asked = capture(&bus).await;
    if hidden {
        let _ = window.hide();
    }
    match asked {
        // The picture still has the question in it.
        Ok(file) => {
            let _ = std::fs::remove_file(file);
            sleep(Duration::from_millis(500)).await;
            Ok(())
        }
        Err(_) if allowed(&bus).await.is_none() => {
            Err("Your desktop could not ask whether Toolbox may take screenshots. Open Toolbox and choose Take screenshot under Captures.".into())
        }
        Err(error) => Err(error),
    }
}

/// All screens in one picture, at the scale of the sharpest one. Needs `permit` first.
pub async fn screenshot() -> Result<RgbaImage, String> {
    let bus = connect().await.map_err(|e| format!("Could not capture the screen: {e}"))?;
    let file = capture(&bus).await?;
    tauri::async_runtime::spawn_blocking(move || {
        let image = image::open(&file).map(|i| i.into_rgba8()).map_err(|e| format!("Could not read the screenshot: {e}"));
        let _ = std::fs::remove_file(&file);
        image
    })
    .await
    .map_err(|e| e.to_string())?
}

// ---- Windows ----

/// Runs `work` on the main thread, where GTK is.
async fn on_main<T: Send + 'static>(app: &AppHandle, work: impl FnOnce() -> T + Send + 'static) -> Result<T, String> {
    let (sender, receiver) = oneshot::channel();
    app.run_on_main_thread(move || {
        let _ = sender.send(work());
    })
    .map_err(|e| e.to_string())?;
    receiver.await.map_err(|e| e.to_string())
}

/// Where each screen is on the desktop (x, y, width, height), in the order `cover` counts them.
pub async fn screens(app: &AppHandle) -> Result<Vec<[i32; 4]>, String> {
    use gtk::prelude::*;
    on_main(app, || {
        let Some(display) = gtk::gdk::Display::default() else { return Vec::new() };
        (0..display.n_monitors())
            .filter_map(|n| display.monitor(n))
            .map(|m| m.geometry())
            .map(|r| [r.x(), r.y(), r.width(), r.height()])
            .collect()
    })
    .await
}

/// The darkened picture under an overlay's page: the window is on the screen some frames before
/// the page is painted, and would be a white or black flash.
pub struct Backdrop {
    width: i32,
    height: i32,
    pixels: Vec<u8>,
}

impl Backdrop {
    pub fn new(image: &RgbaImage) -> Self {
        // As dark as the shade in snip.html, and in cairo's order of colours.
        let dim = |c: u8| (c as u32 * 55 / 100) as u8;
        let pixels = image.pixels().flat_map(|p| [dim(p[2]), dim(p[1]), dim(p[0]), 255]).collect();
        Self { width: image.width() as i32, height: image.height() as i32, pixels }
    }
}

/// Has `window` fill screen `index` when it shows. Wayland places no window by position.
pub async fn cover(app: &AppHandle, window: &WebviewWindow, index: usize, under: Backdrop) -> Result<(), String> {
    use gtk::prelude::*;
    let window = window.clone();
    on_main(app, move || {
        let gtk = window.gtk_window().map_err(|e| e.to_string())?;
        // Its size from the start too, or the page shows small in a corner until it is laid out again.
        if let Some(monitor) = gtk.display().monitor(index as i32) {
            let area = monitor.geometry();
            gtk.set_resizable(true);
            gtk.set_default_size(area.width(), area.height());
        }
        gtk.fullscreen_on_monitor(&gtk.display().default_screen(), index as i32);
        let Backdrop { width, height, pixels } = under;
        let picture = gtk::cairo::ImageSurface::create_for_data(pixels, gtk::cairo::Format::Rgb24, width, height, width * 4)
            .map_err(|e| e.to_string())?;
        let first = OnceLock::new();
        gtk.connect_draw(move |window, to| {
            // By then the page covers it, and painting it again for each move would be a waste.
            if first.get_or_init(Instant::now).elapsed() < Duration::from_secs(1) {
                let (w, h) = (window.allocated_width() as f64, window.allocated_height() as f64);
                to.scale(w / width as f64, h / height as f64);
                let _ = to.set_source_surface(&picture, 0.0, 0.0).and_then(|_| to.paint());
                to.identity_matrix();
            }
            gtk::glib::Propagation::Proceed
        });
        Ok(())
    })
    .await?
}

/// Gives the next window that shows the right to take the keyboard: the desktop sends such a
/// token with a shortcut, and without one it may leave a window behind the others.
pub async fn activate(app: &AppHandle, token: Option<String>) {
    use gtk::glib::translate::ToGlibPtr;
    use gtk::prelude::*;
    let Some(token) = token else { return };
    let _ = on_main(app, move || {
        let Some(display) = gtk::gdk::Display::default() else { return };
        if display.type_().name() != "GdkWaylandDisplay" {
            return;
        }
        let pointer: *mut gtk::gdk::ffi::GdkDisplay = display.to_glib_none().0;
        // SAFETY: a live Wayland display (checked above), on the main thread; GDK copies the string.
        unsafe { gdk_wayland_sys::gdk_wayland_display_set_startup_notification_id(pointer.cast(), token.to_glib_none().0) };
    })
    .await;
}

// ---- Global shortcuts ----

/// A shortcut to have: what it does and its keys, as the settings write them.
#[derive(Clone, Debug, PartialEq)]
pub struct Wanted {
    pub action: String,
    pub keys: String,
}

impl Wanted {
    fn id(&self) -> String {
        format!("{}-{}", self.action, self.keys.replace("CommandOrControl", "ctrl").replace('+', "-").to_lowercase())
    }

    /// The keys as the portal's shortcuts specification writes them, such as CTRL+ALT+s.
    fn trigger(&self) -> String {
        let part = |key: &str| match key {
            "CommandOrControl" => "CTRL".to_string(),
            "Alt" => "ALT".to_string(),
            "Shift" => "SHIFT".to_string(),
            "Super" => "LOGO".to_string(),
            key if key.len() == 1 => key.to_lowercase(),
            key => key.to_string(),
        };
        self.keys.split('+').map(part).collect::<Vec<_>>().join("+")
    }

    fn description(&self) -> &str {
        match self.action.as_str() {
            "clipboard" => "Open the quick picker",
            "screenshot" => "Take a screenshot",
            "screenshotDelay" => "Take a screenshot in 3 seconds",
            "record" => "Start or stop recording the screen",
            "transcribe" => "Start or stop transcription",
            other => other,
        }
    }
}

/// The keys in GNOME's "Press <Control><Alt>s", as the settings write them. None when the text
/// has another form (another desktop, or two key combinations).
fn keys_in(description: &str) -> Option<String> {
    let mut rest = &description[description.find('<')?..];
    let mut held = Vec::new();
    while let Some(after) = rest.strip_prefix('<') {
        let (name, next) = after.split_once('>')?;
        held.push(match name.to_lowercase().as_str() {
            "control" | "ctrl" | "primary" => "CommandOrControl",
            "alt" | "mod1" => "Alt",
            "shift" => "Shift",
            "super" | "mod4" => "Super",
            _ => return None,
        });
        rest = next;
    }
    if rest.is_empty() || rest.contains(char::is_whitespace) {
        return None;
    }
    let mut keys: Vec<String> = ["CommandOrControl", "Alt", "Shift", "Super"].into_iter().filter(|k| held.contains(k)).map(String::from).collect();
    keys.push(if rest.chars().count() == 1 { rest.to_uppercase() } else { rest.to_string() });
    Some(keys.join("+"))
}

/// What became of the wanted shortcuts, by action: those the desktop sends to us, and why the
/// others are not active.
fn outcome(wanted: &[Wanted], granted: &[(String, Details)]) -> (Vec<String>, Map<String, Value>) {
    let mut active = Vec::new();
    let mut unavailable = Map::new();
    for want in wanted {
        let Some((_, details)) = granted.iter().find(|(id, _)| *id == want.id()) else {
            unavailable.insert(want.action.clone(), json!("Not approved in your desktop's dialog"));
            continue;
        };
        match text(details, "trigger_description").filter(|t| !t.is_empty()) {
            None => {
                unavailable.insert(want.action.clone(), json!("Your desktop has no keys for it"));
            }
            Some(description) => {
                active.push(want.action.clone());
                // Changed in the desktop's own settings: those keys count, not ours.
                if let Some(keys) = keys_in(&description).filter(|k| *k != want.keys) {
                    unavailable.insert(want.action.clone(), json!(format!("GNOME uses {}", keys.replace("CommandOrControl", "Ctrl"))));
                }
            }
        }
    }
    (active, unavailable)
}

/// Tells the settings page how the shortcuts stand, when that changed.
fn report(app: &AppHandle, toolbox: &Toolbox, active: Vec<String>, unavailable: Map<String, Value>) {
    {
        let mut bound = toolbox.bound.lock().unwrap();
        let mut reasons = toolbox.unavailable.lock().unwrap();
        let next: HashMap<u32, String> = (0..).zip(active).collect();
        if *bound == next && *reasons == unavailable {
            return;
        }
        *bound = next;
        *reasons = unavailable;
    }
    let _ = app.emit_to("main", "preferences", toolbox.state());
}

fn all(wanted: &[Wanted], reason: &str) -> Map<String, Value> {
    wanted.iter().map(|w| (w.action.clone(), json!(reason))).collect()
}

/// A bound session: its signals come until it closes.
struct Bound {
    bus: Connection,
    session: String,
    granted: Vec<(String, Details)>,
    pressed: MessageStream,
    changed: MessageStream,
    closed: MessageStream,
    gone: MessageStream,
}

fn granted(details: &mut Details) -> Vec<(String, Details)> {
    details.remove("shortcuts").and_then(|v| v.try_into().ok()).unwrap_or_default()
}

/// Asks the desktop for the shortcuts. It shows its dialog for those it has not seen before.
async fn bind(wanted: &[Wanted]) -> Result<Bound, Failure> {
    let bus = connect().await?;
    let (request, name) = (token(), token());
    let options = Options::from([("handle_token", request.as_str().into()), ("session_handle_token", name.as_str().into())]);
    let created = ask(&bus, SHORTCUTS, "CreateSession", &request, &(options,)).await?;
    let session = text(&created, "session_handle").ok_or_else(|| Failure::Broken("The desktop gave no session.".into()))?;
    let path = ObjectPath::try_from(session.as_str()).map_err(|e| Failure::Broken(e.to_string()))?;
    let pressed = listen(&bus, signals(SHORTCUTS, "Activated").path(ROOT)).await?;
    let changed = listen(&bus, signals(SHORTCUTS, "ShortcutsChanged").path(ROOT)).await?;
    let closed = listen(&bus, signals("org.freedesktop.portal.Session", "Closed").path(session.clone())).await?;
    let gone = gone(&bus).await?;
    let list: Vec<(String, Options)> = wanted
        .iter()
        .map(|w| (w.id(), Options::from([("description", w.description().into()), ("preferred_trigger", w.trigger().into())])))
        .collect();
    let request = token();
    let options = Options::from([("handle_token", request.as_str().into())]);
    let answer = ask(&bus, SHORTCUTS, "BindShortcuts", &request, &(&path, list, "", options)).await;
    let mut bound = Bound { session: session.clone(), granted: Vec::new(), pressed, changed, closed, gone, bus };
    match answer {
        Ok(mut details) => {
            bound.granted = granted(&mut details);
            Ok(bound)
        }
        Err(error) => {
            bound.close().await;
            Err(error)
        }
    }
}

impl Bound {
    /// Lets go of the keys, so a new session can have them.
    async fn close(self) {
        let _ = self.bus.call_method(Some(PORTAL), self.session.as_str(), Some("org.freedesktop.portal.Session"), "Close", &()).await;
    }
}

/// The wanted shortcuts, handed to the task that keeps them. One task for the app's life: it
/// never has two of the desktop's dialogs open.
static WISHES: OnceLock<watch::Sender<Vec<Wanted>>> = OnceLock::new();

/// Sets which global shortcuts to have.
pub fn shortcuts(app: &AppHandle, toolbox: &Arc<Toolbox>, wanted: Vec<Wanted>) {
    static LAST: Mutex<Vec<Wanted>> = Mutex::new(Vec::new());
    let last = std::mem::replace(&mut *LAST.lock().unwrap(), wanted.clone());
    if last != wanted {
        toolbox.bound.lock().unwrap().clear();
        *toolbox.unavailable.lock().unwrap() = all(&wanted, "Being set up");
    }
    let sender = WISHES.get_or_init(|| {
        let (sender, receiver) = watch::channel(Vec::new());
        tauri::async_runtime::spawn(keep(app.clone(), toolbox.clone(), receiver));
        sender
    });
    let _ = sender.send(wanted);
}

/// Lets go of the shortcuts while the settings page records one, so it sees the keys itself.
/// `shortcuts` takes them back.
pub fn pause() {
    if let Some(sender) = WISHES.get() {
        let _ = sender.send(Vec::new());
    }
}

/// Waits until something else than `wanted` is wished for.
async fn other(wishes: &mut watch::Receiver<Vec<Wanted>>, wanted: &[Wanted]) {
    let _ = wishes.wait_for(|w| w != wanted).await;
}

/// The same, but a pause is not a new wish.
async fn replaced(wishes: &mut watch::Receiver<Vec<Wanted>>, wanted: &[Wanted]) {
    let _ = wishes.wait_for(|w| !w.is_empty() && w != wanted).await;
}

async fn keep(app: AppHandle, toolbox: Arc<Toolbox>, mut wishes: watch::Receiver<Vec<Wanted>>) {
    let mut failures = 0;
    loop {
        // Recording a key pauses, restores and then changes the shortcuts: take the last of these.
        while let Ok(Ok(())) = timeout(Duration::from_millis(300), wishes.changed()).await {}
        let wanted = wishes.borrow_and_update().clone();
        if wanted.is_empty() {
            other(&mut wishes, &wanted).await;
            continue;
        }
        let result = {
            let binding = bind(&wanted);
            tokio::pin!(binding);
            match timeout(Duration::from_secs(1), &mut binding).await {
                Ok(result) => Some(result),
                Err(_) => {
                    report(&app, &toolbox, Vec::new(), all(&wanted, "Waiting for your answer in the desktop's dialog"));
                    // The dialog can end up behind our window, and GNOME doesn't let us close it:
                    // changed shortcuts bring up a new one.
                    tokio::select! {
                        result = &mut binding => Some(result),
                        _ = replaced(&mut wishes, &wanted) => None,
                    }
                }
            }
        };
        let Some(result) = result else { continue };
        let mut bound = match result {
            Ok(bound) => bound,
            Err(failure) => {
                let (reason, again) = match &failure {
                    Failure::Declined => ("Not approved in your desktop's dialog", None),
                    // At login the desktop may not be ready yet.
                    Failure::Broken(error) => {
                        crate::applog::write(&format!("Global shortcuts could not be set up: {error}"));
                        failures += 1;
                        ("Your desktop does not give apps global shortcuts", (failures < 5).then(|| Duration::from_secs(1 << failures)))
                    }
                };
                report(&app, &toolbox, Vec::new(), all(&wanted, reason));
                // Not asked again until something changes: each time brings up the desktop's dialog.
                let _ = timeout(again.unwrap_or(Duration::MAX), other(&mut wishes, &wanted)).await;
                continue;
            }
        };
        failures = 0;
        let (active, unavailable) = outcome(&wanted, &bound.granted);
        report(&app, &toolbox, active, unavailable);
        loop {
            tokio::select! {
                _ = other(&mut wishes, &wanted) => break,
                Some(Ok(message)) = bound.pressed.next() => {
                    let body = message.body();
                    let Ok((session, id, _, options)) = body.deserialize::<(ObjectPath, String, u64, Details)>() else { continue };
                    let action = wanted.iter().find(|w| w.id() == id).map(|w| w.action.clone());
                    if let Some(action) = action.filter(|_| session.as_str() == bound.session) {
                        crate::quick::act(&app, &action, text(&options, "activation_token"));
                    }
                }
                Some(Ok(message)) = bound.changed.next() => {
                    let body = message.body();
                    let Ok((session, list)) = body.deserialize::<(ObjectPath, Vec<(String, Details)>)>() else { continue };
                    if session.as_str() == bound.session {
                        let (active, unavailable) = outcome(&wanted, &list);
                        report(&app, &toolbox, active, unavailable);
                    }
                }
                _ = bound.closed.next() => { sleep(Duration::from_secs(1)).await; break }
                _ = bound.gone.next() => { sleep(Duration::from_secs(1)).await; break }
            }
        }
        bound.close().await;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn want(action: &str, keys: &str) -> Wanted {
        Wanted { action: action.into(), keys: keys.into() }
    }

    fn details(trigger: Option<&str>) -> Details {
        trigger.map(|t| ("trigger_description".to_string(), Variant::from(t).try_into().unwrap())).into_iter().collect()
    }

    #[test]
    fn a_changed_key_is_a_new_shortcut_to_the_desktop() {
        let first = want("screenshot", "CommandOrControl+Alt+S");
        assert_eq!((first.id().as_str(), first.trigger().as_str()), ("screenshot-ctrl-alt-s", "CTRL+ALT+s"));
        let changed = want("screenshot", "CommandOrControl+Shift+S");
        assert_eq!((changed.id().as_str(), changed.trigger().as_str()), ("screenshot-ctrl-shift-s", "CTRL+SHIFT+s"));
        assert_eq!(want("record", "Super+F13").trigger(), "LOGO+F13");
    }

    #[test]
    fn keys_from_gnomes_description() {
        assert_eq!(keys_in("Press <Control><Alt>s").as_deref(), Some("CommandOrControl+Alt+S"));
        assert_eq!(keys_in("Trykk <Shift><Ctrl>F5").as_deref(), Some("CommandOrControl+Shift+F5"));
        assert_eq!(keys_in("Press <Control>s or <Alt>s"), None);
        assert_eq!(keys_in("Ctrl+Alt+S"), None);
    }

    #[test]
    fn the_page_learns_which_shortcuts_are_active() {
        let wanted = [want("screenshot", "CommandOrControl+Alt+S"), want("record", "CommandOrControl+Alt+R"), want("clipboard", "CommandOrControl+Alt+V"), want("transcribe", "CommandOrControl+Alt+T")];
        let granted = [
            ("screenshot-ctrl-alt-s".to_string(), details(Some("Press <Control><Alt>s"))),
            ("record-ctrl-alt-r".to_string(), details(None)),
            ("transcribe-ctrl-alt-t".to_string(), details(Some("Press <Super>t"))),
        ];
        let (active, unavailable) = outcome(&wanted, &granted);
        assert_eq!(active, ["screenshot", "transcribe"]);
        assert_eq!(unavailable["record"], "Your desktop has no keys for it");
        assert_eq!(unavailable["clipboard"], "Not approved in your desktop's dialog");
        assert_eq!(unavailable["transcribe"], "GNOME uses Super+T");
    }
}
