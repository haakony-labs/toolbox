//! Transcribes a WAV file phrase by phrase through a worker process, as a call would.
//!
//! cargo run -p toolbox-speech --example transcribe -- <worker> <model> <file.wav> [language] [device] [prompt]
//!
//! With TOOLBOX_ENCODER=<encoder.xml> an OpenVINO worker runs the encoder on `device` (NPU, or CPU
//! with the CPU plugin beside it, to test without an NPU).

use std::time::{Duration, Instant};

use toolbox_audio::{Resampler, downmix, phrases};
use toolbox_speech::{Worker, WorkerOptions};

fn read_wav(path: &str) -> Result<(Vec<f32>, u32), Box<dyn std::error::Error>> {
    let bytes = std::fs::read(path)?;
    let find = |id: &[u8]| -> Option<(usize, usize)> {
        let mut at = 12;
        while at + 8 <= bytes.len() {
            let size = u32::from_le_bytes(bytes[at + 4..at + 8].try_into().unwrap()) as usize;
            if &bytes[at..at + 4] == id {
                return Some((at + 8, size));
            }
            at += 8 + size + (size & 1);
        }
        None
    };
    let (fmt, _) = find(b"fmt ").ok_or("no fmt chunk")?;
    let channels = u16::from_le_bytes([bytes[fmt + 2], bytes[fmt + 3]]) as usize;
    let rate = u32::from_le_bytes(bytes[fmt + 4..fmt + 8].try_into()?);
    let bits = u16::from_le_bytes([bytes[fmt + 14], bytes[fmt + 15]]);
    if bits != 16 {
        return Err("only 16-bit PCM".into());
    }
    let (data, size) = find(b"data").ok_or("no data chunk")?;
    let end = (data + size).min(bytes.len());
    let interleaved: Vec<f32> =
        bytes[data..end].chunks_exact(2).map(|b| f32::from(i16::from_le_bytes([b[0], b[1]])) / 32768.0).collect();
    let mut mono = Vec::new();
    downmix(&interleaved, channels, &mut mono);
    Ok((mono, rate))
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.len() < 3 {
        return Err("usage: transcribe <worker> <model> <file.wav> [language] [device] [prompt]".into());
    }
    let (samples, rate) = read_wav(&args[2])?;
    let mut audio = Vec::new();
    Resampler::new(rate, 16_000).process(&samples, &mut audio);
    let options = WorkerOptions {
        program: args[0].clone().into(),
        model: args[1].clone().into(),
        language: args.get(3).cloned().unwrap_or_else(|| "no".into()),
        threads: std::thread::available_parallelism().map_or(4, |n| n.get().min(8)),
        device: args.get(4).cloned().unwrap_or_else(|| "cpu".into()),
        // TOOLBOX_ENCODER names an OpenVINO encoder (.xml) for an OpenVINO worker.
        openvino: std::env::var_os("TOOLBOX_ENCODER").map(|xml| (xml.into(), std::env::temp_dir().join("toolbox-encoder-cache"))),
        ready_timeout: Duration::from_secs(120),
        label: "Whisper".into(),
        cancel: None,
    };
    let started = Instant::now();
    let mut worker = Worker::start(&options)?;
    println!("ready in {:.2}s", started.elapsed().as_secs_f64());
    if let Some(prompt) = args.get(5) {
        worker.prompt(prompt)?;
    }
    for phrase in phrases(&audio, 16_000) {
        let started = Instant::now();
        let text = worker.transcribe(&phrase.samples[0])?;
        println!(
            "[{:6.2}s +{:4.1}s] ({:.1}s) {text}",
            phrase.start as f64 / 16_000.0,
            phrase.samples[0].len() as f64 / 16_000.0,
            started.elapsed().as_secs_f64()
        );
    }
    worker.stop();
    Ok(())
}
