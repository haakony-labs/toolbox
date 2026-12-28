//! Checks what the speech detector lets through to Whisper, on the sample calls and on noises that
//! Whisper wrote words for. Needs ONNX Runtime, so it runs in CI (see .github/workflows/rust.yml)
//! or by hand:
//!
//! TOOLBOX_ORT_LIB=<libonnxruntime> cargo test -p toolbox-speakers --features onnx --test voice
//!
//! TOOLBOX_VOICE_CLIPS may name a folder of more 16 kHz mono WAV files, speech-*.wav and noise-*.wav.
#![cfg(feature = "onnx")]

use std::path::{Path, PathBuf};

use toolbox_speakers::voice::Detector;

/// A 16 kHz, 16-bit WAV file, one list of samples per channel.
fn wav(file: &Path) -> Vec<Vec<f32>> {
    let bytes = std::fs::read(file).unwrap();
    let channels = usize::from(bytes[22]);
    let data = bytes.windows(4).position(|w| w == b"data").unwrap() + 8;
    let samples: Vec<f32> = bytes[data..].chunks_exact(2).map(|b| f32::from(i16::from_le_bytes([b[0], b[1]])) / 32768.0).collect();
    (0..channels).map(|c| samples.iter().skip(c).step_by(channels).copied().collect()).collect()
}

/// Sound as a phone line carries it: roughly 300 to 3400 Hz.
fn telephone(samples: &[f32]) -> Vec<f32> {
    let mut sound = samples.to_vec();
    for (hz, high) in [(300.0f32, true), (300.0, true), (3400.0, false), (3400.0, false)] {
        // A second-order Butterworth filter.
        let w = std::f32::consts::TAU * hz / 16_000.0;
        let (cos, alpha) = (w.cos(), w.sin() / std::f32::consts::SQRT_2);
        let edge = if high { (1.0 + cos) / 2.0 } else { (1.0 - cos) / 2.0 };
        let middle = if high { -(1.0 + cos) } else { 1.0 - cos };
        let (mut x1, mut x2, mut y1, mut y2) = (0.0, 0.0, 0.0, 0.0);
        for v in &mut sound {
            let y = (edge * *v + middle * x1 + edge * x2 + 2.0 * cos * y1 - (1.0 - alpha) * y2) / (1.0 + alpha);
            (x2, x1, y2, y1) = (x1, *v, y1, y);
            *v = y;
        }
    }
    sound
}

/// Phrases as a call cuts them: a pause of 0.55 seconds ends one.
fn phrases(samples: &[f32]) -> Vec<&[f32]> {
    let mut found = Vec::new();
    let (mut start, mut quiet, mut spoken) = (0, 0, false);
    for (i, block) in samples.chunks(128).enumerate() {
        let loud = block.iter().map(|v| v * v).sum::<f32>() / block.len() as f32 > 0.000025;
        quiet = if loud { 0 } else { quiet + 128 };
        spoken |= loud;
        let end = (i * 128 + block.len()).min(samples.len());
        if quiet >= 8_800 || end - start >= 128_000 || end == samples.len() {
            if spoken {
                found.push(&samples[start..end]);
            }
            (start, quiet, spoken) = (end, 0, false);
        }
    }
    found
}

fn detector() -> Option<Detector> {
    let Some(library) = std::env::var_os("TOOLBOX_ORT_LIB") else {
        eprintln!("skipped: set TOOLBOX_ORT_LIB");
        return None;
    };
    Some(Detector::open(&PathBuf::from(library)).unwrap())
}

#[test]
fn every_phrase_of_the_sample_calls_is_speech() {
    let Some(mut detector) = detector() else { return };
    let calls = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../desktop/app/samples/wattn/audio");
    let mut count = 0;
    for name in ["01-regning", "02-hytte", "03-faktura-natural", "04-nyttaar-natural", "05-wattmeter", "05-wattmeter-natural"] {
        for (side, sound) in wav(&calls.join(format!("{name}.wav"))).into_iter().enumerate() {
            for (kind, sound) in [("as recorded", sound.clone()), ("over the phone", telephone(&sound)), ("quiet", sound.iter().map(|v| v * 0.25).collect())] {
                for (i, phrase) in phrases(&sound).into_iter().enumerate() {
                    count += 1;
                    let line = kind == "over the phone";
                    assert!(detector.speech(phrase, line).unwrap(), "{name}, side {side}, {kind}, phrase {i} ({} samples) was dropped", phrase.len());
                }
            }
        }
    }
    assert!(count > 200, "only {count} phrases");
}

#[test]
fn noise_is_not_speech() {
    let Some(mut detector) = detector() else { return };
    let folder = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/noise");
    for name in ["breath", "cough", "throat", "keyboard", "loudspeaker"] {
        let sound = &wav(&folder.join(format!("{name}.wav")))[0];
        // Wherever the steps of 32 ms happen to begin in it, and a bit louder or quieter.
        for (shift, gain) in (0..512).step_by(32).flat_map(|shift| [0.7, 1.0, 1.4].map(|gain| (shift, gain))) {
            let sound: Vec<f32> = std::iter::repeat_n(0.0, shift).chain(sound.iter().map(|v| v * gain)).collect();
            assert!(!detector.speech(&sound, false).unwrap(), "{name} counted as speech, {shift} samples later and {gain} times as loud");
        }
    }
    assert!(!detector.speech(&[], true).unwrap());
    assert!(!detector.speech(&vec![0.0; 48_000], true).unwrap());
}

#[test]
fn clips_from_a_folder() {
    let (Some(folder), Some(mut detector)) = (std::env::var_os("TOOLBOX_VOICE_CLIPS"), detector()) else { return };
    let mut wrong = Vec::new();
    let mut files: Vec<PathBuf> = std::fs::read_dir(folder).unwrap().map(|entry| entry.unwrap().path()).collect();
    files.sort();
    for file in &files {
        let name = file.file_name().unwrap().to_string_lossy().into_owned();
        if detector.speech(&wav(file)[0], false).unwrap() != name.starts_with("speech-") {
            wrong.push(name);
        }
    }
    assert!(wrong.is_empty(), "{} of {} clips judged wrongly: {wrong:?}", wrong.len(), files.len());
}
