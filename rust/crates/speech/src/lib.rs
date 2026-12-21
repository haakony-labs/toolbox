//! Speech recognition for the call path, ported from desktop/native/speech.cpp and
//! desktop/app/compute.cjs.
//!
//! Whisper runs in a worker process per model, so a driver crash or a GPU hang never takes the
//! app down and a stuck phrase can be cut off by killing the process. The worker speaks the same
//! framing as speech.cpp, so either side can be swapped while the port is in progress:
//!
//! - stdin: `u32` sample count, then that many little-endian `f32` samples (mono, 16 kHz). A count
//!   of `0xFFFFFFFF` starts a prompt frame instead: `u32` byte length, then UTF-8 glossary text.
//! - stdout: `READY` once the model is loaded, then one `TEXT\t<text>` line per phrase.
//! - `--list` prints one `kind\tid\tname\tbytes` line per GPU (or NPU) and exits.

pub mod client;
pub mod frame;

pub use client::{Error, Worker, WorkerOptions, list_devices};
pub use frame::{Device, DeviceKind, MAX_PROMPT_BYTES, MAX_SAMPLES, PROMPT_MARKER, parse_devices};
