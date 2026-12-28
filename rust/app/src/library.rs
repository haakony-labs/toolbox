//! Saved screenshots, recordings and transcripts: a port of `library()` in media.cjs. Every file
//! name the screens send comes back through `resolve`, so they can never name an arbitrary path.

use std::fs::{self, File, OpenOptions};
use std::io::{Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use serde_json::{Value, json};

const KINDS: [&str; 3] = ["Screenshot", "Recording", "Transcript"];

/// `yyyy-MM-dd HH.mm.ss.mmm` in local time, as `stamp()` in core.cjs.
pub fn stamp() -> String {
    chrono::Local::now().format("%Y-%m-%d %H.%M.%S%.3f").to_string()
}

fn valid_name(name: &str) -> bool {
    let Some((kind, rest)) = name.split_once(' ') else { return false };
    let Some((body, ext)) = rest.rsplit_once('.') else { return false };
    KINDS.contains(&kind)
        && !body.is_empty()
        && body.chars().all(|c| c.is_ascii_digit() || matches!(c, ' ' | '.' | '-'))
        && ["png", "txt", "webm", "gif", "mp4", "weba", "wav"].contains(&ext)
}

fn private_file(path: &Path, create_new: bool) -> std::io::Result<File> {
    let mut options = OpenOptions::new();
    options.write(true);
    if create_new { options.create_new(true) } else { options.append(true) };
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    options.open(path)
}

/// Writes a whole file readable only by the user, replacing one that is there (Save as).
pub fn write_private(path: &Path, bytes: &[u8]) -> Result<(), String> {
    let mut options = OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    let mut file = options.open(path).map_err(|e| format!("Could not save {}: {e}", path.display()))?;
    file.write_all(bytes).map_err(|e| format!("Could not save {}: {e}", path.display()))
}

/// Replaces a file of ours as a whole: written beside it first, so a full disk leaves the old one.
fn replace(dest: &Path, bytes: &[u8]) -> Result<(), String> {
    let name = dest.file_name().unwrap_or_default().to_string_lossy();
    let error = |e: std::io::Error| format!("Could not save {name}: {e}");
    let temporary = dest.with_file_name(format!("{name}.tmp"));
    if let Some(dir) = dest.parent() {
        private_dir(dir).map_err(|e| format!("Could not create {}: {e}", dir.display()))?;
    }
    // One left by a save that failed.
    let _ = fs::remove_file(&temporary);
    let written = private_file(&temporary, true).and_then(|mut f| f.write_all(bytes)).and_then(|_| fs::rename(&temporary, dest));
    if written.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    written.map_err(error)
}

/// FFmpeg shipped next to the app if there is one, else the one on the PATH. No console window
/// on Windows.
pub fn ffmpeg_command() -> std::process::Command {
    let name = if cfg!(windows) { "ffmpeg.exe" } else { "ffmpeg" };
    let bundled = std::env::current_exe().ok().and_then(|exe| exe.parent().map(|dir| dir.join(name))).filter(|p| p.is_file());
    #[cfg_attr(not(windows), allow(unused_mut))]
    let mut command = std::process::Command::new(bundled.as_deref().unwrap_or(Path::new("ffmpeg")));
    #[cfg(windows)]
    std::os::windows::process::CommandExt::creation_flags(&mut command, 0x0800_0000);
    command
}

/// Whether FFmpeg runs, for `tools`.
pub fn has_ffmpeg() -> bool {
    ffmpeg_command()
        .arg("-version")
        .stdin(std::process::Stdio::null())
        .stdout(std::process::Stdio::null())
        .stderr(std::process::Stdio::null())
        .status()
        .is_ok_and(|s| s.success())
}

pub fn ffmpeg(args: &[&std::ffi::OsStr]) -> Result<String, String> {
    let mut command = ffmpeg_command();
    command.args(args).stdin(std::process::Stdio::null());
    match command.output() {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Err("Install FFmpeg to export GIF or MP4.".into()),
        Err(e) => Err(e.to_string()),
        Ok(out) if !out.status.success() => Err(String::from_utf8_lossy(&out.stderr).trim().chars().take(2000).collect()),
        Ok(out) => Ok(String::from_utf8_lossy(&out.stdout).into_owned()),
    }
}

/// Whether nothing in a folder has changed for a minute.
fn quiet(dir: &Path) -> bool {
    let changed = |path: &Path| fs::metadata(path).and_then(|m| m.modified()).ok();
    let files = fs::read_dir(dir).into_iter().flatten().flatten().filter_map(|e| changed(&e.path()));
    files.chain(changed(dir)).all(|time| time.elapsed().is_ok_and(|t| t.as_secs() >= 60))
}

fn private_dir(path: &Path) -> std::io::Result<()> {
    let mut builder = fs::DirBuilder::new();
    builder.recursive(true);
    #[cfg(unix)]
    std::os::unix::fs::DirBuilderExt::mode(&mut builder, 0o700);
    builder.create(path)
}

/// A call recording: 16 kHz, 16-bit PCM, agent on the left and caller on the right.
struct Wave {
    file: File,
    frames: u32,
    /// What the header says so far. Kept up while the call goes on, so a recording that never got
    /// its proper end (a crash, no power) still plays.
    told: u32,
}

/// Frames between two updates of the header: five seconds.
const HEADER_EVERY: u32 = 80_000;

impl Wave {
    fn create(path: &Path) -> std::io::Result<Self> {
        let mut file = private_file(path, true)?;
        let mut header = Vec::with_capacity(44);
        header.extend_from_slice(b"RIFF\0\0\0\0WAVEfmt ");
        header.extend_from_slice(&16u32.to_le_bytes());
        header.extend_from_slice(&1u16.to_le_bytes());
        header.extend_from_slice(&2u16.to_le_bytes());
        header.extend_from_slice(&16_000u32.to_le_bytes());
        header.extend_from_slice(&64_000u32.to_le_bytes());
        header.extend_from_slice(&4u16.to_le_bytes());
        header.extend_from_slice(&16u16.to_le_bytes());
        header.extend_from_slice(b"data\0\0\0\0");
        file.write_all(&header)?;
        Ok(Self { file, frames: 0, told: 0 })
    }

    fn append(&mut self, left: &[f32], right: &[f32]) -> std::io::Result<()> {
        let pcm = |v: f32| ((v.clamp(-1.0, 1.0) * 32767.0).round() as i16).to_le_bytes();
        let mut bytes = Vec::with_capacity(left.len().max(right.len()) * 4);
        for i in 0..left.len().max(right.len()) {
            bytes.extend_from_slice(&pcm(left.get(i).copied().unwrap_or(0.0)));
            bytes.extend_from_slice(&pcm(right.get(i).copied().unwrap_or(0.0)));
        }
        self.file.write_all(&bytes)?;
        self.frames += (bytes.len() / 4) as u32;
        if self.frames - self.told >= HEADER_EVERY {
            self.header()?;
        }
        Ok(())
    }

    /// Writes how long the recording is so far, and goes back to the end of it.
    fn header(&mut self) -> std::io::Result<()> {
        let data = self.frames * 4;
        self.file.seek(SeekFrom::Start(4))?;
        self.file.write_all(&(data + 36).to_le_bytes())?;
        self.file.seek(SeekFrom::Start(40))?;
        self.file.write_all(&data.to_le_bytes())?;
        self.file.seek(SeekFrom::End(0))?;
        self.told = self.frames;
        Ok(())
    }

    fn finish(mut self) -> std::io::Result<()> {
        self.header()?;
        self.file.flush()
    }
}

#[derive(Default)]
struct Live {
    transcript: Option<String>,
    audio: Option<String>,
    wave: Option<Wave>,
    recording: Option<(String, File)>,
}

pub struct Library {
    root: PathBuf,
    paths: Value,
    live: Mutex<Live>,
}

impl Library {
    pub fn new(root: PathBuf, paths: Value) -> Self {
        Self { root, paths, live: Mutex::new(Live::default()) }
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn directory(&self, kind: &str) -> PathBuf {
        match self.paths.get(kind).and_then(Value::as_str).filter(|p| !p.is_empty() && KINDS.contains(&kind)) {
            Some(path) => PathBuf::from(path),
            None => self.root.clone(),
        }
    }

    pub fn resolve(&self, name: &str) -> Result<PathBuf, String> {
        if !valid_name(name) {
            return Err("Invalid library item.".into());
        }
        let file = self.directory(name.split(' ').next().unwrap_or_default()).join(name);
        if let Ok(meta) = fs::symlink_metadata(&file)
            && !meta.is_file()
        {
            return Err("Expected a regular file.".into());
        }
        Ok(file)
    }

    fn save(&self, kind: &str, ext: &str, bytes: &[u8]) -> Result<String, String> {
        let dir = self.directory(kind);
        private_dir(&dir).map_err(|e| format!("Could not create {}: {e}", dir.display()))?;
        let name = format!("{kind} {}.{ext}", stamp());
        let mut file = private_file(&self.resolve(&name)?, true).map_err(|e| format!("Could not save {name}: {e}"))?;
        file.write_all(bytes).map_err(|e| format!("Could not save {name}: {e}"))?;
        Ok(name)
    }

    pub fn active(&self, name: &str) -> bool {
        let live = self.live.lock().unwrap();
        live.transcript.as_deref() == Some(name)
            || live.audio.as_deref() == Some(name)
            || live.recording.as_ref().is_some_and(|(n, _)| n == name)
    }

    /// Saved items, newest first, leaving out files still being written.
    pub fn list(&self) -> Value {
        let mut dirs: Vec<PathBuf> = Vec::new();
        for kind in KINDS {
            let dir = self.directory(kind);
            if !dirs.contains(&dir) {
                dirs.push(dir);
            }
        }
        let mut items = Vec::new();
        for dir in dirs {
            let Ok(entries) = fs::read_dir(&dir) else { continue };
            for entry in entries.flatten() {
                let name = entry.file_name().to_string_lossy().to_string();
                let Ok(file) = self.resolve(&name) else { continue };
                if file.parent() != Some(dir.as_path()) || self.active(&name) {
                    continue;
                }
                let Ok(meta) = fs::metadata(&file) else { continue };
                if !meta.is_file() {
                    continue;
                }
                let modified = meta
                    .modified()
                    .ok()
                    .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
                    .map_or(0.0, |d| d.as_secs_f64() * 1000.0);
                items.push(json!({ "name": name, "size": meta.len(), "modified": modified }));
            }
        }
        items.sort_by(|a, b| b["modified"].as_f64().partial_cmp(&a["modified"].as_f64()).unwrap_or(std::cmp::Ordering::Equal));
        Value::Array(items)
    }

    /// A screen recording as GIF (first minute, 10 fps, at most 800 wide) or MP4, with FFmpeg.
    pub fn convert(&self, name: &str, format: &str) -> Result<String, String> {
        if !name.ends_with(".webm") || !["gif", "mp4"].contains(&format) {
            return Err("Invalid conversion.".into());
        }
        let source = self.resolve(name)?;
        let dest_name = format!("Recording {}.{format}", stamp());
        let dest = self.resolve(&dest_name)?;
        let dir = self.directory("Recording");
        let temporary = dir.join(format!(".export-{}-{}", std::process::id(), stamp().replace([' ', '.'], "")));
        private_dir(&temporary).map_err(|e| e.to_string())?;
        let output = temporary.join(format!("video.{format}"));
        let result = (|| {
            let args: Vec<String> = if format == "mp4" {
                let encoders = ffmpeg(&["-hide_banner".as_ref(), "-encoders".as_ref()])?;
                // Fedora's ffmpeg-free commonly ships OpenH264 instead of x264.
                let codec = if encoders.contains("libx264 ") { "libx264" } else { "libopenh264" };
                ["-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-c:v", codec, "-pix_fmt", "yuv420p", "-c:a", "aac"].map(String::from).to_vec()
            } else {
                ["-t", "60", "-vf", "fps=10,scale='min(800,iw)':-1:flags=lanczos"].map(String::from).to_vec()
            };
            let mut all: Vec<&std::ffi::OsStr> = vec!["-nostdin".as_ref(), "-n".as_ref(), "-v".as_ref(), "error".as_ref(), "-i".as_ref(), source.as_os_str()];
            all.extend(args.iter().map(|a| std::ffi::OsStr::new(a.as_str())));
            all.push(output.as_os_str());
            ffmpeg(&all)?;
            #[cfg(unix)]
            fs::set_permissions(&output, std::os::unix::fs::PermissionsExt::from_mode(0o600)).map_err(|e| e.to_string())?;
            fs::hard_link(&output, &dest).or_else(|_| fs::copy(&output, &dest).map(|_| ())).map_err(|e| e.to_string())?;
            Ok(dest_name.clone())
        })();
        let _ = fs::remove_dir_all(&temporary);
        result
    }

    /// Saves again in the file `name` was saved in, or in a new one when it is gone (or not given).
    fn save_again(&self, kind: &str, ext: &str, bytes: &[u8], name: Option<&str>) -> Result<String, String> {
        if let Some(name) = name
            && name.starts_with(kind)
            && name.ends_with(ext)
            && !self.active(name)
            && let Ok(file) = self.resolve(name)
            && file.is_file()
        {
            replace(&file, bytes)?;
            return Ok(name.to_string());
        }
        self.save(kind, ext, bytes)
    }

    pub fn save_text(&self, text: &str, name: Option<&str>) -> Result<String, String> {
        self.save_again("Transcript", "txt", text.as_bytes(), name)
    }

    pub fn save_image(&self, bytes: &[u8], name: Option<&str>) -> Result<String, String> {
        self.save_again("Screenshot", "png", bytes, name)
    }

    pub fn text(&self, name: &str) -> Result<String, String> {
        if !name.ends_with(".txt") {
            return Err("Select a transcript.".into());
        }
        fs::read_to_string(self.resolve(name)?).map_err(|e| e.to_string())
    }

    pub fn start_transcript(&self, header: &str) -> Result<String, String> {
        let name = self.save_text(header, None)?;
        self.live.lock().unwrap().transcript = Some(name.clone());
        Ok(name)
    }

    fn transcript(&self) -> Result<PathBuf, String> {
        let name = self.live.lock().unwrap().transcript.clone().ok_or("Start a transcript first.")?;
        self.resolve(&name)
    }

    pub fn add_line(&self, text: &str) -> Result<(), String> {
        let file = self.transcript()?;
        private_file(&file, false).and_then(|mut f| f.write_all(text.as_bytes())).map_err(|e| e.to_string())
    }

    pub fn replace_transcript(&self, text: &str) -> Result<(), String> {
        replace(&self.transcript()?, text.as_bytes())
    }

    /// Webm audio from the screens' MediaRecorder (the Electron way).
    pub fn begin_audio(&self) -> Result<(), String> {
        let mut live = self.live.lock().unwrap();
        let transcript = live.transcript.clone().filter(|_| live.audio.is_none()).ok_or("Start a transcript first.")?;
        let name = transcript.replace(".txt", ".weba");
        private_file(&self.resolve(&name)?, true).map_err(|e| e.to_string())?;
        live.audio = Some(name);
        Ok(())
    }

    pub fn append_audio(&self, bytes: &[u8]) -> Result<(), String> {
        let name = self.live.lock().unwrap().audio.clone().ok_or("Audio recording has ended.")?;
        private_file(&self.resolve(&name)?, false).and_then(|mut f| f.write_all(bytes)).map_err(|e| e.to_string())
    }

    /// A WAV beside the live transcript, written from the Rust call session.
    pub fn begin_wave(&self) -> Result<(), String> {
        let mut live = self.live.lock().unwrap();
        let transcript = live.transcript.clone().filter(|_| live.audio.is_none()).ok_or("Start a transcript first.")?;
        let name = transcript.replace(".txt", ".wav");
        live.wave = Some(Wave::create(&self.resolve(&name)?).map_err(|e| e.to_string())?);
        live.audio = Some(name);
        Ok(())
    }

    /// Adds call audio if a recording is open; without one it does nothing.
    pub fn append_wave(&self, agent: &[f32], caller: &[f32]) -> Result<(), String> {
        let mut live = self.live.lock().unwrap();
        match live.wave.as_mut() {
            Some(wave) => wave.append(agent, caller).map_err(|e| e.to_string()),
            None => Ok(()),
        }
    }

    pub fn finish_wave(&self) -> Result<(), String> {
        let wave = self.live.lock().unwrap().wave.take();
        match wave {
            Some(wave) => wave.finish().map_err(|e| e.to_string()),
            None => Ok(()),
        }
    }

    pub fn finish_transcript(&self) {
        let _ = self.finish_wave();
        let mut live = self.live.lock().unwrap();
        live.transcript = None;
        live.audio = None;
    }

    pub fn begin_recording(&self) -> Result<(), String> {
        if self.live.lock().unwrap().recording.is_some() {
            return Err("Already recording.".into());
        }
        let name = self.save("Recording", "webm", b"")?;
        let file = private_file(&self.resolve(&name)?, false).map_err(|e| e.to_string())?;
        self.live.lock().unwrap().recording = Some((name, file));
        Ok(())
    }

    pub fn append_recording(&self, bytes: &[u8]) -> Result<(), String> {
        let mut live = self.live.lock().unwrap();
        let (_, file) = live.recording.as_mut().ok_or("Recording has ended.")?;
        file.write_all(bytes).map_err(|e| e.to_string())
    }

    /// The library name of the recording in progress.
    pub fn recording_name(&self) -> Option<String> {
        self.live.lock().unwrap().recording.as_ref().map(|(name, _)| name.clone())
    }

    /// Fills the open recording from a finished file (the native screen recorder writes its
    /// own file first).
    pub fn fill_recording(&self, from: &Path) -> Result<(), String> {
        let mut live = self.live.lock().unwrap();
        // Closed first: Windows doesn't replace an open file.
        let (name, file) = live.recording.take().ok_or("Recording has ended.")?;
        drop(file);
        let result = self.put_recording(&name, from);
        live.recording = Some((name.clone(), private_file(&self.resolve(&name)?, false).map_err(|e| e.to_string())?));
        result
    }

    /// Puts a finished file where the recording `name` is. Moved when it can be, which needs no more
    /// room on the disk.
    pub fn put_recording(&self, name: &str, from: &Path) -> Result<(), String> {
        let path = self.resolve(name)?;
        #[cfg(unix)]
        let _ = fs::set_permissions(from, std::os::unix::fs::PermissionsExt::from_mode(0o600));
        fs::rename(from, &path).or_else(|_| fs::copy(from, &path).map(|_| ())).map_err(|e| e.to_string())
    }

    /// Removes a recording that never got any content.
    pub fn drop_empty(&self, name: &str) {
        if let Ok(path) = self.resolve(name) && fs::metadata(&path).is_ok_and(|m| m.len() == 0) {
            let _ = fs::remove_file(path);
        }
    }

    /// Work folders another run of Toolbox left behind: nothing in them has changed for a minute, as
    /// it would in one that is in use (the folder can be shared between computers).
    pub fn left_work(&self, prefix: &str) -> Vec<PathBuf> {
        let (ours, any) = (format!(".{prefix}-{}-", std::process::id()), format!(".{prefix}-"));
        let entries = fs::read_dir(self.directory("Recording")).into_iter().flatten().flatten();
        entries
            .filter(|e| e.file_name().to_str().is_some_and(|n| n.starts_with(&any) && !n.starts_with(&ours)))
            .map(|e| e.path())
            .filter(|p| p.is_dir() && !p.is_symlink() && quiet(p))
            .collect()
    }

    /// A private folder for work files next to the recordings, removed by the caller.
    pub fn work_dir(&self, prefix: &str) -> Result<PathBuf, String> {
        let dir = self.directory("Recording").join(format!(".{prefix}-{}-{}", std::process::id(), stamp().replace([' ', '.'], "")));
        private_dir(&dir).map_err(|e| e.to_string())?;
        Ok(dir)
    }

    pub fn end_recording(&self) -> Result<Option<String>, String> {
        let Some((name, file)) = self.live.lock().unwrap().recording.take() else { return Ok(None) };
        drop(file);
        let path = self.resolve(&name)?;
        if fs::metadata(&path).map(|m| m.len()).unwrap_or(0) == 0 {
            let _ = fs::remove_file(&path);
            return Err("No video was recorded.".into());
        }
        Ok(Some(name))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_follow_the_library_pattern() {
        assert!(valid_name("Transcript 2026-12-21 18.06.16.123.txt"));
        assert!(valid_name("Recording 2026-12-21 18.06.16.123.webm"));
        assert!(valid_name("Transcript 2026-12-21 18.06.16.123.wav"));
        for bad in ["Transcript ../x.txt", "Other 2026.txt", "Transcript 2026.exe", "Transcript .txt", "Transcript 2026/1.txt"] {
            assert!(!valid_name(bad), "{bad}");
        }
    }

    #[test]
    fn a_live_transcript_with_audio_is_hidden_until_finished() {
        let dir = tempfile::tempdir().unwrap();
        let library = Library::new(dir.path().to_path_buf(), json!({}));
        let name = library.start_transcript("Transcript\n\n").unwrap();
        library.add_line("[00:00:01] Me: Hei\n").unwrap();
        library.begin_wave().unwrap();
        library.append_wave(&[0.5; 160], &[-0.5; 100]).unwrap();
        assert!(library.list().as_array().unwrap().is_empty());
        library.replace_transcript("Transcript\n\n[00:00:01] Agent: Hei\n").unwrap();
        library.finish_transcript();
        let items = library.list();
        assert_eq!(items.as_array().unwrap().len(), 2);
        assert_eq!(library.text(&name).unwrap(), "Transcript\n\n[00:00:01] Agent: Hei\n");
        let wave = fs::read(dir.path().join(name.replace(".txt", ".wav"))).unwrap();
        assert_eq!(wave.len(), 44 + 160 * 4);
        assert_eq!(u32::from_le_bytes(wave[40..44].try_into().unwrap()), 640);
        assert_eq!(i16::from_le_bytes([wave[44], wave[45]]), 16384);
        assert_eq!(i16::from_le_bytes([wave[44 + 100 * 4 + 2], wave[44 + 100 * 4 + 3]]), 0);
    }

    #[test]
    fn saving_again_replaces_the_same_file() {
        let dir = tempfile::tempdir().unwrap();
        let library = Library::new(dir.path().to_path_buf(), json!({}));
        let count = || fs::read_dir(dir.path()).unwrap().count();
        let name = library.save_image(b"secret", None).unwrap();
        assert_eq!(library.save_image(b"blurred", Some(&name)).unwrap(), name);
        assert_eq!(fs::read(dir.path().join(&name)).unwrap(), b"blurred");
        assert_eq!(count(), 1);
        // Moved to the trash meanwhile: a new file, as the first time.
        fs::remove_file(dir.path().join(&name)).unwrap();
        std::thread::sleep(std::time::Duration::from_millis(3));
        assert_ne!(library.save_image(b"again", Some(&name)).unwrap(), name);
        // A name of another kind, a path or a transcript still being written is never replaced.
        let text = library.start_transcript("Transcript\n").unwrap();
        for other in [text.as_str(), "../Screenshot 1.png", "Screenshot ../1.png"] {
            std::thread::sleep(std::time::Duration::from_millis(3));
            assert_ne!(library.save_text("x", Some(other)).unwrap(), other);
        }
        assert_eq!(fs::read_to_string(dir.path().join(&text)).unwrap(), "Transcript\n");
    }

    #[test]
    fn a_live_transcript_comes_back_after_its_folder_went_away() {
        let dir = tempfile::tempdir().unwrap();
        let library = Library::new(dir.path().join("saved"), json!({}));
        let name = library.start_transcript("Transcript\n\n").unwrap();
        fs::remove_dir_all(dir.path().join("saved")).unwrap();
        assert!(library.add_line("[00:00:01] Me: Hei\n").is_err());
        library.replace_transcript("Transcript\n\n[00:00:01] Me: Hei\n").unwrap();
        library.add_line("[00:00:02] Me: Ja\n").unwrap();
        assert_eq!(library.text(&name).unwrap(), "Transcript\n\n[00:00:01] Me: Hei\n[00:00:02] Me: Ja\n");
    }

    #[test]
    fn a_recording_cut_off_half_way_says_how_long_it_is() {
        let dir = tempfile::tempdir().unwrap();
        let library = Library::new(dir.path().to_path_buf(), json!({}));
        let name = library.start_transcript("Transcript\n").unwrap();
        library.begin_wave().unwrap();
        for _ in 0..11 {
            library.append_wave(&[0.1; 16_000], &[0.1; 16_000]).unwrap();
        }
        let size = |at: usize, wave: &[u8]| u32::from_le_bytes(wave[at..at + 4].try_into().unwrap());
        let path = dir.path().join(name.replace(".txt", ".wav"));
        let wave = fs::read(&path).unwrap();
        assert_eq!((wave.len(), size(40, &wave), size(4, &wave)), (44 + 11 * 64_000, 10 * 64_000, 10 * 64_000 + 36));
        library.finish_transcript();
        assert_eq!(size(40, &fs::read(&path).unwrap()), 11 * 64_000);
    }

    #[test]
    fn kinds_can_live_in_their_own_folders() {
        let dir = tempfile::tempdir().unwrap();
        let shots = dir.path().join("shots");
        let library = Library::new(dir.path().to_path_buf(), json!({ "Screenshot": shots.display().to_string() }));
        let name = library.save_image(b"png", None).unwrap();
        assert!(shots.join(&name).exists());
        assert_eq!(library.list().as_array().unwrap().len(), 1);
        assert!(library.resolve("Screenshot ../../etc.png").is_err());
    }

    #[test]
    fn recordings_export_to_gif_and_mp4_when_ffmpeg_is_there() {
        let dir = tempfile::tempdir().unwrap();
        let library = Library::new(dir.path().to_path_buf(), json!({}));
        let name = "Recording 2026-12-21 10.00.00.000.webm";
        let made = std::process::Command::new("ffmpeg")
            .args(["-v", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=10", "-t", "1", "-c:v", "libvpx"])
            .arg(dir.path().join(name))
            .status();
        if !made.is_ok_and(|s| s.success()) {
            eprintln!("FFmpeg with libvpx is not installed; skipping");
            return;
        }
        for format in ["gif", "mp4"] {
            let out = library.convert(name, format).unwrap();
            assert!(out.starts_with("Recording ") && out.ends_with(&format!(".{format}")), "{out}");
            assert!(fs::metadata(library.resolve(&out).unwrap()).unwrap().len() > 0);
        }
        assert_eq!(library.convert(name, "avi").unwrap_err(), "Invalid conversion.");
        // No export folders are left behind.
        assert!(fs::read_dir(dir.path()).unwrap().all(|e| !e.unwrap().file_name().to_string_lossy().starts_with(".export")));
    }
}
