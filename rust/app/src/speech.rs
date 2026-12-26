//! Speech recognition for live calls and imports: the `speech`, `cancelDraft` and `identify`
//! handlers of main.cjs and `session()` in compute.cjs. Every model runs in a toolbox-whisper
//! worker; a GPU or NPU worker that fails falls back to a CPU worker with a warning.

use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use serde_json::{Map, Value};
use toolbox_speakers::model::Recognizer;
use toolbox_speakers::voice::Detector;
use toolbox_speech::{Worker, WorkerOptions};

use crate::compute::{self, Inventory};

/// What to run a model on, picked once per session from the settings.
#[derive(Clone)]
struct Choice {
    device: String,
    label: String,
    gpu: bool,
    /// The NPU through OpenVINO: its own worker, with the model's encoder.
    npu: bool,
    threads: usize,
}

/// Settings as the finished-lines model sees them: its own device and model.
pub fn final_settings(settings: &Map<String, Value>, model: &Path) -> Map<String, Value> {
    let mut changed = settings.clone();
    changed.insert("computeDevice".into(), settings.get("finalDevice").cloned().unwrap_or(Value::String("auto".into())));
    changed.insert("model".into(), Value::String(model.display().to_string()));
    changed
}

/// The chosen device, and for the NPU the GPU to fall back to before the CPU.
fn choose(settings: &Map<String, Value>, inventory: &Inventory) -> (Choice, Option<Choice>) {
    let described = compute::describe(settings, inventory);
    let threads = described["threads"].as_u64().unwrap_or(4) as usize;
    let choice = |device: &Value| {
        let kind = device["kind"].as_str().unwrap_or("cpu");
        if kind == "cpu" {
            return Choice { device: "cpu".into(), label: "CPU".into(), gpu: false, npu: false, threads };
        }
        Choice {
            device: device["key"].as_str().unwrap_or("cpu").into(),
            label: format!("{} on {}", device["backend"].as_str().unwrap_or("GPU"), device["name"].as_str().unwrap_or("GPU")),
            gpu: true,
            npu: kind == "npu",
            threads,
        }
    };
    let chosen = choice(&described["current"]);
    let devices = described["devices"].as_array().cloned().unwrap_or_default();
    let find = |kind: &str| devices.iter().find(|d| d["kind"] == kind).map(choice);
    let graphics = find("gpu").or_else(|| find("integrated"));
    let fallback = if chosen.npu { graphics } else { None };
    (chosen, fallback)
}

pub struct Processor {
    program: Option<PathBuf>,
    accelerated: Option<PathBuf>,
    neural: Option<PathBuf>,
    encoder_cache: PathBuf,
    language: String,
    choice: Choice,
    /// For the NPU: the GPU a failed model moves to, before the CPU.
    fallback: Option<Choice>,
    /// The model for finished lines, with its own device (Speech settings, Finished lines).
    final_model: Option<PathBuf>,
    final_choice: Choice,
    final_fallback: Option<Choice>,
    workers: HashMap<PathBuf, Arc<Mutex<Worker>>>,
    /// Models whose accelerated worker failed; they run on the CPU from then on.
    failed: HashSet<PathBuf>,
    prompt: String,
}

/// A warning for the screens, and whether the live model is the one that fell back.
pub type Warn = Box<dyn Fn(String, &Path) + Send + Sync>;

impl Processor {
    /// `final_model` runs on `finalDevice`; every other model on `computeDevice`.
    pub fn new(settings: &Map<String, Value>, inventory: &Inventory, language: &str, encoder_cache: &Path, final_model: Option<PathBuf>) -> Self {
        let (choice, fallback) = choose(settings, inventory);
        let (final_choice, final_fallback) = match &final_model {
            Some(model) => choose(&final_settings(settings, model), inventory),
            None => (choice.clone(), fallback.clone()),
        };
        Self {
            program: compute::worker_path(),
            accelerated: compute::gpu_worker_path(),
            neural: compute::npu_worker_path(),
            encoder_cache: encoder_cache.into(),
            language: language.into(),
            choice,
            fallback,
            final_model,
            final_choice,
            final_fallback,
            workers: HashMap::new(),
            failed: HashSet::new(),
            prompt: String::new(),
        }
    }

    fn cpu(&self) -> Choice {
        Choice { device: "cpu".into(), label: "CPU".into(), gpu: false, npu: false, threads: self.choice.threads }
    }

    /// The device for a model and, for the NPU, the GPU it falls back to.
    fn route(&self, model: &Path) -> (&Choice, &Option<Choice>) {
        if self.final_model.as_deref() == Some(model) { (&self.final_choice, &self.final_fallback) } else { (&self.choice, &self.fallback) }
    }

