//! Live capture for calls and transcription. In Electron the screens captured sound with
//! getUserMedia and an AudioWorklet; here the inputs are opened in Rust, cut into phrases by the
//! same chunker, and only a short description of each phrase goes to the screens. They pass the
//! phrase back by reference to `speech` and `identify`, so audio never crosses into the web view.

use std::collections::VecDeque;
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use helpdesk_speech::Side;
use serde_json::{Value, json};
use tauri::{AppHandle, Emitter};
use toolbox_audio::capture::{self, Capture, Message, RATE, Source};
use toolbox_audio::{Aligner, Phrase, PhraseChunker, QUANTUM};

use crate::library::Library;

/// Finished phrases, and as many drafts, kept for `speech` and `identify` to look up. The screens
/// stop at 12 waiting phrases.
const KEEP: usize = 24;
/// How often the phrase so far goes to the live text.
const DRAFT_EVERY: usize = RATE as usize / 2;
/// Sound can wait this long on its way here (see Aligner), so what is held back reaches past it.
const DELAY: u64 = RATE as u64 / 2;

struct Kept {
    id: u64,
    /// The phrase's first sample, the same for its drafts and its end.
    start: u64,
    draft: bool,
    samples: Vec<Vec<f32>>,
}

#[derive(Default)]
pub struct Phrases {
    next: u64,
    kept: VecDeque<Kept>,
    /// Each input's side of the call; None for an unknown label.
    sides: Vec<Option<Side>>,
    /// Samples heard in this session.
    heard: u64,
    /// Phrases that began before this point never leave the PC.
    held: u64,
}

impl Phrases {
    /// A new session: its inputs, and positions counted from zero again.
    fn begin(&mut self, labels: &[String]) {
        self.sides = labels.iter().map(|l| match l.as_str() {
            "Me" => Some(Side::Agent),
            "Them" => Some(Side::Caller),
            _ => None,
        }).collect();
        self.kept.clear();
        self.heard = 0;
        self.held = 0;
    }

    /// Keeps everything heard so far, and the phrase under way, on this PC.
    pub fn hold_back(&mut self) {
        self.held = if self.heard == 0 { 0 } else { self.heard + DELAY };
    }

    fn add(&mut self, start: u64, draft: bool, samples: Vec<Vec<f32>>) -> u64 {
        let id = self.next;
        self.next += 1;
        self.kept.push_back(Kept { id, start, draft, samples });
        // Counted apart: drafts are many, and must not push out a phrase that waits for its turn.
        if self.kept.iter().filter(|k| k.draft == draft).count() > KEEP
            && let Some(oldest) = self.kept.iter().position(|k| k.draft == draft)
        {
            self.kept.remove(oldest);
        }
        id
    }

    pub fn get(&self, id: u64, input: usize) -> Option<Vec<f32>> {
        self.kept.iter().find(|k| k.id == id).and_then(|k| k.samples.get(input).cloned())
    }

    /// Whose sound an input is.
    pub fn side(&self, input: usize) -> Option<Side> {
        self.sides.get(input).copied().flatten()
    }

