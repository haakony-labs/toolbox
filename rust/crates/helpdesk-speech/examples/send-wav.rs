//! Sends a WAV file to a real HelpDesk as a phone call would, at the pace it was spoken, and prints
//! the text with how long each finished phrase took. Use a made-up call, never a customer's.
//!
//! cargo run -p helpdesk-speech --example send-wav -- <wss://host/ws/toolbox> <server|elevenlabs> <file.wav> [language]
//!
//! HELPDESK_TOKEN holds the ToolBox key and HELPDESK_AUDIO_KEY the audio key from `welcome`.
//! Stereo files are sent as the agent (left) and the caller (right), mono ones as the caller.

use std::time::{Duration, Instant};

use base64::Engine as _;
use helpdesk_speech::{Client, Config, Engine, Side, speech_url};
use toolbox_audio::{PhraseChunker, QUANTUM, Resampler};

const RATE: usize = 16_000;

/// The channels of a 16-bit PCM WAV at 16 kHz.
fn channels(path: &str) -> Vec<Vec<f32>> {
    let bytes = std::fs::read(path).expect("the file opens");
    let chunk = |id: &[u8]| {
        let mut at = 12;
        while at + 8 <= bytes.len() {
            let size = u32::from_le_bytes(bytes[at + 4..at + 8].try_into().unwrap()) as usize;
            if &bytes[at..at + 4] == id {
                return at + 8..(at + 8 + size).min(bytes.len());
            }
            at += 8 + size + (size & 1);
        }
        panic!("not a WAV file");
    };
    let format = &bytes[chunk(b"fmt ")];
    let count = u16::from_le_bytes([format[2], format[3]]) as usize;
    let rate = u32::from_le_bytes(format[4..8].try_into().unwrap());
    assert_eq!(u16::from_le_bytes([format[14], format[15]]), 16, "only 16-bit PCM");
    let samples: Vec<f32> = bytes[chunk(b"data")].chunks_exact(2).map(|b| f32::from(i16::from_le_bytes([b[0], b[1]])) / 32768.0).collect();
    (0..count)
        .map(|channel| {
            let one: Vec<f32> = samples.iter().skip(channel).step_by(count).copied().collect();
            let mut out = Vec::new();
            Resampler::new(rate, RATE as u32).process(&one, &mut out);
            out
        })
        .collect()
}

#[tokio::main]
async fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let [url, engine, file, rest @ ..] = &args[..] else { panic!("usage: send-wav <wss://host/ws/toolbox> <server|elevenlabs> <file.wav> [language]") };
    let variable = |name: &str| std::env::var(name).unwrap_or_else(|_| panic!("set {name}"));
    let config = Config {
        url: speech_url(url).expect("an address audio may go to"),
        key: base64::engine::general_purpose::STANDARD.decode(variable("HELPDESK_AUDIO_KEY")).expect("base64").try_into().expect("32 bytes"),
        token: variable("HELPDESK_TOKEN"),
        client: "toolbox/send-wav".into(),
        engine: Engine::parse(engine).expect("server or elevenlabs"),
        lang: rest.first().cloned().unwrap_or_else(|| "no".into()),
        answer_within: helpdesk_speech::ANSWER_WITHIN,
    };
    let sound = channels(file);
    let sides: &[Side] = if sound.len() > 1 { &[Side::Agent, Side::Caller] } else { &[Side::Caller] };
    let client = Client::connect(&config).await.unwrap_or_else(|e| panic!("{e}"));
    println!("connected: {} · {}", client.ready.engine.label(), client.ready.model);
    let mut chunker = PhraseChunker::new(sides.len(), RATE, true);
    let start = Instant::now();
    let (mut tasks, mut position) = (Vec::new(), 0);
    let total = sound[0].len();
    while position + QUANTUM <= total {
        let inputs: Vec<Option<&[f32]>> = sound.iter().take(sides.len()).map(|c| Some(&c[position..position + QUANTUM])).collect();
        let phrase = chunker.process(&inputs, QUANTUM).or_else(|| if position + 2 * QUANTUM > total { chunker.finish() } else { None });
        position += QUANTUM;
        let Some(phrase) = phrase else { continue };
        tokio::time::sleep_until((start + Duration::from_secs_f64(position as f64 / RATE as f64)).into()).await;
        for (side, samples) in sides.iter().copied().zip(phrase.samples) {
            // As the screens do: a side that is silent or too short isn't sent.
            if samples.len() < 4000 || samples.iter().all(|v| v.abs() <= 0.01) {
                continue;
            }
            let (client, number, end) = (client.clone(), (phrase.start / QUANTUM as u64) as u32, !phrase.draft);
            tasks.push(tokio::spawn(async move {
                let asked = Instant::now();
                let text = client.transcribe(side, number, samples, end).await;
                let took = asked.elapsed().as_millis();
                match text {
                    Ok(text) if end => println!("{side:?} {number} ({took} ms): {text}"),
                    Ok(text) if !text.is_empty() => println!("  {side:?} {number} draft ({took} ms): {text}"),
                    Ok(_) => {}
                    Err(error) => println!("{side:?} {number} FAILED ({took} ms): {error}"),
                }
            }));
        }
    }
    for task in tasks {
        let _ = task.await;
    }
}
