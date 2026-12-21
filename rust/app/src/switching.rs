//! Switching between the windows of the app in front (Alt+F6), a port of windows.cjs plus the
//! Windows app's SameAppSwitcher. Repeated presses within a second walk further back through the
//! windows in most-recently-used order; a single press goes to the previous window and back.
//! On Wayland only GNOME can do this, through its own `switch-group` shortcuts (`gnome_bindings`).

use std::process::Command;
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

const REPEAT: Duration = Duration::from_millis(1100);

#[derive(Default)]
struct Walk {
    when: Option<Instant>,
    previous: Option<String>,
    index: usize,
}

impl Walk {
    /// Which window to go to: 1 is the most recent other window, more on quick repeats; -1 is
    /// the least recent (backwards).
    fn position(&mut self, app: &str, reverse: bool, now: Instant) -> isize {
        let quick = self.when.is_some_and(|w| now.duration_since(w) < REPEAT);
        self.index = if !reverse && self.previous.as_deref() == Some(app) && quick { self.index + 1 } else { 1 };
        self.previous = if reverse { None } else { Some(app.to_string()) };
        self.when = Some(now);
        if reverse { -1 } else { self.index as isize }
    }
}

#[derive(Default)]
pub struct Switcher {
    walk: Mutex<Walk>,
    busy: AtomicBool,
}

/// Picks from the other windows of the app (most recent first) by position.
fn choose<T: Clone>(others: &[T], position: isize) -> Option<T> {
    if others.is_empty() {
        return None;
    }
    let index = if position < 0 { others.len() - 1 } else { (position as usize).min(others.len()) - 1 };
    others.get(index).cloned()
}

#[allow(dead_code)]
fn run(tool: &str, args: &[&str]) -> Result<String, String> {
    let out = Command::new(tool).args(args).output().map_err(|e| format!("{tool}: {e}"))?;
    if !out.status.success() {
        return Err(format!("{tool} failed"));
    }
    Ok(String::from_utf8_lossy(&out.stdout).trim().to_string())
}

impl Switcher {
    /// Activates another window of the app in front. Errors mean switching can't work here
    /// (tools or permissions missing); nothing to switch to is not an error.
    pub fn switch(&self, reverse: bool, minimized: bool) -> Result<(), String> {
        if self.busy.swap(true, Ordering::SeqCst) {
            return Ok(());
        }
        let result = self.platform(reverse, minimized);
        self.busy.store(false, Ordering::SeqCst);
        result
    }

    fn position(&self, app: &str, reverse: bool) -> isize {
        self.walk.lock().unwrap().position(app, reverse, Instant::now())
    }

    #[cfg(target_os = "linux")]
    fn platform(&self, reverse: bool, minimized: bool) -> Result<(), String> {
        let hex = |line: &str| -> Vec<String> {
            line.split(|c: char| !c.is_ascii_alphanumeric())
                .filter(|w| w.starts_with("0x") && w.len() > 2 && u64::from_str_radix(&w[2..], 16).is_ok())
                .map(String::from)
                .collect()
        };
        let root = run("xprop", &["-root", "_NET_ACTIVE_WINDOW", "_NET_CLIENT_LIST_STACKING"])?;
        let mut lines = root.lines();
        let active = hex(lines.next().unwrap_or_default());
        let mut stack = hex(lines.next().unwrap_or_default());
        let Some(focused) = active.first().cloned() else { return Ok(()) };
        if !stack.contains(&focused) {
            return Ok(());
        }
        stack.reverse();
        let windows: Vec<(String, String)> = stack
            .into_iter()
            .filter_map(|id| {
                let props = run("xprop", &["-id", &id, "WM_CLASS", "_NET_WM_WINDOW_TYPE", "_NET_WM_STATE"]).ok()?;
                let class = props.lines().find(|l| l.starts_with("WM_CLASS"))?;
                let app = class.rsplit('"').nth(1)?.to_string();
                let normal = props.contains("_NET_WM_WINDOW_TYPE_NORMAL")
                    && !props.contains("_NET_WM_STATE_SKIP_TASKBAR")
                    && (minimized || !props.contains("_NET_WM_STATE_HIDDEN"));
                normal.then_some((id, app))
            })
            .collect();
        let Some(app) = windows.iter().find(|(id, _)| *id == focused).map(|(_, app)| app.clone()) else { return Ok(()) };
        let others: Vec<String> = windows.iter().filter(|(id, a)| *a == app && *id != focused).map(|(id, _)| id.clone()).collect();
        if others.is_empty() {
            return Ok(());
        }
        let Some(target) = choose(&others, self.position(&app, reverse)) else { return Ok(()) };
        let check = run("xprop", &["-root", "_NET_ACTIVE_WINDOW"])?;
        if hex(&check).first() == Some(&focused) {
            run("xdotool", &["windowactivate", &target])?;
        }
        Ok(())
    }

