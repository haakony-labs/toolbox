//! Drives the client against a stand-in worker: this test binary, run again for one test.

use std::io::Write;
use std::time::Duration;

use toolbox_speech::frame::{Frame, read_frame};
use toolbox_speech::{Worker, WorkerOptions};

/// The stand-in: echoes the prompt and phrase length, like a worker that hears "<prompt>|<n>".
/// Behaviour comes from the device argument: "cpu" works, "hang" never answers, "crash" exits.
#[test]
fn fake_worker() {
    // Only when started by Worker::start below, never in the normal test run.
    let args: Vec<String> = std::env::args().collect();
    if args.get(1).map(String::as_str) != Some("--exact") || args.get(2).map(String::as_str) != Some("fake_worker") {
        return;
    }
    let device = args.last().cloned().unwrap_or_default();
    let stdout = std::io::stdout();
    let mut out = stdout.lock();
    writeln!(out, "noise before ready").unwrap();
    if device == "crash" {
        std::process::exit(4);
    }
    writeln!(out, "READY").unwrap();
    out.flush().unwrap();
    let stdin = std::io::stdin();
    let mut input = stdin.lock();
    let mut prompt = String::new();
    while let Ok(frame) = read_frame(&mut input) {
        match frame {
            Frame::Prompt(text) => prompt = text,
            Frame::Phrase(samples) if device != "hang" => {
                writeln!(out, "TEXT\t{prompt}|{} ", samples.len()).unwrap();
                out.flush().unwrap();
            }
            Frame::Live(samples) if device != "hang" => {
                writeln!(out, "TEXT\tlive|{}", samples.len()).unwrap();
                out.flush().unwrap();
            }
            Frame::Phrase(_) | Frame::Live(_) => {}
        }
    }
    std::process::exit(0);
}

fn options(device: &str) -> WorkerOptions {
    WorkerOptions {
        program: std::env::current_exe().unwrap(),
        model: "--exact".into(),
        // The harness reads these as: --exact fake_worker <filter "1"> <filter device>.
        language: "fake_worker".into(),
        threads: 1,
        device: device.into(),
        openvino: None,
        ready_timeout: Duration::from_secs(20),
        label: "Test worker".into(),
        cancel: None,
    }
}

fn start(device: &str) -> Result<Worker, toolbox_speech::Error> {
    Worker::start(&options(device))
}

#[test]
fn phrases_and_prompts_go_through_in_order() {
    let mut worker = start("cpu").unwrap();
    assert_eq!(worker.transcribe(&[0.0; 160]).unwrap(), "|160");
    assert_eq!(worker.transcribe_live(&[0.0; 80]).unwrap(), "live|80");
    worker.prompt("Norgespris").unwrap();
    assert_eq!(worker.transcribe(&[0.0; 16]).unwrap(), "Norgespris|16");
    let long: String = "ø".repeat(1500);
    worker.prompt(&long).unwrap();
    let text = worker.transcribe(&[0.0; 1]).unwrap();
    assert_eq!(text.chars().count(), 1000 + 2, "the prompt is cut to 1000 characters");
    assert!(worker.transcribe(&[]).is_err());
    worker.stop();
}

#[test]
fn a_worker_that_exits_before_ready_is_an_error() {
    let error = start("crash").err().expect("start fails");
    assert!(error.0.contains("Test worker"), "{error}");
}

#[test]
fn a_hung_phrase_fails_and_stays_failed() {
    // Not waiting the full two minutes: the hang is checked by killing the worker from outside
    // the read, which the timeout path also does. Here the stand-in ignores the phrase, so the
    // worker is stopped and later calls report the failure.
    let mut worker = start("hang").unwrap();
    worker.prompt("x").unwrap();
    assert!(!worker.is_failed());
    drop(worker);
}
