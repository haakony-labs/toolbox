//! Which processor runs Whisper: a port of preferences, discover and describe in compute.cjs.

use std::path::{Path, PathBuf};

use serde_json::{Map, Value, json};
use toolbox_speech::{Device, DeviceKind};

pub struct Inventory {
    pub devices: Vec<Device>,
    pub gpu_issue: String,
    pub npu_issue: String,
}

/// The worker binary beside the app.
fn beside_app(name: &str) -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    let name = if cfg!(windows) { format!("{name}.exe") } else { name.to_string() };
    let path = exe.parent()?.join(name);
    path.exists().then_some(path)
}

/// The Whisper worker for the CPU. Packages ship it beside the app.
pub fn worker_path() -> Option<PathBuf> {
    beside_app("toolbox-whisper")
}

/// The accelerated worker (Vulkan, or Metal on macOS). It is a separate program because a
/// Vulkan build won't start on a PC without the Vulkan loader, and the CPU must still work
/// there. Without one, the CPU worker is used (it may have been built accelerated).
pub fn gpu_worker_path() -> Option<PathBuf> {
    beside_app("toolbox-whisper-gpu").or_else(worker_path)
}

/// The OpenVINO worker, which runs Whisper's encoder on an Intel NPU (Windows and Linux x86-64).
pub fn npu_worker_path() -> Option<PathBuf> {
    if cfg!(target_os = "macos") { None } else { beside_app("toolbox-whisper-npu") }
}

/// The OpenVINO encoder for a model: `<model>-encoder-openvino.xml` and its .bin beside it, also
/// for a quantized model (ggml-large-v3-q5_0.bin uses ggml-large-v3-encoder-openvino.xml), as
/// encoderFor in compute.cjs finds it.
pub fn encoder_for(model: &Path) -> Result<PathBuf, String> {
    let Some(stem) = model.file_stem().and_then(|s| s.to_str()) else {
        return Err("Choose a Whisper model to check for a matching encoder.".into());
    };
    let base = quantized_base(stem);
    if is_large(model) {
        return Err("The NPU runs the Base and Small models. Choose one of them, or the GPU or CPU for Large.".into());
    }
    for root in [stem, base] {
        let xml = model.with_file_name(format!("{root}-encoder-openvino.xml"));
        if xml.is_file() && xml.with_extension("bin").is_file() {
            return Ok(xml);
        }
    }
    Err(format!("Place {base}-encoder-openvino.xml and its .bin beside your Whisper model."))
}

/// Large v3 and its quantized and turbo versions: too big for the NPU.
pub fn is_large(model: &Path) -> bool {
    model.file_stem().and_then(|s| s.to_str()).is_some_and(|stem| stem.starts_with("ggml-large"))
}

/// "ggml-large-v3" for "ggml-large-v3-q5_0".
pub fn quantized_base(stem: &str) -> &str {
    match stem.rsplit_once("-q") {
        Some((base, quant)) if quant.len() == 3 && quant.as_bytes()[0].is_ascii_digit() && quant.as_bytes()[1] == b'_' && quant.as_bytes()[2].is_ascii_digit() => base,
        _ => stem,
    }
}

pub fn max_threads() -> usize {
    std::thread::available_parallelism().map_or(4, |n| n.get())
}

pub fn default_threads() -> usize {
    12.min(max_threads().div_ceil(2))
}

pub fn valid_device(value: &str) -> bool {
    if value == "auto" || value == "cpu" {
        return true;
    }
    let Some(rest) = value.strip_prefix("gpu:").or_else(|| value.strip_prefix("npu:")) else { return false };
    (1..=256).contains(&rest.chars().count()) && !rest.chars().any(|c| (c as u32) < 0x20)
}

/// `computeDevice` and `cpuThreads` as stored: anything odd falls back to automatic.
pub fn preferences(settings: &Map<String, Value>, max: usize) -> (String, usize) {
    // Number() in JS: the form sends text, a saved profile a number.
    let threads = match settings.get("cpuThreads") {
        Some(Value::Number(n)) => n.as_f64().unwrap_or(0.0),
        Some(Value::String(s)) => s.trim().parse().unwrap_or(0.0),
        _ => 0.0,
    };
    let threads = if threads.fract() == 0.0 && threads > 0.0 { (threads as usize).min(max) } else { 0 };
    let device = settings.get("computeDevice").and_then(Value::as_str).filter(|d| valid_device(d)).unwrap_or("auto");
    (device.to_string(), threads)
}

fn traced(listed: Result<Vec<Device>, toolbox_speech::Error>) -> Result<Vec<Device>, toolbox_speech::Error> {
    if std::env::var_os("TOOLBOX_TRACE").is_some() {
        eprintln!("devices: worker answered {:?}", listed.as_ref().map(Vec::len).map_err(|e| e.0.clone()));
    }
    listed
}