    #[cfg(target_os = "macos")]
    fn platform(&self, reverse: bool, minimized: bool) -> Result<(), String> {
        let pid = run("osascript", &["-e", "tell application \"System Events\" to get unix id of first process whose frontmost is true"])?;
        if pid.is_empty() || !pid.bytes().all(|b| b.is_ascii_digit()) {
            return Ok(());
        }
        let i = self.position(&pid, reverse);
        let keep = if minimized {
            "set end of candidates to contents of win"
        } else {
            "if not (value of attribute \"AXMinimized\" of win) then set end of candidates to contents of win"
        };
        let chosen = if i < 0 { "n".to_string() } else { (i + 1).to_string() };
        let source = [
            "tell application \"System Events\"",
            "set frontApp to first application process whose frontmost is true",
            &format!("if unix id of frontApp is not {pid} then return"),
            "tell frontApp",
            "set candidates to {}",
            "repeat with win in windows",
            "try",
            "if subrole of win is \"AXStandardWindow\" then",
            keep,
            "end if",
            "end try",
            "end repeat",
            "set n to count of candidates",
            "if n < 2 then return",
            &format!("set chosen to {chosen}"),
            "if chosen > n then set chosen to n",
            "set targetWindow to item chosen of candidates",
            "try",
            "set value of attribute \"AXMinimized\" of targetWindow to false",
            "end try",
            "perform action \"AXRaise\" of targetWindow",
            "end tell",
            "end tell",
        ]
        .join("\n");
        run("osascript", &["-e", &source]).map(|_| ())
    }

    #[cfg(windows)]
    fn platform(&self, reverse: bool, minimized: bool) -> Result<(), String> {
        let Some((app, others)) = windows::same_app(minimized) else { return Ok(()) };
        if let Some(target) = choose(&others, self.position(&app, reverse)) {
            windows::activate(target);
        }
        Ok(())
    }
}

