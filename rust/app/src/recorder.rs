//! Screen recording in Rust. The web views of Linux and macOS have no usable getDisplayMedia, so
//! the Tauri build captures here: frames from xcap (ScreenCaptureKit, DXGI or PipeWire for a
//! whole screen, a timed grab for a window or an X11 screen), sound from the same cpal capture as
//! calls, and FFmpeg encodes them to the WebM a MediaRecorder gives Electron (VP8 and Opus).
//!
//! Frames go to FFmpeg at a steady rate: the newest frame is repeated when nothing changed, and
//! the count follows the clock so the picture stays level with the sound. A paused recording
//! writes neither, so the pause is cut out of both.

use std::ffi::OsStr;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use tauri::{AppHandle, Emitter};
use toolbox_audio::capture::{Capture, Message, Source};
use toolbox_audio::{Aligner, QUANTUM};

use crate::library::{Library, ffmpeg_command};

/// Sound is kept at 48 kHz like the web recorder.
const RATE: u32 = 48_000;
/// The file in the work folder that says which recording it belongs to.
const NAME: &str = "name";

pub struct Options {
    /// `screen:<n>` or `window:<n>`, from `capture::sources`.
    pub source: String,
    /// The part to keep, in the source's pixels: x, y, width, height.
    pub area: Option<[u32; 4]>,
    /// The size of the picture the area was chosen in, where it can differ from the frames'.
    pub size: Option<[u32; 2]>,
    pub fps: u32,
    /// Only macOS can leave the pointer out of a screen recording.
    #[cfg_attr(not(any(target_os = "macos", target_os = "windows")), allow(dead_code))]
    pub cursor: bool,
    pub sound: Vec<Source>,
}

/// A frame as RGBA bytes.
struct Picture {
    width: u32,
    height: u32,
    rgba: Vec<u8>,
}

/// Where frames come from. `next` gives a new frame, or `None` to repeat the last one.
type Frames = Box<dyn FnMut() -> Result<Option<Picture>, String>>;

fn open_frames(options: &Options) -> Result<Frames, String> {
    if options.source.starts_with("window:") {
        let window = crate::capture::window(&options.source)?;
        return Ok(Box::new(move || {
            let image = window.capture_image().map_err(|_| String::new())?;
            Ok(Some(Picture { width: image.width(), height: image.height(), rgba: image.into_raw() }))
        }));
    }
    #[cfg(target_os = "linux")]
    let cast = std::env::var_os("WAYLAND_DISPLAY").is_some();
    #[cfg(not(target_os = "linux"))]
    let cast = false;
    // For a screen cast the desktop asks which screen, whichever is given here.
    let monitor = if cast {
        xcap::Monitor::all().map_err(|e| e.to_string())?.into_iter().next().ok_or("No screen was found.")?
    } else {
        crate::capture::monitor(&options.source)?
    };
    #[cfg(target_os = "linux")]
    {
        // X11: xcap's own recorder grabs as fast as it can into an unbounded queue, so grab per
        // tick instead. Wayland only allows a screen cast, which xcap runs over PipeWire.
        if !cast {
            return Ok(Box::new(move || {
                let image = monitor.capture_image().map_err(|_| String::new())?;
                Ok(Some(Picture { width: image.width(), height: image.height(), rgba: image.into_raw() }))
            }));
        }
        let (recorder, frames) = monitor.video_recorder().map_err(|e| format!("Could not record the screen: {e}"))?;
        recorder.start().map_err(|e| format!("Could not record the screen: {e}"))?;
        Ok(Box::new(move || {
            let _keep = &recorder;
            let mut newest = None;
            loop {
                match frames.try_recv() {
                    Ok(frame) => newest = Some(frame),
                    Err(mpsc::TryRecvError::Empty) => break,
                    Err(mpsc::TryRecvError::Disconnected) => return Err(String::new()),
                }
            }
            Ok(newest.map(|f| Picture { width: f.width, height: f.height, rgba: f.raw }))
        }))
    }
    #[cfg(any(target_os = "macos", target_os = "windows"))]
    {
        let settings = xcap::VideoRecorderOptions::default()
            .fps(options.fps)
            .captures_cursor(options.cursor)
            .excludes_own_windows(true);
        let (recorder, frames) =
            monitor.video_recorder_with_options(settings).map_err(|e| format!("Could not record the screen: {e}"))?;
        recorder.start().map_err(|e| format!("Could not record the screen: {e}"))?;
        Ok(Box::new(move || {
            let _keep = &recorder;
            let mut newest = None;
            loop {
                match frames.try_recv() {
                    Ok(frame) if frame.hdr.is_none() => newest = Some(frame),
                    Ok(_) => {}
                    Err(mpsc::TryRecvError::Empty) => break,
                    Err(mpsc::TryRecvError::Disconnected) => return Err(String::new()),
                }
            }
            Ok(newest.map(|f| Picture { width: f.width, height: f.height, rgba: f.raw }))
        }))
    }
}

