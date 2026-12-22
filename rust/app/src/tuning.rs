//! The Speech settings test: every downloaded model on every device, timed on the same eight
//! seconds of sample audio, and the picks that "Automatic" uses for live transcription and for
//! finished lines.

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;

use serde_json::{Map, Value, json};
use tauri::{AppHandle, Emitter};

use crate::toolbox::Toolbox;

/// Seconds of audio in the test sample.
const SAMPLE_SECONDS: f64 = 8.0;
/// Live text is redone every two seconds, and Whisper takes about as long for a short phrase as for
/// this sample: it has to be done in two seconds.
pub const LIVE_SPEED: f64 = 4.0;
/// Finished lines only have to keep up with the sentences of a call: four seconds each.
pub const FINAL_SPEED: f64 = 2.0;

/// The models to try: every downloaded one, and the live and finished-lines files if they are
/// elsewhere. Smallest first.
fn models(toolbox: &Toolbox) -> Vec<PathBuf> {
    let mut found: Vec<PathBuf> = crate::models::MODELS
        .iter()
        .map(|(id, _, _)| toolbox.paths.models.join(format!("ggml-{id}.bin")))
        .filter(|path| path.is_file())
        .collect();
    let live = PathBuf::from(toolbox.setting("model").as_str().unwrap_or_default());
    for extra in [Some(live), toolbox.final_model()].into_iter().flatten() {
        if extra.is_file() && !found.contains(&extra) {
            found.push(extra);
        }
    }
    found.sort_by_key(|path| bytes(path));
    found
}

fn bytes(path: &Path) -> u64 {
    std::fs::metadata(path).map_or(0, |m| m.len())
}

/// A short name for a model file: "small", "large-v3-q5_0".
pub fn model_name(path: &Path) -> String {
    let stem = path.file_stem().and_then(|s| s.to_str()).unwrap_or_default();
    stem.strip_prefix("ggml-").unwrap_or(stem).to_string()
}

/// One model on one device: its result, or why it can't run there.
fn measure(
    toolbox: &Toolbox,
    settings: &Map<String, Value>,
    model: &Path,
    device: &Value,
    samples: &[f32],
    cancel: &Arc<AtomicBool>,
) -> Value {
    let id = device["id"].as_str().unwrap_or("cpu");
    let mut result = json!({
        "model": model.display().to_string(), "name": model_name(model), "bytes": bytes(model),
        "device": id, "deviceName": device["name"], "kind": device["kind"],
    });
    let fail = |mut result: Value, why: &str| {
        result["error"] = json!(why);
        result
    };
    if device["kind"] == "npu" && crate::compute::is_large(model) {
        return fail(result, "Too big for the NPU");
    }
    let mut trial = settings.clone();
    trial.insert("computeDevice".into(), json!(id));
    trial.insert("model".into(), json!(model.display().to_string()));
    let options = {
        let inventory = toolbox.inventory.lock().unwrap();
        let Some(inventory) = inventory.as_ref() else { return fail(result, "Devices not found yet") };
        let described = crate::compute::describe(&trial, inventory);
        if described["fallback"] == true || described["current"]["id"] != id {
            let issue = described["devices"]
                .as_array()
                .and_then(|all| all.iter().find(|d| d["id"] == id))
                .and_then(|d| d["issue"].as_str())
                .map(|issue| if device["kind"] == "npu" { "Needs the NPU files for this model".to_string() } else { issue.to_string() })
                .unwrap_or_else(|| "Unavailable".into());
            return fail(result, &issue);
        }
        crate::speech::Processor::new(&trial, inventory, "no", &toolbox.paths.encoder_cache, None).test_options(model)
    };
    let mut options = match options {
        Ok(options) => options,
        Err(error) => return fail(result, &error),
    };
    options.cancel = Some(cancel.clone());
    let started = Instant::now();
    let mut worker = match toolbox_speech::Worker::start(&options) {
        Ok(worker) => worker,
        Err(error) => return fail(result, &error.0),
    };
    let load = started.elapsed().as_secs_f64();
    // The first pass also warms the device up (shaders, caches); a quick model is timed again.
    let mut seconds = 0.0;
    for pass in 0..2 {
        let started = Instant::now();
        let text = match worker.transcribe(samples) {
            Ok(text) => text,
            Err(error) => return fail(result, &error.0),
        };
        seconds = started.elapsed().as_secs_f64();
        if pass == 0 && text.trim().is_empty() {
            return fail(result, "No words recognized");
        }
        if seconds > 4.0 || cancel.load(Ordering::SeqCst) {
            break;
        }
    }
    worker.stop();
    result["load"] = json!((load * 10.0).round() / 10.0);
    result["seconds"] = json!((seconds * 100.0).round() / 100.0);
    result["speed"] = json!((SAMPLE_SECONDS / seconds.max(0.01) * 10.0).round() / 10.0);
    result
}