    /// Whose phrase it is and its number in the call, if it may leave the PC. A phrase's drafts
    /// and its end share a number.
    pub fn place(&self, id: u64, input: usize) -> Option<(Side, u32)> {
        let kept = self.kept.iter().find(|k| k.id == id)?;
        let side = (*self.sides.get(input)?)?;
        (kept.start >= self.held).then_some((side, (kept.start / QUANTUM as u64) as u32))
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
        phrases.lock().unwrap().begin(&labels);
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
    let mut chunker = PhraseChunker::new(count, RATE as usize, drafts).drafts_every(DRAFT_EVERY);
    let silence = [0f32; QUANTUM];
    let emit = |phrase: Phrase| {
        let id = phrases.lock().unwrap().add(phrase.start, phrase.draft, phrase.samples.clone());
        let _ = app.emit("phrase", describe(&phrase, id));
    };
    // Call audio is written while the library has a recording open (Save audio is on).
    let mut step = |block: toolbox_audio::Block| {
        let side = |index: Option<usize>| index.and_then(|i| block[i].as_ref()).map_or(&silence[..], |q| &q[..]);
        if let Err(error) = library.append_wave(side(agent), side(caller)) {
            // Once: with the recording closed there is nothing more to write. The transcript goes on.
            let _ = library.finish_wave();
            crate::applog::notify(&app, "speechWarning", format!("The sound of this call is no longer saved: {error}. The transcription goes on."));
        }
        let inputs: Vec<Option<&[f32]>> = block.iter().map(|b| b.as_ref().map(|q| &q[..])).collect();
        let phrase = chunker.process(&inputs, QUANTUM);
        phrases.lock().unwrap().heard += QUANTUM as u64;
        if let Some(phrase) = phrase {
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
                crate::applog::notify(&app, "soundError", format!("Sound input stopped: {error}"));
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

/// The physical device in a Windows endpoint name: "Jabra Evolve2 65" in "Headset Microphone
/// (Jabra Evolve2 65)". macOS names a headset's input and output alike, so the whole name is used.
fn card_of(name: &str) -> String {
    let card = name.trim().strip_suffix(')').and_then(|rest| rest.rfind('(').map(|open| &rest[open + 1..])).unwrap_or(name);
    card.trim().to_lowercase()
}

/// Pairs each output with a microphone on the same device (Windows and macOS), as pair_devices
/// does with PulseAudio's card names.
pub fn pair_by_name(found: &[capture::DeviceInfo]) -> Vec<Value> {
    let mut pairs = Vec::new();
    for output in found.iter().filter(|d| d.output) {
        let card = card_of(&output.name);
        let inputs: Vec<&capture::DeviceInfo> = found.iter().filter(|d| !d.output && card_of(&d.name) == card).collect();
        let wanted = |d: &&&capture::DeviceInfo| {
            let n = d.name.to_lowercase();
            n.contains("mic") || n.contains("headset")
        };
        let Some(input) = inputs.iter().find(wanted).or(inputs.first()) else { continue };
        // "Headphones (AirPods)" and "Headset (AirPods)" are both outputs: keep their kind apart.
        let bracket = output.name.trim().strip_suffix(')').and_then(|rest| rest.rfind('(').map(|open| (rest[..open].trim(), rest[open + 1..].trim())));
        let twins = found.iter().filter(|d| d.output && card_of(&d.name) == card).count();
        let label = match bracket {
            Some((kind, device)) if twins > 1 && !kind.is_empty() => format!("{device} · {kind}"),
            Some((_, device)) => device.to_string(),
            None => output.name.clone(),
        };
        pairs.push(json!({ "id": output.name, "label": label, "monitor": output.name, "input": input.name }));
    }
    pairs
}

pub fn phone_devices() -> Result<Vec<Value>, String> {
    if !cfg!(target_os = "linux") {
        let found = capture::devices(&capture::host()).map_err(|e| e.0)?;
        return Ok(pair_by_name(&found));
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
    fn windows_endpoints_pair_by_the_device_in_brackets() {
        let device = |name: &str, output: bool| capture::DeviceInfo { name: name.into(), id: String::new(), output, default: false };
        let found = [
            device("Headset Microphone (Jabra Evolve2 65)", false),
            device("Microphone Array (Intel® Smart Sound Technology for Digital Microphones)", false),
            device("Headset Earphone (Jabra Evolve2 65)", true),
            device("Speakers (Realtek(R) Audio)", true),
            device("Headset (Håkon sine AirPods Pro - Find My)", false),
            device("Headphones (Håkon sine AirPods Pro - Find My)", true),
            device("Headset (Håkon sine AirPods Pro - Find My)", true),
            device("MacBook Pro Microphone", false),
            device("USB Headset", false),
            device("USB Headset", true),
        ];
        let pairs = pair_by_name(&found);
        assert_eq!(pairs.len(), 4);
        assert_eq!(pairs[0]["id"], "Headset Earphone (Jabra Evolve2 65)");
        assert_eq!(pairs[0]["input"], "Headset Microphone (Jabra Evolve2 65)");
        assert_eq!(pairs[0]["label"], "Jabra Evolve2 65");
        assert_eq!(pairs[1]["input"], "Headset (Håkon sine AirPods Pro - Find My)");
        assert_eq!(pairs[1]["label"], "Håkon sine AirPods Pro - Find My · Headphones");
        assert_eq!(pairs[2]["label"], "Håkon sine AirPods Pro - Find My · Headset");
        assert_eq!(pairs[3]["input"], "USB Headset");
    }

    #[test]
    fn only_phrases_begun_after_the_route_opened_leave_the_pc() {
        let mut phrases = Phrases::default();
        phrases.begin(&["Me".into(), "Them".into(), "Other".into()]);
        phrases.hold_back();
        let two = || vec![vec![0.0; 4], vec![0.0; 4], vec![0.0; 4]];
        // Opened before the first sound: everything goes.
        let first = phrases.add(0, false, two());
        assert_eq!(phrases.place(first, 0), Some((Side::Agent, 0)));
        assert_eq!(phrases.place(first, 2), None, "an unknown input stays here");
        // A meeting became a phone call four seconds in: the phrase under way stays here.
        phrases.heard = 64_000;
        phrases.hold_back();
        let (under_way, queued, next) = (phrases.add(51_200, false, two()), phrases.add(70_400, false, two()), phrases.add(72_064, false, two()));
        assert_eq!(phrases.place(under_way, 1), None);
        assert_eq!(phrases.place(queued, 1), None);
        assert_eq!(phrases.place(next, 1), Some((Side::Caller, 563)));
        // The next session counts from zero.
        phrases.begin(&["Them".into()]);
        let id = phrases.add(1280, false, vec![vec![0.0; 4]]);
        assert_eq!(phrases.place(id, 0), Some((Side::Caller, 10)));
        assert_eq!(phrases.place(next, 0), None);
    }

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