#[cfg(windows)]
mod windows {
    //! Alt+Tab windows of the app in front, as WindowEnumerator.cs finds them.
    use windows_sys::Win32::Foundation::{CloseHandle, HWND, LPARAM, TRUE};
    use windows_sys::Win32::Graphics::Dwm::{DWMWA_CLOAKED, DwmGetWindowAttribute};
    use windows_sys::Win32::System::Threading::{OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW};
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{INPUT, INPUT_0, INPUT_KEYBOARD, KEYBDINPUT, KEYEVENTF_KEYUP, SendInput};
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        EnumWindows, GA_ROOTOWNER, GW_OWNER, GWL_EXSTYLE, GetAncestor, GetClassNameW, GetForegroundWindow, GetWindow,
        GetWindowLongW, GetWindowThreadProcessId, IsIconic, IsWindowVisible, SW_RESTORE, SetForegroundWindow, ShowWindow,
        WS_EX_APPWINDOW, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
    };

    fn class(hwnd: HWND) -> String {
        let mut buffer = [0u16; 256];
        let n = unsafe { GetClassNameW(hwnd, buffer.as_mut_ptr(), buffer.len() as i32) };
        String::from_utf16_lossy(&buffer[..n.max(0) as usize])
    }

    fn alt_tab(hwnd: HWND) -> bool {
        unsafe {
            if IsWindowVisible(hwnd) == 0 {
                return false;
            }
            let mut cloaked: u32 = 0;
            if DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED as u32, (&raw mut cloaked).cast(), 4) == 0 && cloaked != 0 {
                return false;
            }
            let style = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
            if style & WS_EX_APPWINDOW == 0 && (style & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) != 0 || !GetWindow(hwnd, GW_OWNER).is_null()) {
                return false;
            }
        }
        !matches!(class(hwnd).as_str(), "Progman" | "WorkerW" | "Shell_TrayWnd" | "Shell_SecondaryTrayWnd")
    }

    /// The executable's path identifies the app.
    fn app(hwnd: HWND) -> String {
        let mut pid = 0u32;
        unsafe { GetWindowThreadProcessId(hwnd, &mut pid) };
        let path = unsafe {
            let process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
            if process.is_null() {
                None
            } else {
                let mut buffer = [0u16; 1024];
                let mut size = buffer.len() as u32;
                let ok = QueryFullProcessImageNameW(process, PROCESS_NAME_WIN32, buffer.as_mut_ptr(), &mut size) != 0;
                CloseHandle(process);
                ok.then(|| String::from_utf16_lossy(&buffer[..size as usize]).to_lowercase())
            }
        };
        path.unwrap_or_else(|| format!("pid:{pid}"))
    }

    unsafe extern "system" fn collect(hwnd: HWND, state: LPARAM) -> i32 {
        unsafe { (*(state as *mut Vec<usize>)).push(hwnd as usize) };
        TRUE
    }

    /// The app in front and its other windows, most recent first.
    pub fn same_app(minimized: bool) -> Option<(String, Vec<usize>)> {
        let foreground = unsafe { GetForegroundWindow() };
        if foreground.is_null() {
            return None;
        }
        let root = unsafe { GetAncestor(foreground, GA_ROOTOWNER) };
        let current = if root.is_null() { foreground } else { root };
        let key = app(current);
        let mut all: Vec<usize> = Vec::new();
        unsafe { EnumWindows(Some(collect), (&raw mut all) as LPARAM) };
        let others = all
            .into_iter()
            .filter(|&w| {
                let hwnd = w as HWND;
                hwnd != current && alt_tab(hwnd) && (minimized || unsafe { IsIconic(hwnd) } == 0) && app(hwnd) == key
            })
            .collect();
        Some((key, others))
    }

    fn tap(vk: u16) {
        let key = |flags| INPUT {
            r#type: INPUT_KEYBOARD,
            Anonymous: INPUT_0 { ki: KEYBDINPUT { wVk: vk, wScan: 0, dwFlags: flags, time: 0, dwExtraInfo: 0 } },
        };
        let inputs = [key(0), key(KEYEVENTF_KEYUP)];
        unsafe { SendInput(inputs.len() as u32, inputs.as_ptr(), size_of::<INPUT>() as i32) };
    }

    pub fn activate(target: usize) {
        let hwnd = target as HWND;
        unsafe {
            if IsIconic(hwnd) != 0 {
                ShowWindow(hwnd, SW_RESTORE);
            }
            // An unassigned key press lets this process move another window to the front and
            // keeps the held Alt from opening the menu bar when it is let go.
            tap(0xFF);
            SetForegroundWindow(hwnd);
        }
    }
}

/// GNOME's own same-app switching on Wayland (`switch-group`), turned on or off in its settings
/// without touching other bindings the user has.
#[cfg(target_os = "linux")]
pub mod gnome {
    use serde_json::{Value, json};

    const SCHEMA: &str = "org.gnome.desktop.wm.keybindings";
    const SHORTCUTS: [(&str, &str); 2] = [("switch-group", "<Alt>F6"), ("switch-group-backward", "<Shift><Alt>F6")];

    fn parse(raw: &str) -> Result<Vec<String>, String> {
        let body = raw.strip_prefix("@as ").unwrap_or(raw);
        let customized = || "Edit this shortcut in GNOME keyboard settings.".to_string();
        let inner = body.strip_prefix('[').and_then(|b| b.strip_suffix(']')).ok_or_else(customized)?;
        if inner.trim().is_empty() {
            return Ok(Vec::new());
        }
        inner
            .split(", ")
            .map(|item| {
                let value = item.strip_prefix('\'').and_then(|i| i.strip_suffix('\'')).ok_or_else(customized)?;
                let fine = value.chars().all(|c| c.is_ascii_alphanumeric() || "_<>+.-".contains(c));
                if fine { Ok(value.to_string()) } else { Err(customized()) }
            })
            .collect()
    }

    fn format(values: &[String]) -> String {
        format!("[{}]", values.iter().map(|v| format!("'{v}'")).collect::<Vec<_>>().join(", "))
    }