/// The picks for live transcription and finished lines from test results.
///
/// Live: the largest model that runs at least `LIVE_SPEED` times real time (else the fastest),
/// on the NPU when it is fast enough there, which leaves the GPU to the finished lines.
/// Finished lines: a larger model that keeps up (`FINAL_SPEED`), preferably on another device so
/// both can work at once; none when no larger model keeps up.
pub fn recommend(results: &[Value]) -> Value {
    let ok: Vec<&Value> = results.iter().filter(|r| r.get("error").is_none() && r["speed"].is_number()).collect();
    let speed = |r: &Value| r["speed"].as_f64().unwrap_or(0.0);
    let size = |r: &Value| r["bytes"].as_u64().unwrap_or(0);
    let order = |a: f64, b: f64| a.partial_cmp(&b).unwrap_or(std::cmp::Ordering::Equal);
    let npu = |r: &Value| r["kind"] == "npu";
    let live = ok
        .iter()
        .copied()
        .filter(|r| speed(r) >= LIVE_SPEED)
        .max_by(|a, b| size(a).cmp(&size(b)).then(npu(a).cmp(&npu(b))).then(order(speed(a), speed(b))))
        .or_else(|| ok.iter().copied().max_by(|a, b| order(speed(a), speed(b))));
    let Some(live) = live else { return json!({ "live": null, "final": null }) };
    let finished = ok
        .iter()
        .copied()
        .filter(|r| speed(r) >= FINAL_SPEED && size(r) > size(live))
        .max_by(|a, b| {
            size(a).cmp(&size(b)).then((a["device"] != live["device"]).cmp(&(b["device"] != live["device"]))).then(order(speed(a), speed(b)))
        });
    let pick = |r: &Value| json!({ "model": r["model"], "name": r["name"], "device": r["device"], "deviceName": r["deviceName"], "speed": r["speed"] });
    json!({ "live": pick(live), "final": finished.map(pick) })
}

/// The settings "Automatic" leads to for the recommendation.
pub fn automatic(settings: &Map<String, Value>, recommended: &Value) -> Map<String, Value> {
    let mut changes = Map::new();
    let on = |key: &str| settings.get(key).and_then(Value::as_bool).unwrap_or(false);
    if on("liveAuto") && recommended["live"].is_object() {
        changes.insert("model".into(), recommended["live"]["model"].clone());
        changes.insert("computeDevice".into(), recommended["live"]["device"].clone());
    }
    if on("finalAuto") && recommended["live"].is_object() {
        let pick = &recommended["final"];
        changes.insert("finalModel".into(), if pick.is_object() { pick["model"].clone() } else { json!("") });
        changes.insert("finalDevice".into(), if pick.is_object() { pick["device"].clone() } else { json!("auto") });
        changes.insert("accuracy".into(), json!(false));
    }
    changes
}

/// The picks from the saved results, without models that were removed or devices that are gone.
pub fn picks(settings: &Map<String, Value>, inventory: Option<&crate::compute::Inventory>) -> Value {
    let results: Vec<Value> = settings
        .get("benchmarks")
        .and_then(|saved| saved["results"].as_array())
        .into_iter()
        .flatten()
        .filter(|r| r["model"].as_str().is_some_and(|m| Path::new(m).is_file()))
        .filter(|r| r["device"] == "cpu" || inventory.is_none_or(|i| i.devices.iter().any(|d| r["device"] == d.id.as_str())))
        .cloned()
        .collect();
    recommend(&results)
}

/// Settings changes with what "Automatic" makes of them. A running session keeps its models.
pub fn with_automatic(toolbox: &Toolbox, mut changes: Map<String, Value>) -> Map<String, Value> {
    if toolbox.active.lock().unwrap().is_empty() {
        let mut settings = toolbox.settings();
        settings.extend(changes.clone());
        let picked = picks(&settings, toolbox.inventory.lock().unwrap().as_ref());
        changes.extend(automatic(&settings, &picked));
    }
    changes
}

