//! Live capture of the agent and caller inputs with cpal.
//!
//! Each source becomes one cpal input stream. Its callback downmixes to mono, converts to 16 kHz
//! and sends the samples on a channel; an [`Aligner`](crate::Aligner) on the receiving side puts
//! the inputs back on one clock. The streams live on a thread of their own because a cpal stream
//! cannot move between threads on every platform.
//!
//! Loopback (what the PC plays, the caller's side of a softphone call):
//! - Windows: an output device opened as an input (WASAPI loopback).
//! - macOS 14.6 or later: the same, through a CoreAudio process tap.
//! - Linux: the sink itself on PipeWire, or its `.monitor` source on PulseAudio.

use std::sync::mpsc::{self, Receiver, Sender, SyncSender};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{Data, Device, Host, SampleFormat, StreamConfig};

use crate::resample::{Resampler, downmix};

/// The rate everything after capture runs at.
pub const RATE: u32 = 16_000;
const OPEN_TIMEOUT: Duration = Duration::from_secs(5);

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Source {
    /// A microphone or other input, by name; `None` is the system default.
    Microphone(Option<String>),
    /// What an output device plays, by name; `None` is the system default output.
    Loopback(Option<String>),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DeviceInfo {
    pub name: String,
    pub id: String,
    pub output: bool,
    pub default: bool,
}

#[derive(Debug)]
pub enum Message {
    Samples { input: usize, samples: Vec<f32> },
    /// The stream failed or its device went away; nothing more comes from this input.
    Failed { input: usize, error: String },
}

#[derive(Debug)]
pub struct Error(pub String);

/// Whether a stream error ends the stream. The others are reported while it keeps running.
fn fatal(kind: cpal::ErrorKind) -> bool {
    !matches!(kind, cpal::ErrorKind::Xrun | cpal::ErrorKind::DeviceChanged | cpal::ErrorKind::RealtimeDenied)
}

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for Error {}

fn error(context: &str, cause: impl std::fmt::Display) -> Error {
    Error(format!("{context}: {cause}"))
}

/// What a person can do about a device that is there but can't be opened.
fn unusable(source: &Source, cause: impl std::fmt::Display) -> Error {
    Error(match source {
        Source::Microphone(_) => format!("The microphone can't be used. Check that it is connected and that Toolbox may use it, or choose another in Settings under Speech. ({cause})"),
        Source::Loopback(_) => format!("The computer sound can't be used. Check that sound plays on this PC, or choose another output in Settings under Speech. ({cause})"),
    })
}

/// The host to capture through: PipeWire, then PulseAudio, when built in; else the default.
pub fn host() -> Host {
    #[cfg(all(target_os = "linux", feature = "pipewire"))]
    if let Ok(host) = cpal::host_from_id(cpal::HostId::PipeWire) {
        return host;
    }
    #[cfg(all(target_os = "linux", feature = "pulseaudio"))]
    if let Ok(host) = cpal::host_from_id(cpal::HostId::PulseAudio) {
        return host;
    }
    cpal::default_host()
}

fn name(device: &Device) -> String {
    device.to_string()
}

/// The backend's own id for a device, such as a PulseAudio source name.
fn id(device: &Device) -> String {
    device.id().map(|id| id.id().to_string()).unwrap_or_default()
}

/// A device by the name shown in the pickers or by its backend id.
fn matches(device: &Device, wanted: &str) -> bool {
    name(device) == wanted || id(device) == wanted
}

/// Inputs and outputs, for the device pickers.
pub fn devices(host: &Host) -> Result<Vec<DeviceInfo>, Error> {
    let default_in = host.default_input_device().map(|d| name(&d));
    let default_out = host.default_output_device().map(|d| name(&d));
    let mut found = Vec::new();
    for device in host.input_devices().map_err(|e| error("listing inputs", e))? {
        let name = name(&device);
        found.push(DeviceInfo { default: Some(&name) == default_in.as_ref(), id: id(&device), name, output: false });
    }
    for device in host.output_devices().map_err(|e| error("listing outputs", e))? {
        let name = name(&device);
        found.push(DeviceInfo { default: Some(&name) == default_out.as_ref(), id: id(&device), name, output: true });
    }
    Ok(found)
}

/// Finds the device for a source and the stream config to open it with.
fn open(host: &Host, source: &Source) -> Result<(Device, StreamConfig, SampleFormat), Error> {
    let find = |devices: Result<_, cpal::Error>, wanted: &str| -> Result<Option<Device>, Error> {
        let mut devices: Box<dyn Iterator<Item = Device>> = devices.map_err(|e| error("listing devices", e))?;
        Ok(devices.find(|d| matches(d, wanted)))
    };
    let (device, loopback) = match source {
        Source::Microphone(None) => (host.default_input_device(), false),
        Source::Microphone(Some(wanted)) => {
            (find(host.input_devices().map(|d| Box::new(d) as Box<dyn Iterator<Item = Device>>), wanted)?, false)
        }
        Source::Loopback(None) => (host.default_output_device(), true),
        Source::Loopback(Some(wanted)) => {
            (find(host.output_devices().map(|d| Box::new(d) as Box<dyn Iterator<Item = Device>>), wanted)?, true)
        }
    };
    let device = device.ok_or_else(|| match source {
        Source::Microphone(Some(wanted)) | Source::Loopback(Some(wanted)) => {
            Error(format!("{wanted} is not connected. Connect it, or choose another in Settings under Speech."))
        }
        Source::Microphone(None) => Error("No microphone found. Connect one, or turn off Microphone.".into()),
        Source::Loopback(None) => Error("No computer sound found. Connect speakers or a headset, or turn off Computer sound.".into()),
    })?;
    if loopback && !device.supports_input() {
        // PulseAudio lists a sink's monitor as a separate input.
        let monitor = format!("Monitor of {}", name(&device));
        let inputs = host.input_devices().map_err(|e| error("listing inputs", e))?;
        if let Some(monitor) = inputs.into_iter().find(|d| {
            let n = name(d);
            n == monitor || id(d) == format!("{}.monitor", id(&device))
        }) {
            let config = monitor.default_input_config().map_err(|e| unusable(source, e))?;
            return Ok((monitor, small_buffers(&config), config.sample_format()));
        }
    }
    let config = if loopback {
        device.default_output_config()
    } else {
        device.default_input_config()
    }
    .map_err(|e| unusable(source, e))?;
    Ok((device, small_buffers(&config), config.sample_format()))
}

/// Asks for about 20 ms per callback where the device says what it allows. Some backends hand
/// over a third of a second at a time by default, which makes the inputs arrive in lumps.
fn small_buffers(config: &cpal::SupportedStreamConfig) -> StreamConfig {
    let mut stream = config.config();
    if let cpal::SupportedBufferSize::Range { min, max } = *config.buffer_size() {
        let wanted = (stream.sample_rate / 50).clamp(min, max);
        stream.buffer_size = cpal::BufferSize::Fixed(wanted);
    }
    stream
}

fn to_f32(data: &Data, out: &mut Vec<f32>) -> bool {
    fn convert<T: cpal::SizedSample>(data: &Data, out: &mut Vec<f32>) -> bool
    where
        f32: cpal::FromSample<T>,
    {
        match data.as_slice::<T>() {
            Some(samples) => {
                out.extend(samples.iter().map(|&s| s.to_sample::<f32>()));
                true
            }
            None => false,
        }
    }
    match data.sample_format() {
        SampleFormat::F32 => convert::<f32>(data, out),
        SampleFormat::F64 => convert::<f64>(data, out),
        SampleFormat::I8 => convert::<i8>(data, out),
        SampleFormat::I16 => convert::<i16>(data, out),
        SampleFormat::I24 => convert::<cpal::I24>(data, out),
        SampleFormat::I32 => convert::<i32>(data, out),
        SampleFormat::U8 => convert::<u8>(data, out),
        SampleFormat::U16 => convert::<u16>(data, out),
        SampleFormat::U32 => convert::<u32>(data, out),
        _ => false,
    }
}

/// Running capture. Dropping it stops every stream.
pub struct Capture {
    stop: Option<Sender<()>>,
    thread: Option<JoinHandle<()>>,
    /// The rate each input was opened at, before conversion to [`RATE`] (or the rate asked for).
    pub rates: Vec<u32>,
}

impl Capture {
    /// Opens every source and starts sending [`Message`]s. Fails, with nothing left running, if any
    /// source cannot be opened.
    pub fn start(sources: Vec<Source>, sink: Sender<Message>) -> Result<Self, Error> {
        Self::start_at(sources, RATE, sink)
    }

    /// As [`start`](Self::start), converting to `rate` instead of [`RATE`] (screen recordings
    /// keep 48 kHz).
    pub fn start_at(sources: Vec<Source>, rate: u32, sink: Sender<Message>) -> Result<Self, Error> {
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);
        let (stop_tx, stop_rx) = mpsc::channel();
        let thread = thread::Builder::new()
            .name("audio-capture".into())
            .spawn(move || run(sources, rate, sink, ready_tx, stop_rx))
            .map_err(|e| error("starting capture thread", e))?;
        match ready_rx.recv() {
            Ok(Ok(rates)) => Ok(Self { stop: Some(stop_tx), thread: Some(thread), rates }),
            Ok(Err(e)) => {
                let _ = thread.join();
                Err(e)
            }
            Err(_) => {
                let _ = thread.join();
                Err(Error("capture thread ended while opening devices".into()))
            }
        }
    }

    pub fn stop(mut self) {
        self.shutdown();
    }

    fn shutdown(&mut self) {
        self.stop.take();
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

impl Drop for Capture {
    fn drop(&mut self) {
        self.shutdown();
    }
}

/// Builds an input stream, falling back to the backend's own buffer size if the small one is
/// refused. The callbacks are shared so the fallback can reuse them.
fn build<D, E>(device: &Device, config: StreamConfig, format: SampleFormat, data: D, error: E) -> Result<cpal::Stream, cpal::Error>
where
    D: FnMut(&Data, &cpal::InputCallbackInfo) + Send + 'static,
    E: FnMut(cpal::Error) + Send + 'static,
{
    use std::sync::{Arc, Mutex};
    if config.buffer_size == cpal::BufferSize::Default {
        return device.build_input_stream_raw(config, format, data, error, Some(OPEN_TIMEOUT));
    }
    let data = Arc::new(Mutex::new(data));
    let error = Arc::new(Mutex::new(error));
    let attempt = |config: StreamConfig| {
        let data = Arc::clone(&data);
        let error = Arc::clone(&error);
        device.build_input_stream_raw(
            config,
            format,
            move |d: &Data, info: &cpal::InputCallbackInfo| {
                if let Ok(mut f) = data.lock() {
                    f(d, info)
                }
            },
            move |e| {
                if let Ok(mut f) = error.lock() {
                    f(e)
                }
            },
            Some(OPEN_TIMEOUT),
        )
    };
    attempt(config).or_else(|_| attempt(StreamConfig { buffer_size: cpal::BufferSize::Default, ..config }))
}

fn run(sources: Vec<Source>, target: u32, sink: Sender<Message>, ready: SyncSender<Result<Vec<u32>, Error>>, stop: Receiver<()>) {
    let host = host();
    let mut streams = Vec::new();
    let mut rates = Vec::new();
    for (input, source) in sources.iter().enumerate() {
        let opened = open(&host, source).and_then(|(device, config, format)| {
            let rate = config.sample_rate;
            let channels = usize::from(config.channels);
            let mut resampler = Resampler::new(rate, target);
            let mut raw = Vec::new();
            let mut mono = Vec::new();
            let data_sink = sink.clone();
            let error_sink = sink.clone();
            let callback = move |data: &Data, _: &cpal::InputCallbackInfo| {
                raw.clear();
                mono.clear();
                if !to_f32(data, &mut raw) {
                    return;
                }
                downmix(&raw, channels, &mut mono);
                let mut samples = Vec::with_capacity(mono.len() * target as usize / rate as usize + 2);
                resampler.process(&mono, &mut samples);
                if !samples.is_empty() {
                    let _ = data_sink.send(Message::Samples { input, samples });
                }
            };
            let on_error = move |e: cpal::Error| {
                // A glitch (WASAPI marks the first buffer as a discontinuity), a followed
                // default-device change or a refused realtime priority: the stream goes on.
                if !fatal(e.kind()) {
                    return;
                }
                let _ = error_sink.send(Message::Failed { input, error: e.to_string() });
            };
            let stream = build(&device, config, format, callback, on_error)
                .map_err(|e| unusable(source, e))?;
            stream.play().map_err(|e| unusable(source, e))?;
            Ok((stream, rate))
        });
        match opened {
            Ok((stream, rate)) => {
                streams.push(stream);
                rates.push(rate);
            }
            Err(e) => {
                let _ = ready.send(Err(e));
                return;
            }
        }
    }
    let _ = ready.send(Ok(rates));
    // Wait until the Capture is stopped or dropped; the streams stop when dropped here.
    let _ = stop.recv();
    drop(streams);
}