pub fn discover(worker: Option<&Path>, npu_worker: Option<&Path>) -> Inventory {
    let backend = if cfg!(target_os = "macos") { "Metal" } else { "Vulkan" };
    // Both lists at once: OpenVINO can take a few seconds to look at its devices.
    let (graphics, neural) = std::thread::scope(|scope| {
        let neural = scope.spawn(|| npu_worker.map(|w| traced(toolbox_speech::list_devices(w))));
        let graphics = worker.map(|w| traced(toolbox_speech::list_devices(w)));
        (graphics, neural.join().unwrap_or(None))
    });
    let (mut devices, issue) = match graphics {
        None => (Vec::new(), format!("{backend} is not included in this build.")),
        Some(Ok(devices)) => (devices.into_iter().filter(|d| d.kind != DeviceKind::Npu).collect(), String::new()),
        Some(Err(_)) => (Vec::new(), format!("Could not start {backend}. Check the driver and try again.")),
    };
    let gpu_issue = if !issue.is_empty() {
        issue
    } else if devices.is_empty() {
        format!("No {backend} GPU detected.")
    } else {
        String::new()
    };
    let npu_issue = match neural {
        _ if cfg!(target_os = "macos") => "Core ML acceleration comes with the macOS build of the worker.".to_string(),
        None => "OpenVINO is not included in this build.".to_string(),
        Some(Err(_)) => "Could not start OpenVINO. Check the NPU driver and try again.".to_string(),
        Some(Ok(found)) => {
            let npus: Vec<Device> = found.into_iter().filter(|d| d.kind == DeviceKind::Npu).collect();
            let none = npus.is_empty();
            devices.extend(npus);
            if none { "OpenVINO found no Intel NPU. Check the NPU driver and device permissions.".to_string() } else { String::new() }
        }
    };
    Inventory { devices, gpu_issue, npu_issue }
}

fn device_json(device: &Device, backend: &str) -> Value {
    let kind = match device.kind {
        DeviceKind::Gpu => "gpu",
        DeviceKind::Integrated => "integrated",
        DeviceKind::Npu => "npu",
    };
    json!({ "id": device.id, "kind": kind, "key": device.key, "name": device.name, "backend": backend, "bytes": device.bytes })
}

pub fn cpu() -> Value {
    json!({ "id": "cpu", "kind": "cpu", "name": "CPU", "description": "Processor" })
}

