//! Checks the CAM++ model through ort against onnxruntime-node, on phrases of a practice call.
//! Needs the model and ONNX Runtime, so it runs in CI (see .github/workflows/rust.yml) or by hand:
//!
//! node rust/tools/speaker-golden.cjs <campplus.onnx> <golden.json>
//! TOOLBOX_ORT_LIB=<libonnxruntime> TOOLBOX_SPEAKER_MODEL=<campplus.onnx> TOOLBOX_SPEAKER_GOLDEN=<golden.json> \
//!   cargo test -p toolbox-speakers --features onnx --test model
#![cfg(feature = "onnx")]

use std::path::PathBuf;

use serde_json::Value;
use toolbox_speakers::model::Recognizer;

fn channel(file: &str, which: usize, start: f64, seconds: f64) -> Vec<f32> {
    let bytes = std::fs::read(file).unwrap();
    let data = bytes.windows(4).position(|w| w == b"data").unwrap() + 8;
    // The practice calls are 16 kHz, 16-bit stereo: agent left, caller right.
    let first = (start * 16000.0) as usize;
    let count = (seconds * 16000.0) as usize;
    (first..first + count)
        .map(|frame| {
            let at = data + frame * 4 + which * 2;
            f32::from(i16::from_le_bytes([bytes[at], bytes[at + 1]])) / 32768.0
        })
        .collect()
}

#[test]
fn embeddings_and_labels_match_onnxruntime_node() {
    let (Some(library), Some(model), Some(golden)) = (
        std::env::var_os("TOOLBOX_ORT_LIB"),
        std::env::var_os("TOOLBOX_SPEAKER_MODEL"),
        std::env::var_os("TOOLBOX_SPEAKER_GOLDEN"),
    ) else {
        eprintln!("skipped: set TOOLBOX_ORT_LIB, TOOLBOX_SPEAKER_MODEL and TOOLBOX_SPEAKER_GOLDEN");
        return;
    };
    let golden: Value = serde_json::from_slice(&std::fs::read(golden).unwrap()).unwrap();
    let root = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../..");
    let (library, model) = (PathBuf::from(library), PathBuf::from(model));
    // One recognizer for raw vectors, one that labels phrases in order as a call would.
    let mut recognizer = Recognizer::open(&library, &model).unwrap();
    let mut labelled = Recognizer::open(&library, &model).unwrap();
    for phrase in golden["phrases"].as_array().unwrap() {
        let file = root.join(phrase["file"].as_str().unwrap());
        let samples = channel(
            file.to_str().unwrap(),
            phrase["channel"].as_u64().unwrap() as usize,
            phrase["start"].as_f64().unwrap(),
            phrase["seconds"].as_f64().unwrap(),
        );
        let ours = recognizer.embed(&samples).unwrap();
        let theirs: Vec<f64> = phrase["vector"].as_array().unwrap().iter().map(|v| v.as_f64().unwrap()).collect();
        match ours {
            None => assert!(theirs.is_empty(), "{phrase}: JS made a vector, Rust did not"),
            Some(ours) => {
                let cosine: f64 = ours.iter().zip(&theirs).map(|(a, b)| a * b).sum();
                assert!(cosine > 0.9999, "{}: cosine {cosine}", phrase["name"]);
            }
        }
        let label = labelled.identify(phrase["side"].as_str().unwrap(), &samples).unwrap();
        assert_eq!(label, phrase["label"].as_str().unwrap(), "{}", phrase["name"]);
    }
}