/// Runs the whole test and saves its results (and the automatic picks). `wav` is the sample.
pub async fn run(app: &AppHandle, toolbox: &Arc<Toolbox>, wav: Vec<u8>) -> Result<Value, String> {
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let busy = !toolbox.active.lock().unwrap().is_empty() || toolbox.downloading.lock().unwrap().is_some();
        let mut tester = toolbox.tester.lock().unwrap();
        if busy || tester.is_some() || toolbox.inventory.lock().unwrap().is_none() {
            return Err("Wait for the current task to finish.".into());
        }
        *tester = Some(cancel.clone());
    }
    let shown = app.clone();
    let worker_toolbox = toolbox.clone();
    let stop = cancel.clone();
    let outcome = tauri::async_runtime::spawn_blocking(move || -> Result<Vec<Value>, String> {
        let toolbox = worker_toolbox;
        let samples = crate::models::test_sample(&wav)?;
        let mut settings = toolbox.settings();
        settings.insert("language".into(), json!("no"));
        let devices: Vec<Value> = {
            let inventory = toolbox.inventory.lock().unwrap();
            let described = crate::compute::describe(&settings, inventory.as_ref().ok_or("Devices not found yet.")?);
            described["devices"].as_array().cloned().unwrap_or_default()
        };
        let models = models(&toolbox);
        if models.is_empty() {
            return Err("Download a Whisper model in Speech settings first.".into());
        }
        let total = models.len() * devices.len();
        let mut results = Vec::new();
        for model in &models {
            for device in &devices {
                if stop.load(Ordering::SeqCst) {
                    return Ok(results);
                }
                let _ = shown.emit("benchmarkProgress", json!({ "done": results.len(), "total": total,
                    "running": format!("{} on {}", model_name(model), device["name"].as_str().unwrap_or("CPU")) }));
                // A device that can't keep up with a smaller model isn't kept busy with a larger one.
                let slow = results.iter().any(|r: &Value| r["device"] == device["id"] && r["speed"].as_f64().is_some_and(|s| s < 1.0));
                let result = if slow {
                    json!({ "model": model.display().to_string(), "name": model_name(model), "bytes": bytes(model), "device": device["id"],
                        "deviceName": device["name"], "kind": device["kind"], "error": "Too slow: a smaller model can't keep up here" })
                } else {
                    measure(&toolbox, &settings, model, device, &samples, &stop)
                };
                if result["error"] == toolbox_speech::client::CANCELLED {
                    return Ok(results);
                }
                results.push(result);
                let _ = shown.emit("benchmarkProgress", json!({ "done": results.len(), "total": total, "results": results }));
            }
        }
        Ok(results)
    })
    .await
    .map_err(|e| e.to_string());
    toolbox.tester.lock().unwrap().take();
    let results = outcome??;
    if cancel.load(Ordering::SeqCst) {
        return Ok(json!({ "cancelled": true, "state": toolbox.state() }));
    }
    let saved = json!({ "at": chrono::Local::now().to_rfc3339(), "results": results });
    let changes = with_automatic(toolbox, Map::from_iter([("benchmarks".to_string(), saved)]));
    Ok(json!({ "state": toolbox.update(changes)? }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn result(name: &str, bytes: u64, device: &str, speed: f64) -> Value {
        let kind = device.split(':').next().unwrap();
        json!({ "model": format!("/m/ggml-{name}.bin"), "name": name, "bytes": bytes, "device": device, "deviceName": device,
            "kind": kind, "speed": speed })
    }

    #[test]
    fn live_takes_the_largest_fast_model_and_finished_lines_a_larger_one_elsewhere() {
        let results = [
            result("base", 148, "npu:NPU", 20.0),
            result("small", 488, "npu:NPU", 6.0),
            result("small", 488, "gpu:0", 9.0),
            result("large-v3-q5_0", 1081, "gpu:0", 2.0),
            result("large-v3-q5_0", 1081, "cpu", 0.4),
            json!({ "model": "/m/ggml-large-v3-q5_0.bin", "bytes": 1081, "device": "npu:NPU", "error": "Too big for the NPU" }),
        ];
        let picks = recommend(&results);
        assert_eq!(picks["live"]["name"], "small");
        assert_eq!(picks["live"]["device"], "npu:NPU");
        assert_eq!(picks["final"]["name"], "large-v3-q5_0");
        assert_eq!(picks["final"]["device"], "gpu:0");
    }

    #[test]
    fn slow_machines_get_the_fastest_live_model_and_no_finished_lines() {
        let results = [result("base", 148, "cpu", 3.0), result("small", 488, "cpu", 1.0)];
        let picks = recommend(&results);
        assert_eq!(picks["live"]["name"], "base");
        assert!(picks["final"].is_null());
        let settings = json!({ "liveAuto": true, "finalAuto": true });
        let changes = automatic(settings.as_object().unwrap(), &picks);
        assert_eq!(changes["model"], "/m/ggml-base.bin");
        assert_eq!(changes["finalModel"], "");
        let manual = automatic(json!({}).as_object().unwrap(), &picks);
        assert!(manual.is_empty());
    }
}