/// What the Speech settings show, as `describe()` returns it.
pub fn describe(settings: &Map<String, Value>, inventory: &Inventory) -> Value {
    let (device, threads) = preferences(settings, max_threads());
    let backend = if cfg!(target_os = "macos") { "Metal" } else { "Vulkan" };
    let model = settings.get("model").and_then(Value::as_str).filter(|m| !m.is_empty()).map(PathBuf::from);
    let mut devices: Vec<Value> = inventory
        .devices
        .iter()
        .map(|d| {
            let mut device = device_json(d, if d.kind == DeviceKind::Npu { "OpenVINO" } else { backend });
            if d.kind == DeviceKind::Npu {
                // The NPU runs the encoder that belongs to the chosen model.
                let encoder = model.as_deref().ok_or_else(|| "Choose a Whisper model to check for a matching encoder.".to_string()).and_then(encoder_for);
                match encoder {
                    Ok(xml) => device["encoder"] = json!(xml.display().to_string()),
                    Err(issue) => device["issue"] = json!(issue),
                }
            }
            device
        })
        .collect();
    devices.push(cpu());
    let find_kind = |kind: &str| devices.iter().find(|d| d["kind"] == kind).cloned();
    let automatic = find_kind("gpu").or_else(|| find_kind("integrated")).unwrap_or_else(cpu);
    let selected = if device == "auto" { Some(automatic.clone()) } else { devices.iter().find(|d| d["id"] == device.as_str()).cloned() };
    let neural = devices.iter().find(|d| d["kind"] == "npu").cloned();
    // Large models skip the NPU and go to the graphics: as the live model with the NPU chosen,
    // and for finished lines ("Best accuracy").
    let graphics = find_kind("gpu").or_else(|| find_kind("integrated"));
    let large_on_npu = selected.as_ref().is_some_and(|s| s["kind"] == "npu") && model.as_deref().is_some_and(is_large);
    let selected = if large_on_npu { Some(graphics.clone().unwrap_or_else(cpu)) } else { selected };
    let fallback = selected.as_ref().is_none_or(|s| s.get("issue").is_some());
    let current = if fallback { cpu() } else { selected.unwrap_or_else(cpu) };
    let npu_chosen = device.starts_with("npu:");
    let final_device = if npu_chosen && !fallback { graphics.unwrap_or_else(cpu) } else { current.clone() };
    json!({
        "devices": devices,
        "automatic": automatic,
        "current": current,
        "finalDevice": final_device["name"],
        "fallback": fallback,
        "threads": if threads > 0 { threads } else { default_threads() },
        "defaultThreads": default_threads(),
        "maxThreads": max_threads(),
        "gpuIssue": inventory.gpu_issue,
        "npuInfo": match &neural {
            None => json!(inventory.npu_issue),
            Some(npu) => npu.get("issue").cloned().unwrap_or_else(|| {
                let large = final_device["name"].as_str().filter(|_| npu_chosen).map(|name| format!(" Large models run on {name}.")).unwrap_or_default();
                json!(format!("OpenVINO runs the encoder on the NPU. The CPU decodes text.{large}"))
            }),
        },
        // Whether the NPU files for the chosen model can be downloaded here.
        // Bytes of NPU files that can be downloaded for the chosen model, 0 when none are needed.
        "npuDownload": if neural.as_ref().is_some_and(|n| n.get("issue").is_some()) {
            model.as_deref().and_then(crate::models::encoder_source).map_or(0, |e| e.bytes())
        } else {
            0
        },
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn preferences_fall_back_like_compute_cjs() {
        let settings = |v: Value| v.as_object().unwrap().clone();
        assert_eq!(preferences(&settings(json!({ "computeDevice": "gpu:10de", "cpuThreads": 4 })), 8), ("gpu:10de".into(), 4));
        assert_eq!(preferences(&settings(json!({ "computeDevice": "tpu:x", "cpuThreads": 2.5 })), 8), ("auto".into(), 0));
        assert_eq!(preferences(&settings(json!({ "computeDevice": "gpu:", "cpuThreads": 99 })), 8), ("auto".into(), 8));
        assert_eq!(preferences(&settings(json!({ "computeDevice": "cpu", "cpuThreads": "1" })), 8), ("cpu".into(), 1));
    }

    #[test]
    fn describe_picks_the_gpu_and_falls_back_to_cpu() {
        let inventory = Inventory {
            devices: toolbox_speech::parse_devices("gpu\t10de\tRTX 3060\t12\n"),
            gpu_issue: String::new(),
            npu_issue: "none".into(),
        };
        let auto = describe(json!({ "computeDevice": "auto" }).as_object().unwrap(), &inventory);
        assert_eq!(auto["current"]["id"], "gpu:10de");
        assert_eq!(auto["fallback"], false);
        let gone = describe(json!({ "computeDevice": "gpu:other" }).as_object().unwrap(), &inventory);
        assert_eq!(gone["current"]["id"], "cpu");
        assert_eq!(gone["fallback"], true);
    }

    #[test]
    fn the_npu_needs_the_models_encoder() {
        let inventory = Inventory {
            devices: toolbox_speech::parse_devices("npu\tNPU\tIntel(R) AI Boost\t0\n"),
            gpu_issue: "No Vulkan GPU detected.".into(),
            npu_issue: String::new(),
        };
        let settings = json!({ "computeDevice": "npu:NPU", "model": "/nowhere/ggml-small.bin" });
        let described = describe(settings.as_object().unwrap(), &inventory);
        assert_eq!(described["devices"][0]["kind"], "npu");
        assert!(described["devices"][0]["issue"].as_str().unwrap().contains("ggml-small-encoder-openvino.xml"));
        assert_eq!(described["fallback"], true);
        assert_eq!(described["npuDownload"], 352_616_620 + 519_190);
        let turbo = json!({ "computeDevice": "npu:NPU", "model": "/nowhere/ggml-large-v3-turbo-q5_0.bin" });
        assert_eq!(describe(turbo.as_object().unwrap(), &inventory)["npuDownload"], 0);
    }

    #[test]
    fn large_models_skip_the_npu_for_the_graphics() {
        let inventory = Inventory {
            devices: toolbox_speech::parse_devices("npu\tNPU\tIntel(R) AI Boost\t0\nintegrated\t0\tIntel(R) Arc(TM) Graphics\t0\n"),
            gpu_issue: String::new(),
            npu_issue: String::new(),
        };
        let large = json!({ "computeDevice": "npu:NPU", "model": "/nowhere/ggml-large-v3-q5_0.bin" });
        let described = describe(large.as_object().unwrap(), &inventory);
        assert_eq!(described["current"]["kind"], "integrated");
        assert_eq!(described["fallback"], false);
        assert_eq!(described["finalDevice"], "Intel(R) Arc(TM) Graphics");
    }
}
