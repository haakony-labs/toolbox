//! Speaker labels, ported from desktop/app/speakers.cjs.
//!
//! WeSpeaker CAM++ expects Kaldi 80-bin log mel features with utterance mean normalization, at
//! 16 kHz with a Povey window. [`features`] computes them, [`Tracker`] groups the voice vectors
//! into Me, Person 1, Person 2 and so on. The ONNX model itself runs behind the `onnx` feature.

use std::collections::HashMap;
use std::f64::consts::PI;
use std::sync::OnceLock;

#[cfg(feature = "onnx")]
pub mod model;
#[cfg(feature = "onnx")]
pub mod voice;

const FRAME: usize = 400;
const HOP: usize = 160;
const FFT: usize = 512;
const BINS: usize = 80;
/// Utterances shorter than this get no vector and keep the previous label.
pub const MIN_SECONDS: f64 = 0.8;
/// CAM++ needs at least 2.1 seconds of frames; shorter phrases are tiled up to this.
pub const MIN_SAMPLES: usize = 33600;

struct Tables {
    window: [f32; FRAME],
    filters: Vec<Vec<(usize, f64)>>,
}

fn tables() -> &'static Tables {
    static TABLES: OnceLock<Tables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let mut window = [0f32; FRAME];
        for (i, w) in window.iter_mut().enumerate() {
            *w = (0.5 - 0.5 * (2.0 * PI * i as f64 / 399.0).cos()).powf(0.85) as f32;
        }
        let mel = |hz: f64| 1127.0 * (1.0 + hz / 700.0).ln();
        let step = (mel(8000.0) - mel(20.0)) / 81.0;
        let filters = (0..BINS)
            .map(|index| {
                let centre = mel(20.0) + (index + 1) as f64 * step;
                (0..FFT / 2)
                    .filter_map(|k| {
                        let w = 1.0 - (mel(k as f64 * 16000.0 / FFT as f64) - centre).abs() / step;
                        (w > 0.0).then_some((k, w))
                    })
                    .collect()
            })
            .collect();
        Tables { window, filters }
    })
}

/// In-place radix-2 FFT of 512 points, the same steps as the JS version.
fn fft(re: &mut [f64; FFT], im: &mut [f64; FFT]) {
    let mut j = 0usize;
    for i in 1..FFT {
        let mut bit = FFT >> 1;
        while j & bit != 0 {
            j ^= bit;
            bit >>= 1;
        }
        j ^= bit;
        if i < j {
            re.swap(i, j);
            im.swap(i, j);
        }
    }
    let mut length = 2;
    while length <= FFT {
        let angle = -2.0 * PI / length as f64;
        let (wr, wi) = (angle.cos(), angle.sin());
        for i in (0..FFT).step_by(length) {
            let (mut cr, mut ci) = (1.0f64, 0.0f64);
            for a in i..i + length / 2 {
                let b = a + length / 2;
                let tr = re[b] * cr - im[b] * ci;
                let ti = re[b] * ci + im[b] * cr;
                re[b] = re[a] - tr;
                im[b] = im[a] - ti;
                re[a] += tr;
                im[a] += ti;
                let next = cr * wr - ci * wi;
                ci = cr * wi + ci * wr;
                cr = next;
            }
        }
        length *= 2;
    }
}

/// 80 log mel energies per 10 ms frame, minus their mean over the utterance. Row-major frames.
pub fn features(samples: &[f32]) -> Vec<f32> {
    let Tables { window, filters } = tables();
    let frames = if samples.len() < FRAME { 0 } else { 1 + (samples.len() - FRAME) / HOP };
    let mut output = vec![0f32; frames * BINS];
    let mut sum = [0f64; BINS];
    let mut re = [0f64; FFT];
    let mut im = [0f64; FFT];
    for f in 0..frames {
        let frame = &samples[HOP * f..HOP * f + FRAME];
        let mean = frame.iter().fold(0.0, |m, &v| m + f64::from(v) / FRAME as f64);
        let mut last = f64::from(frame[0]) - mean;
        for i in 0..FRAME {
            let next = f64::from(frame[i]) - mean;
            re[i] = (next - 0.97 * last) * 32768.0 * f64::from(window[i]);
            last = next;
        }
        re[FRAME..].fill(0.0);
        im.fill(0.0);
        fft(&mut re, &mut im);
        for k in 0..FFT / 2 {
            re[k] = re[k] * re[k] + im[k] * im[k];
        }
        for (m, filter) in filters.iter().enumerate() {
            let energy: f64 = filter.iter().fold(0.0, |e, &(k, w)| e + w * re[k]);
            let value = energy.max(2f64.powi(-23)).ln() as f32;
            output[f * BINS + m] = value;
            sum[m] += f64::from(value);
        }
    }
    for (i, value) in output.iter_mut().enumerate() {
        *value = (f64::from(*value) - sum[i % BINS] / frames as f64) as f32;
    }
    output
}

