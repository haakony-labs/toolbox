//! Whisper worker process: a line-for-line port of desktop/native/speech.cpp over whisper.cpp's
//! C API, so the same exit codes and output reach the app.
//!
//! toolbox-whisper --list
//! toolbox-whisper <model> <language> <threads> <cpu|coreml|gpu key|npu key> [encoder.xml cache]
//!
//! Exit codes: 2 bad arguments, 3 GPU not found, 4 model or backend failed to load, 5 encoder
//! (Core ML or OpenVINO) failed, 6 bad frame, 7 recognition failed, 8 other error.

use std::ffi::{CStr, CString, c_char, c_void};
use std::io::{self, Write};
use std::process::ExitCode;
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};

use toolbox_speech::frame::{Frame, FrameError, clean, read_frame};
use whisper_rs_sys as sys;

/// Three seconds: enough speech to trust the language Whisper hears.
const LANGUAGE_SAMPLES: usize = 3 * 16_000;

static EXPECTED: Mutex<String> = Mutex::new(String::new());
static INITIALIZED: AtomicBool = AtomicBool::new(false);
static FAILED: AtomicBool = AtomicBool::new(false);
static COREML: AtomicBool = AtomicBool::new(false);

unsafe extern "C" fn log_message(_level: sys::ggml_log_level, text: *const c_char, _: *mut c_void) {
    if text.is_null() {
        return;
    }
    let text = unsafe { CStr::from_ptr(text) }.to_string_lossy();
    if let Ok(expected) = EXPECTED.lock()
        && !expected.is_empty()
        && text.contains(expected.as_str())
    {
        INITIALIZED.store(true, Ordering::SeqCst);
    }
    if text.contains("failed to initialize") && text.contains("backend") {
        FAILED.store(true, Ordering::SeqCst);
    }
    if text.contains("Core ML model loaded") {
        COREML.store(true, Ordering::SeqCst);
    }
}

fn text(pointer: *const c_char) -> String {
    if pointer.is_null() { String::new() } else { clean(&unsafe { CStr::from_ptr(pointer) }.to_string_lossy()) }
}

/// Whisper takes an ordinal within the GPU subset. It is found again at launch, since device
/// order can change between discovery and transcription. With no selection, prints the list.
fn gpu_device(selected: Option<&str>) -> Option<i32> {
    let mut ordinal = 0;
    let stdout = io::stdout();
    let mut out = stdout.lock();
    for index in 0..unsafe { sys::ggml_backend_dev_count() } {
        let mut props: sys::ggml_backend_dev_props = unsafe { std::mem::zeroed() };
        unsafe { sys::ggml_backend_dev_get_props(sys::ggml_backend_dev_get(index), &mut props) };
        let gpu = props.type_ == sys::ggml_backend_dev_type_GGML_BACKEND_DEVICE_TYPE_GPU;
        if !gpu && props.type_ != sys::ggml_backend_dev_type_GGML_BACKEND_DEVICE_TYPE_IGPU {
            continue;
        }
        let description = text(props.description);
        let device_id = text(props.device_id);
        let id = if device_id.is_empty() { description.clone() } else { device_id };
        match selected {
            None => {
                let kind = if gpu { "gpu" } else { "integrated" };
                let _ = writeln!(out, "{kind}\t{id}\t{description}\t{}", props.memory_total);
            }
            Some(selected) if selected == id => {
                *EXPECTED.lock().unwrap() = format!("using {} backend", text(props.name));
                return Some(ordinal);
            }
            Some(_) => {}
        }
        ordinal += 1;
    }
    None
}

#[cfg(feature = "openvino")]
mod openvino {
    //! The NPUs OpenVINO can see, through its C API, as speech.cpp listed them with ov::Core.
    use std::ffi::{CStr, c_char, c_void};

    #[repr(C)]
    struct AvailableDevices {
        devices: *mut *mut c_char,
        size: usize,
    }

    unsafe extern "C" {
        fn ov_core_create(core: *mut *mut c_void) -> i32;
        fn ov_core_free(core: *mut c_void);
        fn ov_core_get_available_devices(core: *const c_void, devices: *mut AvailableDevices) -> i32;
        fn ov_available_devices_free(devices: *mut AvailableDevices);
        fn ov_core_get_property(core: *const c_void, device: *const c_char, key: *const c_char, value: *mut *mut c_char) -> i32;
        fn ov_free(content: *const c_char);
    }

