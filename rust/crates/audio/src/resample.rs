//! Streaming sample-rate conversion to the 16 kHz that Whisper and the speaker model take.
//!
//! A windowed-sinc filter (Blackman window) with a precomputed table of filter phases, linearly
//! interpolated between phases. Output positions are kept as exact integer ratios, so a stream that
//! runs for hours does not drift. When the rate goes down, the cutoff moves down with it so that
//! nothing above the new Nyquist frequency folds back into speech.

use std::f64::consts::PI;

/// Zero crossings of the sinc on each side of the centre, at the output's cutoff.
const ZEROS: usize = 16;
/// Filter phases between two input samples.
const PHASES: usize = 256;
/// Cutoff as a share of the lower of the two Nyquist frequencies.
const ROLLOFF: f64 = 0.92;

pub struct Resampler {
    from: u64,
    to: u64,
    /// Taps on each side of the centre.
    half: usize,
    /// `PHASES + 1` rows of `2 * half` taps each.
    table: Vec<f32>,
    /// Input not yet consumed; `history[0]` is input sample `offset`.
    history: Vec<f32>,
    offset: i64,
    /// Output samples produced so far.
    produced: u64,
}

impl Resampler {
    pub fn new(from: u32, to: u32) -> Self {
        assert!(from > 0 && to > 0, "sample rates must be positive");
        let (from, to) = (u64::from(from), u64::from(to));
        let divisor = gcd(from, to);
        let (from, to) = (from / divisor, to / divisor);
        let cutoff = ROLLOFF * (to as f64 / from as f64).min(1.0);
        let half = ((ZEROS as f64 / cutoff).ceil() as usize).max(1);
        let width = 2 * half;
        let mut table = vec![0f32; (PHASES + 1) * width];
        for phase in 0..=PHASES {
            let fraction = phase as f64 / PHASES as f64;
            let row = &mut table[phase * width..(phase + 1) * width];
            let mut sum = 0.0;
            let mut taps = vec![0.0f64; width];
            for (k, tap) in taps.iter_mut().enumerate() {
                // Tap k reads input sample (floor(position) - half + 1 + k).
                let distance = (k as f64 - half as f64 + 1.0) - fraction;
                *tap = cutoff * sinc(cutoff * distance) * blackman(distance, half as f64);
                sum += *tap;
            }
            for (out, tap) in row.iter_mut().zip(&taps) {
                *out = (*tap / sum) as f32;
            }
        }
        Self {
            from,
            to,
            half,
            table,
            // Half a filter of silence before the stream, so output 0 lines up with input 0.
            history: vec![0.0; half - 1],
            offset: -(half as i64 - 1),
            produced: 0,
        }
    }

    /// Feeds input and appends every output sample it completes to `out`.
    pub fn process(&mut self, input: &[f32], out: &mut Vec<f32>) {
        if self.from == self.to {
            out.extend_from_slice(input);
            return;
        }
        self.history.extend_from_slice(input);
        let width = 2 * self.half;
        let end = self.offset + self.history.len() as i64;
        loop {
            // Output n sits at input position n * from / to.
            let numerator = self.produced * self.from;
            let first = (numerator / self.to) as i64 + 1 - self.half as i64;
            if first + width as i64 > end {
                break;
            }
            let exact = (numerator % self.to) as f64 * PHASES as f64 / self.to as f64;
            let phase = (exact.floor() as usize).min(PHASES - 1);
            let blend = (exact - phase as f64) as f32;
            let start = (first - self.offset) as usize;
            let window = &self.history[start..start + width];
            let low = &self.table[phase * width..(phase + 1) * width];
            let high = &self.table[(phase + 1) * width..(phase + 2) * width];
            let (mut a, mut b) = (0f32, 0f32);
            for ((&x, &l), &h) in window.iter().zip(low).zip(high) {
                a += x * l;
                b += x * h;
            }
            out.push(a + (b - a) * blend);
            self.produced += 1;
        }
        // Keep only what the next output sample still needs.
        let first = ((self.produced * self.from) / self.to) as i64 + 1 - self.half as i64;
        let drop = (first - self.offset).clamp(0, self.history.len() as i64) as usize;
        if drop > 0 {
            self.history.drain(..drop);
            self.offset += drop as i64;
        }
    }

    /// How far ahead of an output sample the filter must read, in input samples.
    pub fn lookahead(&self) -> usize {
        if self.from == self.to { 0 } else { self.half }
    }
}

