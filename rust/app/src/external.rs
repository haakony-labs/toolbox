//! Transcribing phone calls outside this PC, on the HelpDesk server or by ElevenLabs behind it.
//! Off unless the agent picks it in Speech settings, and only for a live phone call: the screens
//! open the route when one starts and close it for a meeting. Practice calls, imported files and
//! everything said before the route opened stay on the local model, which also takes over whenever
//! HelpDesk doesn't answer.

use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use base64::Engine as _;
use helpdesk_speech::{Config, Engine, Error, Ready, Remote, Side, State};
use serde_json::{Value, json};
use tauri::{AppHandle, Emitter};

use crate::toolbox::Toolbox;

/// How long a finished phrase waits for a dropped connection to come back.
const PATIENCE: Duration = Duration::from_secs(3);
/// The same without a local model to turn to.
const PATIENCE_ALONE: Duration = Duration::from_secs(12);

/// The open route, if any.
#[derive(Default)]
pub struct Route {
    remote: Mutex<Option<Arc<Remote>>>,
    /// Counts opens and closes, so an open that finishes after a later close is dropped.
    turn: AtomicU64,
}

/// HelpDesk's audio key: the one remembered for this HelpDesk, which its latest welcome must match.
pub fn key(toolbox: &Toolbox) -> Result<[u8; 32], String> {
    let helpdesk = toolbox.helpdesk();
    let saved = helpdesk.get("speechKey").and_then(Value::as_str).unwrap_or_default();
    let offered = toolbox.link_status.lock().unwrap().speech.as_ref().map(|offer| offer.key.clone());
    if saved.is_empty() {
        return Err("HelpDesk doesn't offer transcription. An admin can turn it on in HelpDesk settings.".into());
    }
    if offered.is_some_and(|key| key != saved) {
        return Err("HelpDesk's audio key has changed, so no audio is sent. If HelpDesk was reinstalled, press Connect again.".into());
    }
    decode(saved).ok_or_else(|| "HelpDesk's audio key is not valid.".into())
}

pub fn decode(key: &str) -> Option<[u8; 32]> {
    base64::engine::general_purpose::STANDARD.decode(key).ok()?.try_into().ok()
}

/// Why audio can't go to this HelpDesk whatever its admin allows, if so.
pub fn refused(toolbox: &Toolbox) -> Option<String> {
    let helpdesk = toolbox.helpdesk();
    let url = helpdesk.get("url").and_then(Value::as_str).unwrap_or_default();
    helpdesk_speech::speech_url(url).err().or_else(|| key(toolbox).err())
}

/// The chosen engine; None for this PC.
fn chosen(toolbox: &Toolbox) -> Option<Engine> {
    toolbox.setting("speechEngine").as_str().and_then(Engine::parse)
}

fn config(toolbox: &Toolbox, engine: Engine) -> Result<Config, String> {
    let helpdesk = toolbox.helpdesk();
    if !helpdesk.get("enabled").and_then(Value::as_bool).unwrap_or(false) {
        return Err("Send calls to HelpDesk is off.".into());
    }
    let url = helpdesk_speech::speech_url(helpdesk.get("url").and_then(Value::as_str).unwrap_or_default())?;
    let language = toolbox.setting("language");
    Ok(Config {
        url,
        key: key(toolbox)?,
        token: toolbox.secrets.get("helpdesk"),
        client: format!("toolbox/{}", crate::toolbox::VERSION),
        engine,
        lang: language.as_str().unwrap_or("auto").into(),
        answer_within: helpdesk_speech::ANSWER_WITHIN,
    })
}

fn describe(engine: Engine, ready: Option<&Ready>, error: Option<&str>) -> Value {
    json!({ "engine": engine.as_str(), "label": engine.label(), "model": ready.map(|r| r.model.clone()), "error": error })
}

/// Opens the route for a phone call. Answers with what will transcribe it: null for this PC,
/// or the engine with an `error` when it can't be reached and this PC takes over.
pub async fn open(app: &AppHandle, toolbox: &Arc<Toolbox>) -> Value {
    close(toolbox);
    let Some(engine) = chosen(toolbox) else { return Value::Null };
    let turn = toolbox.route.turn.load(Ordering::SeqCst);
    let notice = {
        let app = app.clone();
        Arc::new(move |change: Result<Ready, String>| {
            let state = match &change {
                Ok(ready) => describe(engine, Some(ready), None),
                Err(reason) => {
                    crate::applog::write(&format!("{} transcription stopped: {reason}", engine.label()));
                    describe(engine, None, Some(reason))
                }
            };
            let _ = app.emit("speechRoute", state);
        })
    };
    let connected = match config(toolbox, engine) {
        Ok(config) => Remote::connect(config, notice).await.map_err(|e| e.to_string()),
        Err(reason) => Err(reason),
    };
    match connected {
        Ok(remote) => {
            let mut slot = toolbox.route.remote.lock().unwrap();
            if toolbox.route.turn.load(Ordering::SeqCst) != turn {
                return Value::Null;
            }
            let answer = match remote.state() {
                State::Connected(client) => describe(engine, Some(&client.ready), None),
                State::Down(reason) | State::Refused(reason) => describe(engine, None, Some(&reason)),
            };
            // What was said up to now, and the phrase under way, may belong to a meeting.
            toolbox.phrases.lock().unwrap().hold_back();
            *slot = Some(Arc::new(remote));
            answer
        }
        Err(reason) => {
            crate::applog::write(&format!("{} transcription not started: {reason}", engine.label()));
            describe(engine, None, Some(&reason))
        }
    }
}

/// Ends the route at once: whatever is said next is transcribed here.
pub fn close(toolbox: &Toolbox) {
    let mut slot = toolbox.route.remote.lock().unwrap();
    toolbox.route.turn.fetch_add(1, Ordering::SeqCst);
    slot.take();
}

pub fn is_open(toolbox: &Toolbox) -> bool {
    toolbox.route.remote.lock().unwrap().is_some()
}

/// Whether a phrase the screens refer to goes outside this PC: only one from a live phone call.
fn outside(toolbox: &Toolbox, input: &Value) -> Option<(Arc<Remote>, Side, u32)> {
    let remote = toolbox.route.remote.lock().unwrap().clone()?;
    let (phrase, input) = (input["ref"]["phrase"].as_u64()?, input["ref"]["input"].as_u64()?);
    let (side, number) = toolbox.phrases.lock().unwrap().place(phrase, input as usize)?;
    Some((remote, side, number))
}

/// The text of a phrase from outside, or None when it is for the local model: there is no route,
/// or it failed and there is a model here.
pub async fn transcribe(app: &AppHandle, toolbox: &Toolbox, input: &Value, samples: &[f32], end: bool) -> Option<String> {
    let (remote, side, number) = outside(toolbox, input)?;
    let local = Path::new(toolbox.setting("model").as_str().unwrap_or_default()).is_file();
    let patience = if local { PATIENCE } else { PATIENCE_ALONE };
    match remote.transcribe(side, number, samples.to_vec(), end, patience).await {
        Ok(text) => Some(text),
        // Drafts are disposable; the finished phrase reports any error.
        Err(_) if !end => Some(String::new()),
        Err(error) => {
            if let Error::Phrase(reason) = &error {
                crate::applog::write(&format!("{} could not transcribe a phrase: {reason}", remote.engine().label()));
            }
            if local {
                return None;
            }
            crate::applog::notify(app, "speechWarning", format!("A sentence was lost: {error} There is no speech model on this PC to use instead."));
            Some(String::new())
        }
    }
}