    /// (device name, full name) for each NPU, such as ("NPU", "Intel(R) AI Boost").
    pub fn npus() -> Vec<(String, String)> {
        let mut found = Vec::new();
        let mut core = std::ptr::null_mut();
        if unsafe { ov_core_create(&mut core) } != 0 || core.is_null() {
            return found;
        }
        let mut list = AvailableDevices { devices: std::ptr::null_mut(), size: 0 };
        if unsafe { ov_core_get_available_devices(core, &mut list) } == 0 && !list.devices.is_null() {
            for index in 0..list.size {
                let name = unsafe { *list.devices.add(index) };
                if name.is_null() {
                    continue;
                }
                let name_text = unsafe { CStr::from_ptr(name) }.to_string_lossy().into_owned();
                if name_text != "NPU" && !name_text.starts_with("NPU.") {
                    continue;
                }
                let mut full = std::ptr::null_mut();
                let label = if unsafe { ov_core_get_property(core, name, c"FULL_DEVICE_NAME".as_ptr(), &mut full) } == 0 && !full.is_null() {
                    let text = unsafe { CStr::from_ptr(full) }.to_string_lossy().into_owned();
                    unsafe { ov_free(full) };
                    text
                } else {
                    "Intel NPU".to_string()
                };
                found.push((name_text, label));
            }
            unsafe { ov_available_devices_free(&mut list) };
        }
        unsafe { ov_core_free(core) };
        found
    }
}

#[cfg(feature = "openvino")]
fn list_npus() {
    let stdout = io::stdout();
    let mut out = stdout.lock();
    for (name, label) in openvino::npus() {
        let _ = writeln!(out, "npu\t{name}\t{}\t0", clean(&label));
    }
}

#[cfg(feature = "metal")]
fn metal_model(file: &CStr, params: sys::whisper_context_params) -> *mut sys::whisper_context {
    // Core ML builds look next to a model filename for an encoder. Loading through a reader keeps
    // a Metal-only selection independent of any installed encoder.
    use std::fs::File;
    use std::io::Read;
    unsafe extern "C" fn read(context: *mut c_void, buffer: *mut c_void, size: usize) -> usize {
        let file = unsafe { &mut *(context as *mut File) };
        let slice = unsafe { std::slice::from_raw_parts_mut(buffer as *mut u8, size) };
        let mut filled = 0;
        while filled < size {
            match file.read(&mut slice[filled..]) {
                Ok(0) | Err(_) => break,
                Ok(n) => filled += n,
            }
        }
        filled
    }
    unsafe extern "C" fn eof(context: *mut c_void) -> bool {
        use std::io::Seek;
        let file = unsafe { &mut *(context as *mut File) };
        let here = file.stream_position().unwrap_or(u64::MAX);
        let length = file.metadata().map(|m| m.len()).unwrap_or(0);
        here >= length
    }
    unsafe extern "C" fn close(context: *mut c_void) {
        drop(unsafe { Box::from_raw(context as *mut File) });
    }
    let Ok(path) = file.to_str() else { return std::ptr::null_mut() };
    let Ok(handle) = File::open(path) else { return std::ptr::null_mut() };
    let mut loader = sys::whisper_model_loader {
        context: Box::into_raw(Box::new(handle)) as *mut c_void,
        read: Some(read),
        eof: Some(eof),
        close: Some(close),
    };
    unsafe { sys::whisper_init_with_params(&mut loader, params) }
}

struct Context(*mut sys::whisper_context);

impl Drop for Context {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { sys::whisper_free(self.0) };
        }
    }
}