    fn options(&self, model: &Path, cpu: bool, testing: bool) -> Result<WorkerOptions, String> {
        let chosen = self.route(model).0;
        let choice = if cpu || !chosen.gpu { self.cpu() } else { chosen.clone() };
        self.options_on(model, choice, testing)
    }

    fn options_on(&self, model: &Path, choice: Choice, testing: bool) -> Result<WorkerOptions, String> {
        let program = if choice.npu { &self.neural } else if choice.gpu { &self.accelerated } else { &self.program };
        let program = program.clone().ok_or("The Whisper worker is missing from this build.")?;
        // The NPU needs the encoder made for this model; the first load compiles it, which the
        // device test may wait for.
        let openvino = if choice.npu { Some((compute::encoder_for(model)?, self.encoder_cache.clone())) } else { None };
        let ready_timeout = if choice.npu && testing { toolbox_speech::client::NPU_FIRST_LOAD_TIMEOUT } else { Duration::from_secs(120) };
        Ok(WorkerOptions {
            program,
            model: model.into(),
            language: self.language.clone(),
            threads: choice.threads,
            device: choice.device,
            openvino,
            ready_timeout,
            label: choice.label,
            cancel: None,
        })
    }

    /// The worker for a model, started on first use. A failed accelerated start falls back to CPU.
    pub fn worker(&mut self, model: &Path, warn: &Warn) -> Result<Arc<Mutex<Worker>>, String> {
        if !model.is_file() {
            return Err("Download or choose a Whisper model in Settings first.".into());
        }
        if let Some(worker) = self.workers.get(model)
            && !worker.lock().unwrap().is_failed()
        {
            return Ok(worker.clone());
        }
        let (chosen, fallback) = self.route(model);
        let (chosen, fallback) = (chosen.clone(), fallback.clone());
        let accelerated = chosen.gpu && !self.failed.contains(model);
        // Large models never go to the NPU: with the NPU chosen they run on the graphics (or the
        // CPU without one), as the Windows app did for "Best accuracy".
        let started = if chosen.npu && compute::is_large(model) {
            let choice = fallback.clone().unwrap_or_else(|| self.cpu());
            self.options_on(model, choice, false).and_then(|options| Worker::start(&options).map_err(|e| e.0))
        } else {
            self.options(model, !accelerated, false).and_then(|options| Worker::start(&options).map_err(|e| e.0))
        };
        let mut worker = match started {
            Ok(worker) => worker,
            Err(error) if accelerated => {
                self.failed.insert(model.into());
                // An NPU that can't take the model moves it to the GPU when there is one.
                let graphics = fallback.clone().and_then(|gpu| {
                    let label = gpu.label.clone();
                    let options = self.options_on(model, gpu, false).ok()?;
                    Worker::start(&options).ok().map(|worker| (worker, label))
                });
                match graphics {
                    Some((worker, label)) => {
                        warn(format!("{error} Using {label} for this model."), model);
                        worker
                    }
                    None => {
                        warn(format!("{error} Using CPU for this model."), model);
                        Worker::start(&self.options(model, true, false)?).map_err(|e| e.0)?
                    }
                }
            }
            Err(error) => return Err(error),
        };
        if !self.prompt.is_empty() {
            worker.prompt(&self.prompt).map_err(|e| e.0)?;
        }
        let worker = Arc::new(Mutex::new(worker));
        self.workers.insert(model.into(), worker.clone());
        Ok(worker)
    }

    /// Worker options on the chosen device with no CPU fallback, for the device test.
    pub fn test_options(&self, model: &Path) -> Result<WorkerOptions, String> {
        self.options(model, false, true)
    }

    pub fn set_prompt(&mut self, text: &str) {
        self.prompt = text.chars().take(1000).collect();
        for worker in self.workers.values() {
            let _ = worker.lock().unwrap().prompt(&self.prompt);
        }
    }

    /// Marks a model's accelerated worker as failed after it broke mid-session.
    fn broke(&mut self, model: &Path, warn: &Warn) -> bool {
        let chosen = self.route(model).0.clone();
        if !chosen.gpu || self.failed.contains(model) {
            return false;
        }
        self.failed.insert(model.into());
        self.workers.remove(model);
        warn(format!("{} could not process audio. Check the driver and model. Using CPU for this model.", chosen.label), model);
        true
    }
}

