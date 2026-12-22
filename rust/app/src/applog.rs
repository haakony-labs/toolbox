//! A plain-text error log, toolbox.log in the app's data folder, that the tray opens. It holds
//! errors and warnings only, never transcript text or clipboard contents, so it can be sent on.
//! It keeps the newest 1 MB and the one before (toolbox.log.1).

use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

const LIMIT: u64 = 1 << 20;
static FILE: Mutex<Option<PathBuf>> = Mutex::new(None);

/// Starts logging into `folder`, with a first line naming the version and system.
pub fn init(folder: &Path) {
    let _ = std::fs::create_dir_all(folder);
    *FILE.lock().unwrap() = Some(folder.join("toolbox.log"));
    write(&format!("started {} on {} {}", env!("CARGO_PKG_VERSION"), std::env::consts::OS, std::env::consts::ARCH));
    let previous = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        write(&format!("crash: {info}"));
        previous(info);
    }));
}

pub fn path() -> Option<PathBuf> {
    FILE.lock().unwrap().clone()
}

/// Logs a warning or error and shows it in the screens as `event`.
pub fn notify(app: &tauri::AppHandle, event: &str, message: impl Into<String>) {
    use tauri::Emitter;
    let message = message.into();
    write(&message);
    let _ = app.emit(event, message);
}

/// Appends one line. Failing to log never fails the caller.
pub fn write(line: &str) {
    let guard = FILE.lock().unwrap();
    let Some(file) = guard.as_ref() else { return };
    if std::fs::metadata(file).is_ok_and(|m| m.len() > LIMIT) {
        let _ = std::fs::rename(file, file.with_extension("log.1"));
    }
    let Ok(mut out) = std::fs::OpenOptions::new().create(true).append(true).open(file) else { return };
    let line: String = line.chars().map(|c| if c.is_control() { ' ' } else { c }).take(2000).collect();
    let _ = writeln!(out, "{} {line}", chrono::Local::now().format("%Y-%m-%d %H:%M:%S"));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lines_are_one_per_entry_and_roll_over() {
        let folder = std::env::temp_dir().join(format!("toolbox-log-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        init(&folder);
        write("ipc devices failed: two\nlines");
        let text = std::fs::read_to_string(folder.join("toolbox.log")).unwrap();
        assert!(text.lines().count() == 2 && text.contains("two lines"), "{text}");
        std::fs::write(folder.join("toolbox.log"), vec![b'x'; LIMIT as usize + 1]).unwrap();
        write("after");
        assert!(folder.join("toolbox.log.1").exists());
        assert!(std::fs::read_to_string(folder.join("toolbox.log")).unwrap().contains("after"));
        let _ = std::fs::remove_dir_all(&folder);
    }
}