/// Copies the kept part of a frame into a buffer of the recording's size. A window that grew or
/// shrank is cut or padded with black, as the size of a video can't change.
fn compose(picture: &Picture, area: [u32; 4], width: u32, height: u32, out: &mut [u8]) {
    let [x, y, ..] = area;
    out.fill(0);
    let columns = picture.width.saturating_sub(x).min(width) as usize;
    if columns == 0 || picture.rgba.len() < (picture.width * picture.height * 4) as usize {
        return;
    }
    for row in 0..height.min(picture.height.saturating_sub(y)) {
        let from = (((y + row) * picture.width + x) * 4) as usize;
        let to = (row * width * 4) as usize;
        out[to..to + columns * 4].copy_from_slice(&picture.rgba[from..from + columns * 4]);
    }
}

/// An area chosen in a picture of `size`, in a frame of another size.
fn in_frame(area: [u32; 4], size: [u32; 2], frame: [u32; 2]) -> [u32; 4] {
    let to = |n: u32, side: usize| (u64::from(n) * u64::from(frame[side]) / u64::from(size[side].max(1))) as u32;
    [to(area[0], 0), to(area[1], 1), to(area[2], 0), to(area[3], 1)]
}

/// Even sizes, as VP8 in 4:2:0 needs.
fn even(n: u32) -> u32 {
    (n & !1).max(2)
}

fn encoder(width: u32, height: u32, fps: u32, output: &Path) -> Result<(Child, ChildStdin), String> {
    let bitrate = (u64::from(width) * u64::from(height) * u64::from(fps) / 14).clamp(1_000_000, 12_000_000);
    let mut child = ffmpeg_command()
        .args(["-hide_banner", "-nostats", "-v", "error", "-f", "rawvideo", "-pix_fmt", "rgba"])
        .args(["-s", &format!("{width}x{height}"), "-framerate", &fps.to_string(), "-i", "-"])
        .args(["-c:v", "libvpx", "-deadline", "realtime", "-cpu-used", "8", "-threads", "4"])
        .args(["-b:v", &bitrate.to_string(), "-pix_fmt", "yuv420p"])
        // Written as it comes, so that little is missing if the computer stops.
        .args(["-flush_packets", "1", "-f", "webm"])
        .arg(output)
        .stdin(Stdio::piped())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|e| match e.kind() {
            std::io::ErrorKind::NotFound => "Install FFmpeg to record the screen.".to_string(),
            _ => format!("Could not start FFmpeg: {e}"),
        })?;
    let stdin = child.stdin.take().ok_or("Could not start FFmpeg.")?;
    Ok((child, stdin))
}

fn finish(child: Child) -> Result<(), String> {
    let out = child.wait_with_output().map_err(|e| e.to_string())?;
    if out.status.success() {
        Ok(())
    } else {
        let text = String::from_utf8_lossy(&out.stderr);
        if text.contains("No space left on device") || text.contains("not enough space") {
            return Err("The disk is full.".into());
        }
        Err(text.trim().chars().take(2000).collect())
    }
}

struct Flags {
    stop: AtomicBool,
    paused: AtomicBool,
    /// Set when the screen or window went away, as a shared screen's track ends in a browser.
    ended: AtomicBool,
}

