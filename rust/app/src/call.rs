//! Live capture for calls and transcription. In Electron the screens captured sound with
//! getUserMedia and an AudioWorklet; here the inputs are opened in Rust, cut into phrases by the
//! same chunker, and only a short description of each phrase goes to the screens. They pass the
//! phrase back by reference to `speech` and `identify`, so audio never crosses into the web view.

use std::collections::VecDeque;
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use serde_json::{Value, json};
use tauri::{AppHandle, Emitter};
use toolbox_audio::capture::{self, Capture, Message, RATE, Source};
use toolbox_audio::{Aligner, Phrase, PhraseChunker, QUANTUM};

use crate::library::Library;

/// Phrases kept for `speech` and `identify` to look up. The screens stop at 12 waiting phrases.
const KEEP: usize = 48;

#[derive(Default)]
pub struct Phrases {
    next: u64,
    kept: VecDeque<(u64, Arc<Vec<Vec<f32>>>)>,
}

impl Phrases {
    fn add(&mut self, samples: Vec<Vec<f32>>) -> u64 {
        let id = self.next;
        self.next += 1;
        self.kept.push_back((id, Arc::new(samples)));
        while self.kept.len() > KEEP {
            self.kept.pop_front();
        }
        id
    }

    pub fn get(&self, id: u64, input: usize) -> Option<Vec<f32>> {
        self.kept.iter().find(|(k, _)| *k == id).and_then(|(_, s)| s.get(input).cloned())
    }
}

enum Control {
    Flush,
}

pub struct Session {
    control: Sender<Control>,
    thread: Option<JoinHandle<()>>,
}

/// One input of a session: its label in the transcript ("Me" or "Them") and where it comes from.
pub struct Input {
    pub label: String,
    pub source: Source,
}

fn describe(phrase: &Phrase, id: u64) -> Value {
    let inputs: Vec<Value> = phrase
        .samples
        .iter()
        .map(|s| json!({ "length": s.len(), "peak": s.iter().fold(0f32, |m, v| m.max(v.abs())) }))
        .collect();
    json!({ "id": id, "start": phrase.start, "draft": phrase.draft, "inputs": inputs })
}

impl Session {
    pub fn start(app: AppHandle, inputs: Vec<Input>, drafts: bool, phrases: Arc<Mutex<Phrases>>, library: Arc<Library>) -> Result<Self, String> {
        let labels: Vec<String> = inputs.iter().map(|i| i.label.clone()).collect();
        let (tx, rx) = mpsc::channel();
        let capture = Capture::start(inputs.into_iter().map(|i| i.source).collect(), tx).map_err(|e| e.0)?;
        let (control, commands) = mpsc::channel();
        let count = labels.len();
        let agent = labels.iter().position(|l| l == "Me");
        let caller = labels.iter().position(|l| l == "Them");
        let thread = thread::Builder::new()
            .name("call-session".into())
            .spawn(move || run(app, capture, rx, commands, count, drafts, phrases, library, agent, caller))
            .map_err(|e| e.to_string())?;
        Ok(Self { control, thread: Some(thread) })
    }

    /// Ends the inputs, sends the last phrase and then a `null` packet.
    pub fn flush(&mut self) {
        let _ = self.control.send(Control::Flush);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        self.flush();
    }
}

#[allow(clippy::too_many_arguments)]
fn run(
    app: AppHandle,
    capture: Capture,
    sound: Receiver<Message>,
    commands: Receiver<Control>,
    count: usize,
    drafts: bool,
    phrases: Arc<Mutex<Phrases>>,
    library: Arc<Library>,
    agent: Option<usize>,
    caller: Option<usize>,
) {
    // A device that stalls for half a second counts as missing until it catches up.
    let mut aligner = Aligner::new(count, RATE as usize / 2);
    let mut chunker = PhraseChunker::new(count, RATE as usize, drafts);
    let silence = [0f32; QUANTUM];
    let emit = |phrase: Phrase| {
        let id = phrases.lock().unwrap().add(phrase.samples.clone());
        let _ = app.emit("phrase", describe(&phrase, id));
    };
    // Call audio is written while the library has a recording open (Save audio is on).
    let mut step = |block: toolbox_audio::Block| {
        let side = |index: Option<usize>| index.and_then(|i| block[i].as_ref()).map_or(&silence[..], |q| &q[..]);
        if let Err(error) = library.append_wave(side(agent), side(caller)) {
            let _ = app.emit("soundError", format!("Could not save the call audio: {error}"));
        }
        let inputs: Vec<Option<&[f32]>> = block.iter().map(|b| b.as_ref().map(|q| &q[..])).collect();
        if let Some(phrase) = chunker.process(&inputs, QUANTUM) {
            emit(phrase);
        }
    };
    loop {
        match commands.try_recv() {
            Ok(Control::Flush) | Err(mpsc::TryRecvError::Disconnected) => break,
            Err(mpsc::TryRecvError::Empty) => {}
        }
        match sound.recv_timeout(Duration::from_millis(50)) {
            Ok(Message::Samples { input, samples }) => aligner.push(input, &samples),
            Ok(Message::Failed { input, error }) => {
                aligner.close(input);
                let _ = app.emit("soundError", format!("Sound input stopped: {error}"));
            }
            Err(RecvTimeoutError::Timeout) => {}
            Err(RecvTimeoutError::Disconnected) => break,
        }
        while let Some(block) = aligner.take() {
            step(block);
        }
    }
    capture.stop();
    while let Ok(message) = sound.try_recv() {
        if let Message::Samples { input, samples } = message {
            aligner.push(input, &samples);
        }
    }
    for block in aligner.drain() {
        step(block);
    }
    if let Some(phrase) = chunker.finish() {
        emit(phrase);
    }
    let _ = app.emit("phrase", Value::Null);
}

