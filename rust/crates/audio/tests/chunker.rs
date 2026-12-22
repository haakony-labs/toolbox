//! Golden tests against desktop/app/audio-worklet.js. The fixture comes from rust/tools/golden.cjs.

use serde_json::Value;
use toolbox_audio::{Phrase, PhraseChunker, QUANTUM, phrases};

fn lcg(seed: u32) -> impl FnMut() -> f64 {
    let mut state = seed;
    move || {
        state = state.wrapping_mul(1664525).wrapping_add(1013904223);
        f64::from(state >> 8) / 16777216.0 - 0.5
    }
}

/// The same signal as `signal()` in golden.cjs.
fn signal(segments: &Value, seed: u32) -> Vec<f32> {
    let mut noise = lcg(seed);
    let mut samples = Vec::new();
    for segment in segments.as_array().unwrap() {
        let kind = segment[0].as_str().unwrap();
        for _ in 0..segment[1].as_u64().unwrap() {
            let i = samples.len();
            samples.push(match kind {
                "speech" if (i / 20) % 2 == 1 => -0.2,
                "speech" => 0.2,
                "hiss" => (noise() * 0.008) as f32,
                _ => 0.0,
            });
        }
    }
    samples
}

fn fixture() -> Value {
    serde_json::from_str(include_str!("fixtures/chunker.json")).unwrap()
}

fn check(found: &[Phrase], expected: &Value) {
    let expected = expected.as_array().unwrap();
    assert_eq!(found.len(), expected.len());
    for (phrase, want) in found.iter().zip(expected) {
        assert_eq!(phrase.draft, want["draft"].as_bool().unwrap());
        assert_eq!(phrase.start, want["start"].as_u64().unwrap());
        assert_eq!(phrase.samples[0].len() as u64, want["length"].as_u64().unwrap());
        for (channel, sum) in phrase.samples.iter().zip(want["sums"].as_array().unwrap()) {
            let total: f64 = channel.iter().map(|&v| f64::from(v)).sum();
            assert!((total - sum.as_f64().unwrap()).abs() < 1e-9, "{total} vs {sum}");
        }
    }
}

#[test]
fn a_recording_splits_like_audio_phrases() {
    let fixture = fixture();
    let samples = signal(&fixture["a"], 7);
    check(&phrases(&samples, 16000), &fixture["single"]);
}

#[test]
fn two_inputs_with_drafts_and_a_missing_input_split_like_the_worklet() {
    let fixture = fixture();
    let one = signal(&fixture["a"], 7);
    let two = signal(&fixture["b"], 11);
    let missing = fixture["missing"].as_array().unwrap();
    let (gone_from, gone_to) = (missing[0].as_u64().unwrap() as usize, missing[1].as_u64().unwrap() as usize);
    let mut chunker = PhraseChunker::new(2, 16000, true);
    let mut found = Vec::new();
    let mut offset = 0;
    while offset + QUANTUM <= one.len() {
        let gone = offset >= gone_from && offset < gone_to;
        let second = (!gone).then(|| &two[offset..offset + QUANTUM]);
        found.extend(chunker.process(&[Some(&one[offset..offset + QUANTUM]), second], QUANTUM));
        offset += QUANTUM;
    }
    found.extend(chunker.finish());
    check(&found, &fixture["double"]);
}

#[test]
fn silence_alone_makes_no_phrase() {
    assert!(phrases(&vec![0.0; 48000], 16000).is_empty());
}

#[test]
fn drafts_come_as_often_as_asked() {
    let tone: Vec<f32> = (0..32_000).map(|i| (i as f32 * 0.1).sin() * 0.3).collect();
    let mut chunker = PhraseChunker::new(1, 16_000, true).drafts_every(8_000);
    let found: Vec<_> = tone.chunks_exact(QUANTUM).filter_map(|block| chunker.process(&[Some(block)], QUANTUM)).collect();
    assert!(found.iter().all(|p| p.draft && p.start == 0));
    assert!(found.iter().zip(1..).all(|(p, n)| (n * 8_000..n * 8_000 + QUANTUM).contains(&p.samples[0].len())));
    assert_eq!(found.len(), 4);
}