/// Runs on its own thread: the frame source stays on it (it can't move between threads on
/// every platform).
fn video(options: Options, flags: Arc<Flags>, output: PathBuf, ready: mpsc::SyncSender<Result<(), String>>, on_end: impl Fn()) -> Result<(), String> {
    let fps = options.fps.clamp(1, 60);
    let setup = (|| {
        let mut frames = open_frames(&options)?;
        // A screen cast can take a moment (or a portal dialog) before its first frame.
        let deadline = Instant::now() + Duration::from_secs(if options.source.starts_with("screen:") { 60 } else { 5 });
        let first = loop {
            match frames() {
                Ok(Some(picture)) => break picture,
                Ok(None) if Instant::now() < deadline => thread::sleep(Duration::from_millis(20)),
                Ok(None) => return Err("The screen sent no picture.".to_string()),
                Err(e) if e.is_empty() => return Err("That screen or window is no longer there.".to_string()),
                Err(e) => return Err(e),
            }
        };
        let frame = [first.width, first.height];
        let area = options.area.map_or([0, 0, first.width, first.height], |a| in_frame(a, options.size.unwrap_or(frame), frame));
        let (width, height) = (even(area[2].min(first.width.saturating_sub(area[0]))), even(area[3].min(first.height.saturating_sub(area[1]))));
        let (child, stdin) = encoder(width, height, fps, &output)?;
        Ok((frames, first, area, width, height, child, stdin))
    })();
    let (mut frames, first, area, width, height, child, mut stdin) = match setup {
        Ok(parts) => {
            let _ = ready.send(Ok(()));
            parts
        }
        Err(e) => {
            let _ = ready.send(Err(e.clone()));
            return Err(e);
        }
    };
    let mut buffer = vec![0u8; (width * height * 4) as usize];
    compose(&first, area, width, height, &mut buffer);
    let interval = Duration::from_secs_f64(1.0 / f64::from(fps));
    // Time recorded so far, without pauses, and the frames written for it.
    let mut recorded = Duration::ZERO;
    let mut written: u64 = 0;
    let mut last = Instant::now();
    let mut failure = None;
    while !flags.stop.load(Ordering::SeqCst) {
        let now = Instant::now();
        if !flags.paused.load(Ordering::SeqCst) {
            recorded += now - last;
        }
        last = now;
        match frames() {
            Ok(Some(picture)) => compose(&picture, area, width, height, &mut buffer),
            Ok(None) => {}
            Err(e) => {
                if !e.is_empty() {
                    failure = Some(e);
                }
                flags.ended.store(true, Ordering::SeqCst);
                on_end();
                break;
            }
        }
        let due = (recorded.as_secs_f64() * f64::from(fps)) as u64 + 1;
        while written < due {
            if let Err(e) = stdin.write_all(&buffer) {
                failure = Some(if e.kind() == std::io::ErrorKind::BrokenPipe { "FFmpeg stopped.".into() } else { format!("FFmpeg stopped ({e}).") });
                break;
            }
            written += 1;
        }
        if failure.is_some() {
            flags.ended.store(true, Ordering::SeqCst);
            on_end();
            break;
        }
        thread::sleep(interval.saturating_sub(now.elapsed()));
    }
    drop(stdin);
    let encoded = finish(child);
    match failure {
        // FFmpeg says why it stopped, unless something else stopped it.
        Some(e) => Err(encoded.err().filter(|e| !e.is_empty()).unwrap_or(e)),
        None => encoded,
    }
}

/// Mixes the sound inputs into one 48 kHz track, written as raw 32-bit floats.
fn sound(capture: Capture, messages: Receiver<Message>, inputs: usize, flags: Arc<Flags>, output: PathBuf) -> Result<(), String> {
    let mut file = std::io::BufWriter::new(std::fs::File::create(&output).map_err(|e| e.to_string())?);
    let mut aligner = Aligner::new(inputs, RATE as usize / 2);
    let write = |block: toolbox_audio::Block, file: &mut std::io::BufWriter<std::fs::File>| -> std::io::Result<()> {
        if flags.paused.load(Ordering::SeqCst) {
            return Ok(());
        }
        let mut mix = [0f32; QUANTUM];
        for quantum in block.iter().flatten() {
            for (m, s) in mix.iter_mut().zip(quantum) {
                *m += s;
            }
        }
        for m in mix {
            file.write_all(&m.clamp(-1.0, 1.0).to_le_bytes())?;
        }
        Ok(())
    };
    while !flags.stop.load(Ordering::SeqCst) {
        match messages.recv_timeout(Duration::from_millis(50)) {
            Ok(Message::Samples { input, samples }) => aligner.push(input, &samples),
            Ok(Message::Failed { input, .. }) => aligner.close(input),
            Err(RecvTimeoutError::Timeout) => {}
            Err(RecvTimeoutError::Disconnected) => break,
        }
        while let Some(block) = aligner.take() {
            write(block, &mut file).map_err(|e| e.to_string())?;
        }
    }
    capture.stop();
    while let Ok(message) = messages.try_recv() {
        if let Message::Samples { input, samples } = message {
            aligner.push(input, &samples);
        }
    }
    for block in aligner.drain() {
        write(block, &mut file).map_err(|e| e.to_string())?;
    }
    file.flush().map_err(|e| e.to_string())
}

