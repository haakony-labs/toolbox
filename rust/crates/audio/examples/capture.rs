//! Lists devices, then records the default microphone and the default output for a few seconds
//! and prints the level of each, as the call screen's meters would.
//!
//! cargo run -p toolbox-audio --features capture --example capture -- [seconds] [mic name] [output name]

use std::sync::mpsc;
use std::time::{Duration, Instant};

use toolbox_audio::capture::{self, Capture, Message, Source};
use toolbox_audio::{Aligner, PhraseChunker, QUANTUM};

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let mut args = std::env::args().skip(1);
    let seconds: f64 = args.next().map(|s| s.parse()).transpose()?.unwrap_or(3.0);
    let mic = args.next().filter(|s| !s.is_empty());
    let output = args.next().filter(|s| !s.is_empty());

    let host = capture::host();
    println!("host: {:?}", host.id());
    for device in capture::devices(&host)? {
        println!(
            "  {} {}{}",
            if device.output { "out" } else { "in " },
            device.name,
            if device.default { " (default)" } else { "" }
        );
    }

    let (tx, rx) = mpsc::channel();
    let capture = Capture::start(vec![Source::Microphone(mic), Source::Loopback(output)], tx)?;
    println!("opened at {:?} Hz", capture.rates);
    let mut aligner = Aligner::new(2, capture::RATE as usize / 2);
    let mut chunker = PhraseChunker::new(2, capture::RATE as usize, true);
    let mut power = [0f64; 2];
    let mut quanta = 0u64;
    let end = Instant::now() + Duration::from_secs_f64(seconds);
    while Instant::now() < end {
        match rx.recv_timeout(Duration::from_millis(100)) {
            Ok(Message::Samples { input, samples }) => aligner.push(input, &samples),
            Ok(Message::Failed { input, error }) => {
                println!("input {input} failed: {error}");
                aligner.close(input);
            }
            Err(_) => {}
        }
        while let Some(block) = aligner.take() {
            quanta += 1;
            for (slot, samples) in power.iter_mut().zip(&block) {
                if let Some(samples) = samples {
                    *slot += samples.iter().map(|&v| f64::from(v).powi(2)).sum::<f64>();
                }
            }
            let inputs: Vec<Option<&[f32]>> = block.iter().map(|b| b.as_ref().map(|q| &q[..])).collect();
            if let Some(phrase) = chunker.process(&inputs, QUANTUM) {
                println!(
                    "{} at {:.2}s, {:.2}s long",
                    if phrase.draft { "draft " } else { "phrase" },
                    phrase.start as f64 / f64::from(capture::RATE),
                    phrase.samples[0].len() as f64 / f64::from(capture::RATE)
                );
            }
        }
    }
    capture.stop();
    let samples = quanta as f64 * QUANTUM as f64;
    println!("{:.2}s aligned", samples / f64::from(capture::RATE));
    for (input, p) in power.iter().enumerate() {
        println!("input {input}: rms {:.4}, dropped {}", (p / samples.max(1.0)).sqrt(), aligner.dropped(input));
    }
    Ok(())
}
