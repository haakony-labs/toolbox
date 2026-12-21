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

pub fn max_threads() -> usize {
    std::thread::available_parallelism().map_or(4, |n| n.get())
}

pub fn default_threads() -> usize {
    12.min(max_threads().div_ceil(2))
}

fn valid_device(value: &str) -> bool {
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

pub fn discover(worker: Option<&Path>) -> Inventory {
    let backend = if cfg!(target_os = "macos") { "Metal" } else { "Vulkan" };
    let (devices, issue) = match worker {
        None => (Vec::new(), format!("{backend} is not included in this build.")),
        Some(worker) => match traced(toolbox_speech::list_devices(worker)) {
            Ok(devices) => (devices, String::new()),
            Err(_) => (Vec::new(), format!("Could not start {backend}. Check the driver and try again.")),
        },
    };
    let gpu_issue = if !issue.is_empty() {
        issue
    } else if devices.is_empty() {
        format!("No {backend} GPU detected.")
    } else {
        String::new()
    };
    let npu_issue = if cfg!(target_os = "macos") {
        "Core ML acceleration comes with the macOS build of the worker.".to_string()
    } else {
        "OpenVINO found no Intel NPU. Check the NPU driver and device permissions.".to_string()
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
    let mut devices: Vec<Value> = inventory
        .devices
        .iter()
        .map(|d| device_json(d, if d.kind == DeviceKind::Npu { "OpenVINO" } else { backend }))
        .collect();
    devices.push(cpu());
    let find_kind = |kind: &str| devices.iter().find(|d| d["kind"] == kind).cloned();
    let automatic = find_kind("gpu").or_else(|| find_kind("integrated")).unwrap_or_else(cpu);
    let selected = if device == "auto" { Some(automatic.clone()) } else { devices.iter().find(|d| d["id"] == device.as_str()).cloned() };
    let fallback = selected.as_ref().is_none_or(|s| s.get("issue").is_some());
    let neural = devices.iter().find(|d| d["kind"] == "npu");
    json!({
        "devices": devices,
        "automatic": automatic,
        "current": if fallback { cpu() } else { selected.unwrap_or_else(cpu) },
        "fallback": fallback,
        "threads": if threads > 0 { threads } else { default_threads() },
        "defaultThreads": default_threads(),
        "maxThreads": max_threads(),
        "gpuIssue": inventory.gpu_issue,
        "npuInfo": if neural.is_some() { "OpenVINO runs the encoder on the NPU. The CPU decodes text.".to_string() } else { inventory.npu_issue.clone() },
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
}
