//! Start at login, as `login()` in desktop.cjs: an autostart entry on Linux, a LaunchAgent on
//! macOS and a Run key on Windows, each starting the app with `--login` (which stays in the tray
//! when "Start in the background" is on).

use std::path::{Path, PathBuf};

/// Debug builds run from the source tree, which a login item shouldn't point at.
pub const PACKAGED: bool = !cfg!(debug_assertions);

#[cfg_attr(windows, allow(dead_code))]
fn write_private(file: &Path, text: &str) -> Result<(), String> {
    if let Some(dir) = file.parent() {
        std::fs::create_dir_all(dir).map_err(|e| e.to_string())?;
    }
    std::fs::write(file, text).map_err(|e| e.to_string())
}

#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
fn desktop_entry(exe: &str) -> String {
    let escaped: String = exe.replace('%', "%%").chars().fold(String::new(), |mut out, c| {
        if matches!(c, '"' | '`' | '$' | '\\') {
            out.push_str("\\\\");
        }
        out.push(c);
        out
    });
    format!("[Desktop Entry]\nType=Application\nName=Haakony Toolbox\nExec=\"{escaped}\" --login\n")
}

#[cfg_attr(not(target_os = "macos"), allow(dead_code))]
fn launch_agent(exe: &str) -> String {
    let xml = exe.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;");
    format!(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n\
<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n\
<plist version=\"1.0\">\n<dict>\n\
  <key>Label</key><string>no.haakony.toolbox</string>\n\
  <key>ProgramArguments</key><array><string>{xml}</string><string>--login</string></array>\n\
  <key>RunAtLoad</key><true/>\n\
  <key>ProcessType</key><string>Interactive</string>\n\
</dict>\n</plist>\n"
    )
}

#[allow(dead_code)]
fn file() -> Option<PathBuf> {
    if cfg!(target_os = "macos") {
        dirs::home_dir().map(|h| h.join("Library/LaunchAgents/no.haakony.toolbox.plist"))
    } else {
        dirs::config_dir().map(|c| c.join("autostart/haakony-toolbox.desktop"))
    }
}

pub fn set(enable: bool) -> Result<(), String> {
    if !PACKAGED {
        return Err("Launch the packaged version to enable startup.".into());
    }
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    let exe = exe.to_string_lossy();
    #[cfg(windows)]
    {
        windows::set(enable, &exe)
    }
    #[cfg(not(windows))]
    {
        let file = file().ok_or("No home folder.")?;
        if !enable {
            return match std::fs::remove_file(&file) {
                Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(e.to_string()),
                _ => Ok(()),
            };
        }
        let text = if cfg!(target_os = "macos") { launch_agent(&exe) } else { desktop_entry(&exe) };
        write_private(&file, &text)
    }
}

#[cfg(windows)]
mod windows {
    use windows_sys::Win32::System::Registry::{
        HKEY, HKEY_CURRENT_USER, KEY_SET_VALUE, REG_SZ, RegCloseKey, RegDeleteValueW, RegOpenKeyExW, RegSetValueExW,
    };

    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain([0]).collect()
    }

    pub fn set(enable: bool, exe: &str) -> Result<(), String> {
        let path = wide(r"Software\Microsoft\Windows\CurrentVersion\Run");
        let name = wide("Haakony Toolbox");
        let mut key: HKEY = std::ptr::null_mut();
        unsafe {
            if RegOpenKeyExW(HKEY_CURRENT_USER, path.as_ptr(), 0, KEY_SET_VALUE, &mut key) != 0 {
                return Err("Could not open the startup list.".into());
            }
            let status = if enable {
                let value = wide(&format!("\"{exe}\" --login"));
                RegSetValueExW(key, name.as_ptr(), 0, REG_SZ, value.as_ptr().cast(), (value.len() * 2) as u32)
            } else {
                match RegDeleteValueW(key, name.as_ptr()) {
                    2 => 0, // ERROR_FILE_NOT_FOUND: already off
                    other => other,
                }
            };
            RegCloseKey(key);
            if status == 0 { Ok(()) } else { Err(format!("Could not change the startup list (error {status}).")) }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn entries_quote_the_path() {
        assert_eq!(
            desktop_entry("/opt/My $App/toolbox%"),
            "[Desktop Entry]\nType=Application\nName=Haakony Toolbox\nExec=\"/opt/My \\\\$App/toolbox%%\" --login\n"
        );
        assert!(launch_agent("/Applications/A&B.app/Contents/MacOS/toolbox").contains("<string>/Applications/A&amp;B.app/Contents/MacOS/toolbox</string><string>--login</string>"));
    }
}
