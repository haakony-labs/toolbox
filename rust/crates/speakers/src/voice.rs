//! Tells speech from other sound with Silero VAD, so that Whisper never gets a cough, a keyboard or
//! a quiet room: it writes words for those too.
//!
//! The model is part of the program (`silero/`, v6.2.1, MIT) and runs on the ONNX Runtime that the
//! speaker model uses.

use std::path::Path;

use ort::session::Session;
use ort::session::builder::GraphOptimizationLevel;
use ort::value::Tensor;

use crate::model::environment;

const MODEL: &[u8] = include_bytes!("../silero/silero_vad.onnx");
/// Each step starts with the end of the one before it: one part in `OVERLAP` of a step.
const OVERLAP: usize = 8;
/// How sure Silero must be that a step of 32 ms is speech.
const SURE: f32 = 0.5;
/// Steps of speech that make a phrase speech: 0.1 seconds, less than half of a short "ja".
const STEPS: usize = 3;
/// Longer than one short word (1.2 seconds, with the pause that ends it), a phrase also has a step
/// that Silero is surer of. Every phrase in the sample calls does, also with noise as loud as the
/// voice; a loudspeaker near the microphone stays below 0.75, but gets its three steps now and then.
const WORD: f32 = 1.2;
const SURER: f32 = 0.8;

pub struct Detector {
    session: Session,
}

impl Detector {
    /// `library` is the ONNX Runtime shared library.
    pub fn open(library: &Path) -> Result<Self, String> {
        let session = Session::builder(environment(library)?)
            .and_then(|b| Ok(b.with_optimization_level(GraphOptimizationLevel::All)?))
            .and_then(|b| Ok(b.with_intra_threads(1)?))
            .and_then(|b| Ok(b.with_inter_threads(1)?))
            .and_then(|mut b| b.commit_from_memory(MODEL))
            .map_err(|e| e.to_string())?;
        Ok(Self { session })
    }

    /// Whether somebody speaks in a phrase: 16 kHz mono samples.
    ///
    /// `telephone` is for sound that may have come over a phone line. A line carries only 300 to
    /// 3400 Hz, and Silero finds speech in that more often when it gets it at 8 kHz, so such a
    /// phrase is judged both ways.
    pub fn speech(&mut self, samples: &[f32], telephone: bool) -> Result<bool, String> {
        Ok(self.spoken(samples, 16_000)? || (telephone && self.spoken(&half(samples), 8_000)?))
    }

    fn spoken(&mut self, samples: &[f32], rate: i64) -> Result<bool, String> {
        let needed = if samples.len() as f32 > WORD * rate as f32 { SURER } else { SURE };
        let step = if rate == 16_000 { 512 } else { 256 };
        let overlap = step / OVERLAP;
        let mut state = vec![0f32; 2 * 128];
        let mut input = vec![0f32; overlap + step];
        let (mut found, mut surest) = (0, 0f32);
        for block in samples.chunks(step) {
            input.copy_within(step.., 0);
            input[overlap..overlap + block.len()].copy_from_slice(block);
            input[overlap + block.len()..].fill(0.0);
            let error = |e: ort::Error| e.to_string();
            let sound = Tensor::from_array(([1usize, input.len()], input.clone())).map_err(error)?;
            let memory = Tensor::from_array(([2usize, 1, 128], state)).map_err(error)?;
            let rate = Tensor::from_array((Vec::<i64>::new(), vec![rate])).map_err(error)?;
            let outputs = self.session.run(ort::inputs!["input" => sound, "state" => memory, "sr" => rate]).map_err(error)?;
            let (_, chance) = outputs["output"].try_extract_tensor::<f32>().map_err(error)?;
            let chance = chance.first().copied().unwrap_or_default();
            surest = surest.max(chance);
            found += usize::from(chance >= SURE);
            if found >= STEPS && surest >= needed {
                return Ok(true);
            }
            state = outputs["stateN"].try_extract_tensor::<f32>().map_err(error)?.1.to_vec();
        }
        Ok(false)
    }
}

/// 16 kHz sound at 8 kHz, with everything above 4 kHz taken out first.
fn half(samples: &[f32]) -> Vec<f32> {
    const REACH: isize = 15;
    let filter: Vec<f32> = (-REACH..=REACH)
        .map(|i| {
            let x = i as f32 * std::f32::consts::FRAC_PI_2;
            let sinc = if i == 0 { 1.0 } else { x.sin() / x };
            let window = 0.5 + 0.5 * (i as f32 * std::f32::consts::PI / (REACH + 1) as f32).cos();
            0.5 * sinc * window
        })
        .collect();
    (0..samples.len())
        .step_by(2)
        .map(|centre| {
            filter
                .iter()
                .enumerate()
                .filter_map(|(i, weight)| samples.get(centre.checked_add_signed(i as isize - REACH)?).map(|v| v * weight))
                .sum()
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::half;

    fn loudness(samples: &[f32]) -> f32 {
        (samples.iter().map(|v| v * v).sum::<f32>() / samples.len() as f32).sqrt()
    }

    #[test]
    fn halving_the_rate_keeps_speech_and_drops_what_would_fold_back() {
        let tone = |hz: f32| -> Vec<f32> { (0..16_000).map(|i| (i as f32 * hz * std::f32::consts::TAU / 16_000.0).sin()).collect() };
        for (hz, low, high) in [(200.0, 0.69, 0.72), (1000.0, 0.69, 0.72), (3000.0, 0.65, 0.72), (5500.0, 0.0, 0.01), (7000.0, 0.0, 0.01)] {
            let halved = half(&tone(hz));
            assert_eq!(halved.len(), 8_000);
            let loud = loudness(&halved[100..7900]);
            assert!(loud > low - 1e-6 && loud < high, "{hz} Hz came out at {loud}");
        }
        assert!(half(&[]).is_empty());
    }
}