fn sinc(x: f64) -> f64 {
    if x.abs() < 1e-12 { 1.0 } else { (PI * x).sin() / (PI * x) }
}

/// Blackman window over [-half, half].
fn blackman(distance: f64, half: f64) -> f64 {
    let t = (distance + half) / (2.0 * half);
    if !(0.0..=1.0).contains(&t) {
        return 0.0;
    }
    0.42 - 0.5 * (2.0 * PI * t).cos() + 0.08 * (4.0 * PI * t).cos()
}

fn gcd(mut a: u64, mut b: u64) -> u64 {
    while b != 0 {
        (a, b) = (b, a % b);
    }
    a
}

/// Averages interleaved frames down to one channel.
pub fn downmix(interleaved: &[f32], channels: usize, out: &mut Vec<f32>) {
    if channels <= 1 {
        out.extend_from_slice(interleaved);
        return;
    }
    let scale = 1.0 / channels as f32;
    out.extend(interleaved.chunks_exact(channels).map(|frame| frame.iter().sum::<f32>() * scale));
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tone(rate: u32, hz: f64, seconds: f64) -> Vec<f32> {
        let count = (rate as f64 * seconds) as usize;
        (0..count).map(|i| (0.5 * (2.0 * PI * hz * i as f64 / rate as f64).sin()) as f32).collect()
    }

    fn run(from: u32, to: u32, input: &[f32], block: usize) -> Vec<f32> {
        let mut resampler = Resampler::new(from, to);
        let mut out = Vec::new();
        for chunk in input.chunks(block) {
            resampler.process(chunk, &mut out);
        }
        out
    }

    /// Amplitude of `hz` in `signal`, by correlation, skipping the edges.
    fn level(signal: &[f32], rate: u32, hz: f64) -> f64 {
        let skip = rate as usize / 10;
        let body = &signal[skip..signal.len() - skip];
        let (mut s, mut c) = (0.0, 0.0);
        for (i, &x) in body.iter().enumerate() {
            let angle = 2.0 * PI * hz * (i + skip) as f64 / rate as f64;
            s += x as f64 * angle.sin();
            c += x as f64 * angle.cos();
        }
        2.0 * (s * s + c * c).sqrt() / body.len() as f64
    }

    #[test]
    fn keeps_speech_tones_at_common_rates() {
        for from in [8_000, 16_000, 22_050, 44_100, 48_000, 96_000] {
            let input = tone(from, 1_000.0, 1.0);
            let out = run(from, 16_000, &input, 441);
            let expected = 16_000;
            assert!((out.len() as i64 - expected as i64).abs() < 200, "{from}: {} samples", out.len());
            let amplitude = level(&out, 16_000, 1_000.0);
            assert!((amplitude - 0.5).abs() < 0.01, "{from}: amplitude {amplitude}");
        }
    }

    #[test]
    fn removes_tones_above_the_new_nyquist() {
        let input = tone(48_000, 11_000.0, 1.0);
        let out = run(48_000, 16_000, &input, 480);
        let energy: f64 = out[1600..out.len() - 1600].iter().map(|&x| (x as f64).powi(2)).sum::<f64>()
            / (out.len() - 3200) as f64;
        // 0.5 amplitude sine has power 0.125; it must fold back at least 60 dB quieter.
        assert!(energy < 0.125e-6, "aliased power {energy}");
    }

    #[test]
    fn block_size_does_not_change_the_output() {
        let input = tone(44_100, 440.0, 0.5);
        let a = run(44_100, 16_000, &input, 1);
        let b = run(44_100, 16_000, &input, 4096);
        assert_eq!(a, b);
    }

    #[test]
    fn same_rate_passes_samples_through() {
        let input: Vec<f32> = (0..1000).map(|i| ((i * 37) % 101) as f32 / 101.0 - 0.5).collect();
        let out = run(16_000, 16_000, &input, 64);
        assert!(out.len() > 900);
        for (a, b) in out.iter().zip(&input) {
            assert!((a - b).abs() < 1e-5, "{a} vs {b}");
        }
    }

    #[test]
    fn downmix_averages_channels() {
        let mut out = Vec::new();
        downmix(&[1.0, 0.0, 0.5, 0.5, -1.0, 1.0], 2, &mut out);
        assert_eq!(out, vec![0.5, 0.5, 0.0]);
    }
}