fn run() -> u8 {
    unsafe { sys::whisper_log_set(Some(log_message), std::ptr::null_mut()) };
    let args: Vec<String> = std::env::args().collect();
    if args.len() == 2 && args[1] == "--list" {
        #[cfg(feature = "openvino")]
        list_npus();
        #[cfg(not(feature = "openvino"))]
        gpu_device(None);
        let _ = io::stdout().flush();
        return 0;
    }
    if args.len() < 5 {
        return 2;
    }
    let (model, language, threads, device) = (&args[1], &args[2], &args[3], args[4].as_str());
    let Ok(model) = CString::new(model.as_str()) else { return 2 };
    let Ok(language) = CString::new(language.as_str()) else { return 2 };
    let mut params = unsafe { sys::whisper_context_default_params() };
    params.use_gpu = false;
    let openvino = cfg!(feature = "openvino");
    if !openvino && device != "cpu" && device != "coreml" {
        match gpu_device(Some(device)) {
            Some(ordinal) => {
                params.gpu_device = ordinal;
                params.use_gpu = true;
            }
            None => return 3,
        }
    }
    #[cfg(feature = "metal")]
    let context = Context(if params.use_gpu {
        metal_model(&model, params)
    } else {
        unsafe { sys::whisper_init_from_file_with_params(model.as_ptr(), params) }
    });
    #[cfg(not(feature = "metal"))]
    let context = Context(unsafe { sys::whisper_init_from_file_with_params(model.as_ptr(), params) });
    let coreml = COREML.load(Ordering::SeqCst);
    if context.0.is_null()
        || FAILED.load(Ordering::SeqCst)
        || (params.use_gpu && (!INITIALIZED.load(Ordering::SeqCst) || coreml))
    {
        return 4;
    }
    if device == "coreml" && !coreml {
        return 5;
    }
    #[cfg(feature = "openvino")]
    {
        if args.len() != 7 {
            return 5;
        }
        let (Ok(encoder), Ok(npu), Ok(cache)) =
            (CString::new(args[5].as_str()), CString::new(device), CString::new(args[6].as_str()))
        else {
            return 5;
        };
        let status = unsafe {
            sys::whisper_ctx_init_openvino_encoder(context.0, encoder.as_ptr(), npu.as_ptr(), cache.as_ptr())
        };
        if status != 0 {
            return 5;
        }
    }
    let mut options = unsafe { sys::whisper_full_default_params(sys::whisper_sampling_strategy_WHISPER_SAMPLING_BEAM_SEARCH) };
    options.n_threads = threads.parse::<i32>().unwrap_or(1).max(1);
    options.language = language.as_ptr();
    options.no_context = true;
    options.no_timestamps = true;
    options.print_realtime = false;
    options.print_progress = false;
    options.print_timestamps = false;
    options.print_special = false;
    // Live text is replaced within a second: one greedy pass, without the retries and the beam
    // search that make a finished phrase better and an unfinished one several times slower.
    let mut quick = unsafe { sys::whisper_full_default_params(sys::whisper_sampling_strategy_WHISPER_SAMPLING_GREEDY) };
    quick.n_threads = options.n_threads;
    quick.language = options.language;
    quick.no_context = true;
    quick.no_timestamps = true;
    quick.single_segment = true;
    quick.print_realtime = false;
    quick.print_progress = false;
    quick.print_timestamps = false;
    quick.print_special = false;
    quick.greedy.best_of = 1;
    quick.temperature_inc = 0.0;
    quick.suppress_nst = true;
    // Finding the language costs as much as the transcription, and the first second of a phrase
    // is too little to tell it from. With "auto", live text uses the one last heard.
    let automatic = language.as_bytes() == b"auto";

    let stdout = io::stdout();
    if writeln!(stdout.lock(), "READY").and_then(|_| stdout.lock().flush()).is_err() {
        return 0;
    }
    let stdin = io::stdin();
    let mut input = stdin.lock();
    // Owns the prompt text that options.initial_prompt points into.
    let mut prompt: Option<CString> = None;
    loop {
        match read_frame(&mut input) {
            Err(FrameError::End) => return 0,
            Err(FrameError::Invalid) => return 6,
            Ok(Frame::Prompt(text)) => {
                let next = (!text.is_empty()).then(|| CString::new(text.replace('\0', " ")).unwrap_or_default());
                drop(std::mem::replace(&mut prompt, next));
                options.initial_prompt = prompt.as_ref().map_or(std::ptr::null(), |p| p.as_ptr());
                quick.initial_prompt = options.initial_prompt;
            }
            Ok(frame @ (Frame::Phrase(_) | Frame::Live(_))) => {
                let (samples, params) = match frame {
                    Frame::Live(samples) => {
                        // Stops a loop on half a word: speech has fewer than ten tokens a second.
                        quick.max_tokens = 16 + (samples.len() / 1_600) as i32;
                        // On the CPU the encoder takes nearly all the time, always for 30 seconds of
                        // sound. It hears only the phrase (50 steps a second) and a margin here;
                        // with less than half the window it starts to repeat itself.
                        if device == "cpu" {
                            quick.audio_ctx = (samples.len() / 320 + 368).clamp(768, 1500) as i32;
                        }
                        (samples, quick)
                    }
                    Frame::Phrase(samples) => (samples, options),
                    Frame::Prompt(_) => unreachable!("matched above"),
                };
                let status = unsafe { sys::whisper_full(context.0, params, samples.as_ptr(), samples.len() as i32) };
                if status != 0 {
                    return 7;
                }
                if automatic && samples.len() >= LANGUAGE_SAMPLES {
                    let heard = unsafe { sys::whisper_lang_str(sys::whisper_full_lang_id(context.0)) };
                    if !heard.is_null() {
                        quick.language = heard;
                    }
                }
                let mut line = String::new();
                for segment in 0..unsafe { sys::whisper_full_n_segments(context.0) } {
                    line.push_str(&text(unsafe { sys::whisper_full_get_segment_text(context.0, segment) }));
                }
                let mut out = stdout.lock();
                if writeln!(out, "TEXT\t{}", clean(&line)).and_then(|_| out.flush()).is_err() {
                    return 0;
                }
            }
        }
    }
}

fn main() -> ExitCode {
    match std::panic::catch_unwind(run) {
        Ok(code) => ExitCode::from(code),
        Err(_) => ExitCode::from(8),
    }
}