/// The sound devices for the Speech settings pickers.
pub fn devices() -> Result<Value, String> {
    let host = capture::host();
    let found = capture::devices(&host).map_err(|e| e.0)?;
    Ok(json!(found.iter().map(|d| json!({ "name": d.name, "id": d.id, "output": d.output, "default": d.default })).collect::<Vec<_>>()))
}

/// Phone and headset devices on Linux: each output (sink) with the input (source) on the same
/// sound card, as `pairDevices` in sound.cjs.
pub fn pair_devices(sinks: &Value, sources: &Value) -> Vec<Value> {
    let card = |device: &Value| device["properties"]["device.name"].as_str().map(String::from);
    let empty = Vec::new();
    let sources = sources.as_array().unwrap_or(&empty);
    sinks
        .as_array()
        .unwrap_or(&empty)
        .iter()
        .filter(|sink| sink["name"].as_str().is_some_and(|n| !n.is_empty()))
        .map(|sink| {
            let name = sink["name"].as_str().unwrap_or_default();
            let inputs: Vec<&Value> = sources
                .iter()
                .filter(|s| {
                    card(s).is_some()
                        && card(s) == card(sink)
                        && s["monitor_source"].as_str().is_none_or(str::is_empty)
                        && s["properties"]["device.class"] != "monitor"
                        && !s["name"].as_str().unwrap_or_default().ends_with(".monitor")
                })
                .collect();
            let wanted = |s: &&&Value| {
                let n = s["name"].as_str().unwrap_or_default().to_lowercase();
                n.contains("mic") || n.contains("mono") || n.contains("headset")
            };
            let input = inputs.iter().find(wanted).or(inputs.first()).and_then(|s| s["name"].as_str()).unwrap_or_default();
            let monitor = sink["monitor_source"].as_str().filter(|m| !m.is_empty()).map_or(format!("{name}.monitor"), String::from);
            let label = sink["description"].as_str().filter(|d| !d.is_empty()).unwrap_or(name);
            json!({ "id": name, "label": label, "monitor": monitor, "input": input })
        })
        .collect()
}

pub fn phone_devices() -> Result<Vec<Value>, String> {
    if !cfg!(target_os = "linux") {
        return Ok(Vec::new());
    }
    let list = |kind: &str| -> Result<Value, String> {
        let output = std::process::Command::new("pactl").args(["-f", "json", "list", kind]).output().map_err(|e| {
            if e.kind() == std::io::ErrorKind::NotFound {
                "Install pulseaudio-utils to choose a phone device.".to_string()
            } else {
                "Could not list sound devices.".to_string()
            }
        })?;
        serde_json::from_slice(&output.stdout).map_err(|_| "Could not list sound devices.".to_string())
    };
    let (sinks, sources) = (list("sinks")?, list("sources")?);
    Ok(pair_devices(&sinks, &sources).into_iter().filter(|d| d["input"].as_str().is_some_and(|i| !i.is_empty())).collect())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_headset_pairs_with_its_microphone() {
        let sinks = json!([
            { "name": "alsa_output.usb-Jabra.analog-stereo", "description": "Jabra Evolve", "monitor_source": "alsa_output.usb-Jabra.analog-stereo.monitor", "properties": { "device.name": "usb-Jabra" } },
            { "name": "alsa_output.pci.hdmi", "description": "HDMI", "properties": { "device.name": "pci" } }
        ]);
        let sources = json!([
            { "name": "alsa_output.usb-Jabra.analog-stereo.monitor", "monitor_source": "", "properties": { "device.name": "usb-Jabra", "device.class": "monitor" } },
            { "name": "alsa_input.usb-Jabra.mono-fallback", "properties": { "device.name": "usb-Jabra" } }
        ]);
        let pairs = pair_devices(&sinks, &sources);
        assert_eq!(pairs[0]["input"], "alsa_input.usb-Jabra.mono-fallback");
        assert_eq!(pairs[0]["monitor"], "alsa_output.usb-Jabra.analog-stereo.monitor");
        assert_eq!(pairs[0]["label"], "Jabra Evolve");
        assert_eq!(pairs[1]["input"], "");
        assert_eq!(pairs[1]["monitor"], "alsa_output.pci.hdmi.monitor");
    }
}
