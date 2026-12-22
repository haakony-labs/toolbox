//! HelpDesk's `/ws/speech` for the call test: opens the sealed audio and runs each finished phrase
//! through a local Whisper worker, so the test proves the sound arrives whole.
//!
//! cargo run -p helpdesk-speech --example fake-speech -- <port> <worker> <model> <log>
//!
//! Prints its public key (base64) first, then logs one JSON line per connection, phrase and
//! answer.

use std::collections::HashMap;
use std::io::Write;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use base64::Engine as _;
use futures_util::{SinkExt, StreamExt};
use helpdesk_speech::Side;
use helpdesk_speech::proto::{Frame, FromServer, Opening, ToServer, key_pair};
use tokio_tungstenite::tungstenite::Message;
use toolbox_speech::{Worker, WorkerOptions};

#[tokio::main]
async fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let [port, program, model, log] = &args[..] else { panic!("usage: fake-speech <port> <worker> <model> <log>") };
    let options = WorkerOptions {
        program: program.into(),
        model: model.into(),
        language: "no".into(),
        // Half the cores, like the app: with all of them it starves the app on a small machine, and
        // both crawl.
        threads: std::thread::available_parallelism().map_or(2, |n| n.get().div_ceil(2)),
        device: "cpu".into(),
        openvino: None,
        ready_timeout: Duration::from_secs(120),
        label: "Whisper".into(),
        cancel: None,
    };
    let worker = Arc::new(Mutex::new(Worker::start(&options).expect("the worker starts")));
    let log = Arc::new(Mutex::new(std::fs::File::create(log).expect("the log opens")));
    let write = move |value: serde_json::Value| writeln!(log.lock().unwrap(), "{value}").expect("the log is written");
    let (private, public) = key_pair().expect("a key pair");
    let listener = tokio::net::TcpListener::bind(format!("127.0.0.1:{port}")).await.expect("the port is free");
    println!("{}", base64::engine::general_purpose::STANDARD.encode(public));
    while let Ok((stream, _)) = listener.accept().await {
        let (private, worker, write) = (private.clone(), worker.clone(), write.clone());
        tokio::spawn(async move {
            let Ok(mut socket) = tokio_tungstenite::accept_async(stream).await else { return };
            let Some(Ok(Message::Binary(first))) = socket.next().await else { return };
            let (mut sealed, answer) = Opening::server(&private, &first).expect("a handshake for this key");
            socket.send(Message::binary(answer)).await.expect("sent");
            let mut heard: HashMap<Side, (u32, Vec<f32>)> = HashMap::new();
            while let Some(Ok(message)) = socket.next().await {
                let Message::Binary(bytes) = message else { continue };
                let reply = match sealed.open(&bytes).expect("a sealed frame") {
                    Frame::Json(text) => {
                        let ToServer::Hello { token, engine, lang, client } = serde_json::from_str(&text).expect("hello");
                        write(serde_json::json!({ "type": "hello", "token": token, "engine": engine, "lang": lang, "client": client }));
                        FromServer::Ready { engine, model: "tiny".into() }
                    }
                    Frame::Audio(audio) => {
                        let (side, phrase) = (audio.side, audio.phrase);
                        let buffer = heard.entry(side).or_default();
                        if buffer.0 != phrase {
                            *buffer = (phrase, Vec::new());
                        }
                        buffer.1.extend(audio.pcm.chunks_exact(2).map(|b| f32::from(i16::from_le_bytes([b[0], b[1]])) / 32768.0));
                        if audio.draft {
                            FromServer::Draft { side, phrase, text: "utkast".into() }
                        } else if audio.end {
                            let samples = std::mem::take(&mut buffer.1);
                            write(serde_json::json!({ "type": "phrase", "side": side, "phrase": phrase, "samples": samples.len() }));
                            let (worker, started) = (worker.clone(), Instant::now());
                            let text = tokio::task::spawn_blocking(move || worker.lock().unwrap().transcribe(&samples)).await.expect("ran");
                            write(serde_json::json!({ "type": "answered", "side": side, "phrase": phrase, "ms": started.elapsed().as_millis() as u64 }));
                            FromServer::Final { side, phrase, text: text.unwrap_or_default() }
                        } else {
                            continue;
                        }
                    }
                };
                let message = sealed.seal(&Frame::json(&reply)).expect("sealed");
                if socket.send(Message::binary(message)).await.is_err() {
                    break;
                }
            }
            write(serde_json::json!({ "type": "closed" }));
        });
    }
}