/// A phrase ready for the model: `None` when it is too short to say who spoke, otherwise the
/// samples tiled up to [`MIN_SAMPLES`] when shorter.
pub fn prepare(samples: &[f32]) -> Option<Vec<f32>> {
    if (samples.len() as f64) / 16000.0 < MIN_SECONDS || samples.is_empty() {
        return None;
    }
    if samples.len() >= MIN_SAMPLES {
        return Some(samples.to_vec());
    }
    Some((0..MIN_SAMPLES).map(|i| samples[i % samples.len()]).collect())
}

/// Scales a model output to unit length; an all-zero output becomes empty.
pub fn normalize(vector: &[f32]) -> Vec<f64> {
    let length = vector.iter().map(|&v| f64::from(v) * f64::from(v)).sum::<f64>().sqrt();
    if length == 0.0 { Vec::new() } else { vector.iter().map(|&v| f64::from(v) / length).collect() }
}

struct Voice {
    id: String,
    sum: Vec<f64>,
}

#[derive(Default)]
struct Side {
    voices: Vec<Voice>,
    last: Option<String>,
}

/// Groups voice vectors per input. The first microphone voice is Me; others become Person 1,
/// Person 2 and so on, numbered across both inputs. Short replies may inherit the previous label.
#[derive(Default)]
pub struct Tracker {
    sides: HashMap<String, Side>,
    next: usize,
}

impl Tracker {
    pub fn new() -> Self {
        Self { sides: HashMap::new(), next: 1 }
    }

    /// The label for a phrase on `side` ("Me" or "Them"). An empty vector means too short to tell.
    pub fn assign(&mut self, side: &str, vector: &[f64], seconds: f64) -> String {
        let group = self.sides.entry(side.to_string()).or_default();
        if vector.is_empty()
            && let Some(last) = &group.last
        {
            return last.clone();
        }
        let mut best: Option<usize> = None;
        let mut score = f64::NEG_INFINITY;
        for (i, voice) in group.voices.iter().enumerate() {
            if voice.sum.is_empty() {
                continue;
            }
            let dot: f64 = voice.sum.iter().zip(vector).map(|(a, b)| a * b).sum();
            let similarity = dot / voice.sum.iter().map(|v| v * v).sum::<f64>().sqrt();
            if similarity > score {
                best = Some(i);
                score = similarity;
            }
        }
        if score < (if seconds < 2.0 { 0.3 } else { 0.5 }) && group.voices.len() < 8 {
            best = group.voices.iter().position(|v| v.sum.is_empty());
            if best.is_none()
                && seconds < 2.0
                && let Some(last) = &group.last
            {
                return last.clone();
            }
        }
        let index = match best {
            Some(index) => index,
            None => {
                let id = if side == "Me" && group.voices.is_empty() {
                    "Me".to_string()
                } else {
                    let id = format!("Person {}", self.next);
                    self.next += 1;
                    id
                };
                group.voices.push(Voice { id, sum: Vec::new() });
                group.voices.len() - 1
            }
        };
        let voice = &mut group.voices[index];
        if voice.sum.is_empty() {
            voice.sum = vec![0.0; vector.len()];
        }
        for (total, v) in voice.sum.iter_mut().zip(vector) {
            *total += v * seconds.min(10.0);
        }
        group.last = Some(voice.id.clone());
        voice.id.clone()
    }
}