    /// Reads (with `change` None) or sets the pair; `exec` runs gsettings with the given arguments.
    pub fn bindings(change: Option<bool>, exec: &mut dyn FnMut(&[&str]) -> Result<String, String>) -> Result<Value, String> {
        let mut entries = Vec::new();
        for (name, accelerator) in SHORTCUTS {
            let before = parse(&exec(&["get", SCHEMA, name])?)?;
            let has = before.iter().any(|b| b == accelerator);
            let after: Vec<String> = match change {
                Some(true) if !has => before.iter().cloned().chain([accelerator.to_string()]).collect(),
                Some(false) => before.iter().filter(|b| *b != accelerator).cloned().collect(),
                _ => before.clone(),
            };
            entries.push((name, before, after, has));
        }
        let count = entries.iter().filter(|e| e.3).count();
        let Some(change) = change else {
            return Ok(json!({ "enabled": count == 2, "mixed": count == 1, "keys": entries[0].1 }));
        };
        if count == 1 {
            return Err("This shortcut is already customized. Use GNOME keyboard settings.".into());
        }
        if change == (count == 2) {
            return Ok(Value::Null);
        }
        exec(&["set", SCHEMA, entries[0].0, &format(&entries[0].2)])?;
        if let Err(e) = exec(&["set", SCHEMA, entries[1].0, &format(&entries[1].2)]) {
            let _ = exec(&["set", SCHEMA, entries[0].0, &format(&entries[0].1)]);
            return Err(e);
        }
        Ok(Value::Null)
    }

    pub fn gsettings(args: &[&str]) -> Result<String, String> {
        super::run("gsettings", args)
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        use std::collections::HashMap;

        #[test]
        fn adds_and_removes_only_its_own_pair() {
            let mut store: HashMap<String, String> = HashMap::from([
                ("switch-group".into(), "['<Super>Above_Tab', '<Alt>Above_Tab']".into()),
                ("switch-group-backward".into(), "@as []".into()),
            ]);
            let mut exec = |args: &[&str]| -> Result<String, String> {
                match args[0] {
                    "get" => Ok(store[args[2]].clone()),
                    _ => {
                        store.insert(args[2].to_string(), args[3].to_string());
                        Ok(String::new())
                    }
                }
            };
            assert_eq!(bindings(None, &mut exec).unwrap()["enabled"], false);
            bindings(Some(true), &mut exec).unwrap();
            let state = bindings(None, &mut exec).unwrap();
            assert_eq!(state["enabled"], true);
            assert_eq!(state["keys"], json!(["<Super>Above_Tab", "<Alt>Above_Tab", "<Alt>F6"]));
            bindings(Some(false), &mut exec).unwrap();
            let mut exec2 = |args: &[&str]| -> Result<String, String> { Ok(if args[2] == "switch-group" { "['<Super>Above_Tab', '<Alt>Above_Tab']".into() } else { "@as []".into() }) };
            assert_eq!(bindings(None, &mut exec2).unwrap()["enabled"], false);
        }

        #[test]
        fn a_custom_value_is_left_alone() {
            let mut exec = |_: &[&str]| -> Result<String, String> { Ok("['<Alt>F6\\'x']".into()) };
            assert!(bindings(None, &mut exec).is_err());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn quick_repeats_walk_further_back() {
        let mut walk = Walk::default();
        let t = Instant::now();
        assert_eq!(walk.position("a", false, t), 1);
        assert_eq!(walk.position("a", false, t + Duration::from_millis(500)), 2);
        assert_eq!(walk.position("a", false, t + Duration::from_millis(900)), 3);
        assert_eq!(walk.position("a", false, t + Duration::from_secs(3)), 1);
        assert_eq!(walk.position("b", false, t + Duration::from_millis(3100)), 1);
        assert_eq!(walk.position("b", true, t + Duration::from_millis(3200)), -1);
        assert_eq!(walk.position("b", false, t + Duration::from_millis(3300)), 1);
    }

    #[test]
    fn choose_clamps() {
        let others = ["w1", "w2"];
        assert_eq!(choose(&others, 1), Some("w1"));
        assert_eq!(choose(&others, 5), Some("w2"));
        assert_eq!(choose(&others, -1), Some("w2"));
        assert_eq!(choose::<&str>(&[], 1), None);
    }
}
