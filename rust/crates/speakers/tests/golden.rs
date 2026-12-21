//! Golden tests against desktop/app/speakers.cjs. The fixtures come from rust/tools/golden.cjs.

use serde_json::Value;
use toolbox_speakers::{Tracker, features, prepare};

fn lcg(seed: u32) -> impl FnMut() -> f64 {
    let mut state = seed;
    move || {
        state = state.wrapping_mul(1664525).wrapping_add(1013904223);
        f64::from(state >> 8) / 16777216.0 - 0.5
    }
}

#[test]
fn features_match_the_js_fbank() {
    let fixture: Value = serde_json::from_str(include_str!("fixtures/fbank.json")).unwrap();
    let mut noise = lcg(fixture["seed"].as_u64().unwrap() as u32);
    let length = fixture["length"].as_u64().unwrap() as usize;
    let voice: Vec<f32> = (0..length).map(|i| ((if (i / 23) % 2 == 1 { -0.1 } else { 0.1 }) + noise() * 0.1) as f32).collect();
    let ours = features(&voice);
    let theirs: Vec<f64> = fixture["features"].as_array().unwrap().iter().map(|v| v.as_f64().unwrap()).collect();
    assert_eq!(ours.len(), theirs.len());
    let worst = ours.iter().zip(&theirs).map(|(a, b)| (f64::from(*a) - b).abs()).fold(0.0, f64::max);
    assert!(worst < 1e-4, "largest difference {worst}");
}

#[test]
fn voices_are_grouped_like_the_js_tracker() {
    let calls: Value = serde_json::from_str(include_str!("fixtures/tracker.json")).unwrap();
    let mut tracker = Tracker::new();
    for (n, call) in calls.as_array().unwrap().iter().enumerate() {
        let vector: Vec<f64> = call["vector"].as_array().unwrap().iter().map(|v| v.as_f64().unwrap()).collect();
        let id = tracker.assign(call["side"].as_str().unwrap(), &vector, call["seconds"].as_f64().unwrap());
        assert_eq!(id, call["id"].as_str().unwrap(), "call {n}");
    }
}

#[test]
fn short_phrases_are_skipped_and_medium_ones_tiled() {
    assert_eq!(prepare(&[0.1; 12000]), None);
    let tiled = prepare(&[0.5; 16000]).unwrap();
    assert_eq!(tiled.len(), toolbox_speakers::MIN_SAMPLES);
    assert_eq!(prepare(&[0.5; 40000]).unwrap().len(), 40000);
}