/// The running speech session, shared by the screens' calls.
#[derive(Default)]
pub struct Speech {
    pub processor: Mutex<Option<Processor>>,
    pub voices: Mutex<Option<Recognizer>>,
    /// Tells speech from other sound; None without ONNX Runtime, and then everything is transcribed.
    pub detector: Mutex<Option<Detector>>,
    /// Finished phrases of this session that nobody spoke in, for the log.
    pub unspoken: AtomicU32,
    /// Set by cancelDraft: the draft running now returns nothing.
    pub cancel_draft: AtomicBool,
    pub drafting: AtomicBool,
    /// How long the session's live passes and its whole phrases took, for the log.
    pub passes: Mutex<[Passes; 2]>,
}

#[derive(Default)]
pub struct Passes {
    count: u32,
    total: Duration,
    slowest: Duration,
}

impl Passes {
    fn add(&mut self, took: Duration) {
        self.count += 1;
        self.total += took;
        self.slowest = self.slowest.max(took);
    }

    fn summary(&self) -> String {
        if self.count == 0 {
            return "none".into();
        }
        let average = self.total.as_secs_f64() / f64::from(self.count);
        format!("{} at {average:.2} s, slowest {:.2} s", self.count, self.slowest.as_secs_f64())
    }
}

/// One line for the log when a session ends: models, devices and speeds, never any text.
pub fn session_summary(speech: &Speech, model: &Path) -> Option<String> {
    let [live, whole] = std::mem::take(&mut *speech.passes.lock().unwrap());
    let unspoken = speech.unspoken.swap(0, Ordering::SeqCst);
    if live.count + whole.count + unspoken == 0 {
        return None;
    }
    let processor = speech.processor.lock().unwrap();
    let processor = processor.as_ref()?;
    let place = |model: &Path| {
        let device = if processor.failed.contains(model) { "a fallback device" } else { &processor.route(model).0.label };
        format!("{} on {device}", crate::tuning::model_name(model))
    };
    let finished = processor.final_model.as_deref().map(|m| format!(", finished sentences {}", place(m))).unwrap_or_default();
    Some(format!("transcribed with {}{finished}, language {}; live passes: {}; whole phrases: {}; without speech: {unspoken}", place(model), processor.language, live.summary(), whole.summary()))
}

/// Opens the speech detector, once.
pub fn open_detector(speech: &Speech) -> Result<(), String> {
    let mut detector = speech.detector.lock().unwrap();
    if detector.is_none() {
        *detector = Some(Detector::open(&onnx_runtime().ok_or("ONNX Runtime is missing from this build.")?)?);
    }
    Ok(())
}

/// Whether somebody speaks in a phrase. Whisper writes words for a cough or a quiet room too, so a
/// phrase without speech never reaches it. True when that can't be told.
pub fn spoken(speech: &Speech, samples: &[f32], telephone: bool) -> bool {
    let mut detector = speech.detector.lock().unwrap();
    detector.as_mut().is_none_or(|detector| detector.speech(samples, telephone).unwrap_or(true))
}

/// Runs one phrase, retrying once on the CPU if an accelerated worker breaks.
/// `live` is a quick pass over a phrase that is still being spoken.
pub fn run(speech: &Speech, model: &Path, samples: &[f32], live: bool, warn: &Warn) -> Result<String, String> {
    for _ in 0..2 {
        let worker = {
            let mut processor = speech.processor.lock().unwrap();
            let processor = processor.as_mut().ok_or("Start transcription first.")?;
            processor.worker(model, warn)?
        };
        let mut worker = worker.lock().unwrap();
        let started = Instant::now();
        let result = if live { worker.transcribe_live(samples) } else { worker.transcribe(samples) };
        drop(worker);
        match result {
            Ok(text) => {
                speech.passes.lock().unwrap()[usize::from(!live)].add(started.elapsed());
                return Ok(text);
            }
            Err(error) => {
                let mut processor = speech.processor.lock().unwrap();
                let Some(processor) = processor.as_mut() else { return Err(error.0) };
                if !processor.broke(model, warn) {
                    processor.workers.remove(model);
                    return Err(error.0);
                }
            }
        }
    }
    Err("Speech recognition failed.".into())
}

/// The ONNX Runtime library for the speaker model and the speech detector: TOOLBOX_ORT_LIB, or the one beside the app.
pub fn onnx_runtime() -> Option<PathBuf> {
    if let Some(path) = std::env::var_os("TOOLBOX_ORT_LIB") {
        return Some(PathBuf::from(path));
    }
    let names: &[&str] = if cfg!(windows) {
        &["onnxruntime.dll"]
    } else if cfg!(target_os = "macos") {
        &["libonnxruntime.dylib"]
    } else {
        &["libonnxruntime.so", "libonnxruntime.so.1"]
    };
    names.iter().find_map(|n| crate::resource(n))
}