pub struct Recording {
    flags: Arc<Flags>,
    video: Option<JoinHandle<Result<(), String>>>,
    sound: Option<JoinHandle<Result<(), String>>>,
    work: PathBuf,
    library: Arc<Library>,
}

impl Recording {
    /// Starts recording; returns once the first frame has arrived and FFmpeg is running.
    /// `recordingEnded` is sent to the main window if the screen or window goes away.
    pub fn start(app: AppHandle, library: Arc<Library>, options: Options) -> Result<Self, String> {
        let work = library.work_dir("record")?;
        let cleanup = |e: String| {
            let _ = std::fs::remove_dir_all(&work);
            e
        };
        let flags = Arc::new(Flags { stop: AtomicBool::new(false), paused: AtomicBool::new(false), ended: AtomicBool::new(false) });
        let inputs = options.sound.len();
        let audio = if inputs > 0 {
            let (tx, rx) = mpsc::channel();
            let capture = Capture::start_at(options.sound.clone(), RATE, tx).map_err(|e| cleanup(e.0))?;
            Some((capture, rx))
        } else {
            None
        };
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);
        let video_flags = flags.clone();
        let output = work.join("video.webm");
        let video = thread::Builder::new()
            .name("screen-recorder".into())
            .spawn(move || {
                let ended = move || {
                    let _ = app.emit_to("main", "recordingEnded", ());
                };
                video(options, video_flags, output, ready_tx, ended)
            })
            .map_err(|e| cleanup(e.to_string()))?;
        match ready_rx.recv() {
            Ok(Ok(())) => {}
            Ok(Err(e)) => {
                let _ = video.join();
                return Err(cleanup(e));
            }
            Err(_) => {
                let _ = video.join();
                return Err(cleanup("The screen recorder stopped.".into()));
            }
        }
        let sound = audio.map(|(capture, rx)| {
            let flags = flags.clone();
            let output = work.join("sound.f32");
            thread::spawn(move || sound(capture, rx, inputs, flags, output))
        });
        if let Err(e) = library.begin_recording() {
            flags.stop.store(true, Ordering::SeqCst);
            let _ = video.join();
            if let Some(sound) = sound {
                let _ = sound.join();
            }
            return Err(cleanup(e));
        }
        if let Some(name) = library.recording_name() {
            let _ = std::fs::write(work.join(NAME), name);
        }
        Ok(Self { flags, video: Some(video), sound, work, library })
    }

    pub fn pause(&self, paused: bool) {
        self.flags.paused.store(paused, Ordering::SeqCst);
    }

    /// Stops, puts picture and sound together and gives the library name of the recording, and what
    /// went wrong on the way if it is not all there.
    pub fn stop(mut self) -> Result<(String, Option<String>), String> {
        self.flags.stop.store(true, Ordering::SeqCst);
        let video = self.video.take().map_or(Ok(()), |t| t.join().unwrap_or_else(|_| Err("The screen recorder failed.".into())));
        let sound = self.sound.take().map_or(Ok(()), |t| t.join().unwrap_or_else(|_| Err("The sound recorder failed.".into())));
        let result = put_together(&self.work, video.err(), sound.err())
            .and_then(|(file, problem)| self.library.fill_recording(&file).map(|()| problem));
        let _ = std::fs::remove_dir_all(&self.work);
        let ended = self.library.end_recording();
        let problem = result?;
        Ok((ended?.ok_or("No video was recorded.")?, problem))
    }
}

/// The finished file of a recording in its work folder. When the picture or the sound stopped early
/// (a full disk, FFmpeg gone) what there is of them is kept, and the text says what happened.
fn put_together(work: &Path, video: Option<String>, sound: Option<String>) -> Result<(PathBuf, Option<String>), String> {
    let filled = |file: &Path| std::fs::metadata(file).is_ok_and(|m| m.len() > 0);
    let (picture, sound_file, whole) = (work.join("video.webm"), work.join("sound.f32"), work.join("recording.webm"));
    if !filled(&picture) {
        return Err(video.unwrap_or_else(|| "No video was recorded.".into()));
    }
    let rate = RATE.to_string();
    let mut args: Vec<&OsStr> = ["-nostdin", "-v", "error", "-i"].map(OsStr::new).to_vec();
    args.push(picture.as_os_str());
    let with_sound = filled(&sound_file);
    if with_sound {
        args.extend(["-f", "f32le", "-ar", &rate, "-ac", "1", "-i"].map(OsStr::new));
        args.push(sound_file.as_os_str());
        args.extend(["-map", "0:v", "-map", "1:a", "-c:a", "libopus", "-b:a", "128k"].map(OsStr::new));
    }
    args.extend(["-c:v", "copy"].map(OsStr::new));
    args.push(whole.as_os_str());
    let mut problem = video.map(|e| format!("The recording stopped early: {e}"));
    // A picture FFmpeg finished itself needs nothing more; one that was cut off gets its length.
    let finished = if with_sound || problem.is_some() {
        match crate::library::ffmpeg(&args) {
            Ok(_) => whole,
            Err(e) => {
                if with_sound {
                    problem.get_or_insert_with(|| format!("The sound could not be added: {e}"));
                }
                picture
            }
        }
    } else {
        picture
    };
    Ok((finished, problem.or_else(|| sound.map(|e| format!("The sound stopped early: {e}")))))
}

