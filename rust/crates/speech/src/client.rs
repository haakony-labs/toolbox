//! Drives one Whisper worker process, as `worker()` in compute.cjs does.

use std::io::{BufRead, BufReader};
use std::path::PathBuf;
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError};
use std::thread;
use std::time::Duration;

use crate::frame::{write_phrase, write_prompt};

/// How long a phrase may take before the worker counts as hung.
pub const PHRASE_TIMEOUT: Duration = Duration::from_secs(120);
/// First-time NPU compilation can take far longer than recognition (minutes for Small).
pub const NPU_FIRST_LOAD_TIMEOUT: Duration = Duration::from_secs(1200);
/// What a cancelled start or phrase returns.
pub const CANCELLED: &str = "Cancelled.";

#[derive(Debug, Clone)]
pub struct WorkerOptions {
    /// The worker binary (toolbox-whisper, or a speech.cpp build).
    pub program: PathBuf,
    pub model: PathBuf,
    /// Whisper language code, such as `no` or `en`.
    pub language: String,
    pub threads: usize,
    /// `cpu`, `coreml`, a GPU key from `--list`, or an NPU key with `openvino` set.
    pub device: String,
    /// OpenVINO encoder (.xml) and its cache folder.
    pub openvino: Option<(PathBuf, PathBuf)>,
    pub ready_timeout: Duration,
    /// Shown in errors, such as "Vulkan on NVIDIA GeForce RTX 3060".
    pub label: String,
    /// Set to stop the worker while it starts or works (a cancelled device test).
    pub cancel: Option<Arc<AtomicBool>>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Error(pub String);

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for Error {}

pub struct Worker {
    child: Child,
    stdin: Option<ChildStdin>,
    lines: Receiver<String>,
    openvino: bool,
    failed: Option<Error>,
    label: String,
    cancel: Option<Arc<AtomicBool>>,
}

impl Worker {
    /// Starts the worker and waits for `READY`.
    pub fn start(options: &WorkerOptions) -> Result<Self, Error> {
        let mut command = Command::new(&options.program);
        command
            .arg(&options.model)
            .arg(&options.language)
            .arg(options.threads.max(1).to_string())
            .arg(&options.device);
        if let Some((encoder, cache)) = &options.openvino {
            std::fs::create_dir_all(cache).map_err(|e| Error(format!("Could not create the OpenVINO cache: {e}")))?;
            command.arg(encoder).arg(cache);
        }
        command.stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::null());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            // Compiling the encoder for the NPU keeps every core busy for minutes: below normal
            // priority keeps the PC usable meanwhile.
            const BELOW_NORMAL_PRIORITY_CLASS: u32 = 0x0000_4000;
            let priority = if options.openvino.is_some() { BELOW_NORMAL_PRIORITY_CLASS } else { 0 };
            command.creation_flags(CREATE_NO_WINDOW | priority);
        }
        let mut child = command.spawn().map_err(|e| Error(format!("Could not start {}: {e}", options.label)))?;
        tie_to_app(&child);
        let stdout = child.stdout.take().expect("stdout is piped");
        let stdin = child.stdin.take();
        let (tx, lines) = mpsc::channel();
        thread::Builder::new()
            .name("whisper-worker-out".into())
            .spawn(move || {
                for line in BufReader::new(stdout).lines() {
                    let Ok(line) = line else { break };
                    if tx.send(line).is_err() {
                        break;
                    }
                }
            })
            .map_err(|e| Error(format!("Could not read from {}: {e}", options.label)))?;
        let mut worker = Self {
            child,
            stdin,
            lines,
            openvino: options.openvino.is_some(),
            failed: None,
            label: options.label.clone(),
            cancel: options.cancel.clone(),
        };
        worker.receive("READY", options.ready_timeout)?;
        Ok(worker)
    }

    fn fail(&mut self) -> Error {
        let error = self.failed.get_or_insert_with(|| {
            Error(format!("{} could not process audio. Check the driver and model.", self.label))
        });
        let error = error.clone();
        self.stdin.take();
        let _ = self.child.kill();
        let _ = self.child.wait();
        error
    }

    fn receive(&mut self, prefix: &str, timeout: Duration) -> Result<String, Error> {
        if let Some(error) = &self.failed {
            return Err(error.clone());
        }
        let deadline = std::time::Instant::now() + timeout;
        loop {
            if self.cancel.as_ref().is_some_and(|c| c.load(Ordering::SeqCst)) {
                self.failed = Some(Error(CANCELLED.into()));
                return Err(self.fail());
            }
            let left = deadline.saturating_duration_since(std::time::Instant::now());
            if left.is_zero() {
                // Named, so the error log tells a slow start (an NPU compiling) from a crash.
                let waited = if prefix == "READY" { "start" } else { "answer" };
                self.failed.get_or_insert_with(|| {
                    Error(format!("{} did not {waited} within {} s. Check the driver and model.", self.label, timeout.as_secs()))
                });
                return Err(self.fail());
            }
            // Short waits, so a cancel is seen within a quarter second.
            match self.lines.recv_timeout(left.min(Duration::from_millis(250))) {
                Err(RecvTimeoutError::Timeout) => continue,
                // whisper.cpp reports OpenVINO inference exceptions on stdout.
                Ok(line) if self.openvino && line.starts_with("in openvino ") => {
                    let detail: String = line.chars().take(300).collect();
                    self.failed.get_or_insert_with(|| Error(format!("{} could not process audio ({detail}).", self.label)));
                    return Err(self.fail());
                }
                Ok(line) => {
                    if let Some(rest) = line.strip_prefix(prefix) {
                        return Ok(rest.trim().to_string());
                    }
                }
                Err(RecvTimeoutError::Disconnected) => return Err(self.fail()),
            }
        }
    }

    fn write(&mut self, write: impl FnOnce(&mut ChildStdin) -> std::io::Result<()>) -> Result<(), Error> {
        if let Some(error) = &self.failed {
            return Err(error.clone());
        }
        let result = match self.stdin.as_mut() {
            Some(stdin) => write(stdin),
            None => Err(std::io::ErrorKind::BrokenPipe.into()),
        };
        result.map_err(|_| self.fail())
    }

    /// Glossary text for Whisper's initial prompt, used from the next phrase on. Cut to 1000
    /// characters as the session in compute.cjs does.
    pub fn prompt(&mut self, text: &str) -> Result<(), Error> {
        let text: String = text.chars().take(1000).collect();
        self.write(|stdin| write_prompt(stdin, &text))
    }

    /// Transcribes one phrase of 16 kHz mono samples.
    pub fn transcribe(&mut self, samples: &[f32]) -> Result<String, Error> {
        self.phrase(samples, false)
    }

    /// A quick pass over a phrase that is still being spoken, for text that is replaced soon.
    pub fn transcribe_live(&mut self, samples: &[f32]) -> Result<String, Error> {
        self.phrase(samples, true)
    }

    fn phrase(&mut self, samples: &[f32], live: bool) -> Result<String, Error> {
        if samples.is_empty() || samples.len() > crate::MAX_SAMPLES {
            return Err(Error("Invalid audio chunk.".into()));
        }
        self.write(|stdin| write_phrase(stdin, samples, live))?;
        self.receive("TEXT\t", PHRASE_TIMEOUT)
    }

    pub fn is_failed(&self) -> bool {
        self.failed.is_some()
    }

    pub fn stop(mut self) {
        self.shutdown();
    }

    fn shutdown(&mut self) {
        // Closing stdin ends the worker's read loop; kill it if it does not go.
        self.stdin.take();
        for _ in 0..20 {
            if matches!(self.child.try_wait(), Ok(Some(_))) {
                return;
            }
            thread::sleep(Duration::from_millis(25));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// Windows: puts the worker in a job that closes with this app, so it ends when the app quits or
/// is killed instead of carrying on alone (an NPU compile can run for many minutes).
#[cfg(windows)]
fn tie_to_app(child: &Child) {
    use std::os::windows::io::AsRawHandle;
    use std::sync::OnceLock;
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
        JobObjectExtendedLimitInformation, SetInformationJobObject,
    };
    // The handle stays open for the app's life; Windows closes it, and so the job, on exit.
    static JOB: OnceLock<usize> = OnceLock::new();
    let job = *JOB.get_or_init(|| unsafe {
        let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
        if job.is_null() {
            return 0;
        }
        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(
            job,
            JobObjectExtendedLimitInformation,
            &limits as *const _ as *const _,
            std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        );
        job as usize
    });
    if job != 0 {
        unsafe { AssignProcessToJobObject(job as _, child.as_raw_handle() as _) };
    }
}

#[cfg(not(windows))]
fn tie_to_app(_child: &Child) {}

impl Drop for Worker {
    fn drop(&mut self) {
        self.shutdown();
    }
}

/// Runs `program --list` and reads its devices.
pub fn list_devices(program: &std::path::Path) -> Result<Vec<crate::Device>, Error> {
    let mut child = Command::new(program)
        .arg("--list")
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|e| Error(format!("Could not start {}: {e}", program.display())))?;
    let mut stdout = child.stdout.take().expect("stdout is piped");
    let (tx, rx) = mpsc::channel();
    thread::spawn(move || {
        let mut text = String::new();
        let _ = std::io::Read::read_to_string(&mut stdout, &mut text);
        let _ = tx.send(text);
    });
    match rx.recv_timeout(Duration::from_secs(15)) {
        Ok(text) => {
            // The list is complete once stdout closes. A GPU driver can still hang the worker
            // while it shuts down (seen with Metal on CI), so don't wait for it for long.
            let deadline = std::time::Instant::now() + Duration::from_secs(2);
            while matches!(child.try_wait(), Ok(None)) && std::time::Instant::now() < deadline {
                thread::sleep(Duration::from_millis(20));
            }
            if matches!(child.try_wait(), Ok(None)) {
                let _ = child.kill();
                thread::spawn(move || child.wait());
            }
            Ok(crate::parse_devices(&text))
        }
        Err(_) => {
            // A worker stuck in a GPU driver may not die at once: reap it on its own thread so
            // the app does not wait for it.
            let _ = child.kill();
            thread::spawn(move || child.wait());
            Err(Error("Listing devices timed out. Check the driver and try again.".into()))
        }
    }
}