/// Finishes recordings that were cut off when Toolbox or the computer stopped. True if there was one.
pub fn recover(library: &Library) -> bool {
    let mut found = false;
    for work in library.left_work("record") {
        let name = std::fs::read_to_string(work.join(NAME)).unwrap_or_default();
        let result = put_together(&work, Some("Toolbox stopped.".into()), None).and_then(|(file, _)| library.put_recording(&name, &file));
        match result {
            Ok(()) => {
                crate::applog::write(&format!("recovered {name}"));
                found = true;
            }
            Err(e) => {
                crate::applog::write(&format!("nothing to recover from a recording: {e}"));
                library.drop_empty(&name);
            }
        }
        let _ = std::fs::remove_dir_all(&work);
    }
    found
}

impl Drop for Recording {
    fn drop(&mut self) {
        self.flags.stop.store(true, Ordering::SeqCst);
        if let Some(video) = self.video.take() {
            let _ = video.join();
        }
        if let Some(sound) = self.sound.take() {
            let _ = sound.join();
        }
        if self.work.exists() {
            let _ = std::fs::remove_dir_all(&self.work);
            let _ = self.library.end_recording();
        }
    }
}

/// The recording in progress, if any.
pub type Slot = Mutex<Option<Recording>>;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn compose_cuts_and_pads() {
        // A 4x2 frame, keep 2x2 from (1,0); then the frame shrinks to 2x1.
        let rgba: Vec<u8> = (0..32).collect();
        let picture = Picture { width: 4, height: 2, rgba };
        let mut out = vec![9u8; 16];
        compose(&picture, [1, 0, 2, 2], 2, 2, &mut out);
        assert_eq!(&out[..8], &[4, 5, 6, 7, 8, 9, 10, 11]);
        assert_eq!(&out[8..], &[20, 21, 22, 23, 24, 25, 26, 27]);
        let small = Picture { width: 2, height: 1, rgba: (0..8).collect() };
        compose(&small, [1, 0, 2, 2], 2, 2, &mut out);
        assert_eq!(&out[..8], &[4, 5, 6, 7, 0, 0, 0, 0]);
        assert!(out[8..].iter().all(|&b| b == 0));
    }

    #[test]
    fn an_area_follows_the_frame_size() {
        assert_eq!(in_frame([100, 50, 640, 480], [1920, 1080], [1920, 1080]), [100, 50, 640, 480]);
        assert_eq!(in_frame([100, 50, 640, 480], [1920, 1080], [3840, 2160]), [200, 100, 1280, 960]);
    }

    #[test]
    fn a_recording_that_was_cut_off_is_kept() {
        let root = std::env::temp_dir().join(format!("toolbox-record-{}", std::process::id()));
        let library = Library::new(root.clone(), serde_json::json!({}));
        let work = library.work_dir("record").unwrap();
        // Nothing recorded yet: the reason it stopped is all there is to tell.
        assert_eq!(put_together(&work, Some("The disk is full.".into()), None), Err("The disk is full.".into()));
        std::fs::write(work.join("video.webm"), b"half a video").unwrap();
        // FFmpeg can't read this one (or isn't there): what was written is kept as it is.
        let (file, problem) = put_together(&work, Some("The disk is full.".into()), None).unwrap();
        assert_eq!(problem.as_deref(), Some("The recording stopped early: The disk is full."));
        library.begin_recording().unwrap();
        library.fill_recording(&file).unwrap();
        let name = library.end_recording().unwrap().unwrap();
        assert_eq!(std::fs::read(library.resolve(&name).unwrap()).unwrap(), b"half a video");
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn sizes_are_even() {
        assert_eq!(even(1081), 1080);
        assert_eq!(even(1), 2);
    }
}
