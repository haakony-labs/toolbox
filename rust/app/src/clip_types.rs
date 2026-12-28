//! The formats on the clipboard now, so copies marked private (password managers) are skipped, and
//! whether there is a new copy since the last look. Electron's clipboard.read() gave the formats;
//! arboard gives neither, so each system is asked directly.

/// Tells whether something was copied since the last call. Always yes where the system can't say.
#[derive(Default)]
pub struct Changes {
    #[cfg(target_os = "linux")]
    x11: Option<X11Watch>,
    #[cfg(not(target_os = "linux"))]
    count: Option<i64>,
    #[cfg(test)]
    never: bool,
}

#[cfg(test)]
impl Changes {
    pub fn never() -> Self {
        Self { never: true, ..Default::default() }
    }
}

#[cfg(target_os = "linux")]
impl Changes {
    pub fn changed(&mut self) -> bool {
        #[cfg(test)]
        if self.never {
            return false;
        }
        // Wayland compositors that let programs read the clipboard (KDE, Sway; not GNOME) have no
        // cheap way to ask, and X11 only hears about some of the copies there.
        if wayland_types().is_some() {
            return true;
        }
        if self.x11.is_none() {
            self.x11 = X11Watch::new();
            return true;
        }
        match self.x11.as_ref().and_then(X11Watch::changed) {
            Some(changed) => changed,
            None => {
                // The connection is gone: a new one next time.
                self.x11 = None;
                true
            }
        }
    }
}

/// Hears from the X server each time a program takes the clipboard, also when it is the same one.
#[cfg(target_os = "linux")]
struct X11Watch(x11rb::rust_connection::RustConnection);

#[cfg(target_os = "linux")]
impl X11Watch {
    fn new() -> Option<Self> {
        use x11rb::connection::Connection;
        use x11rb::protocol::xfixes::{ConnectionExt as _, SelectionEventMask};
        use x11rb::protocol::xproto::ConnectionExt as _;

        let (conn, screen) = x11rb::connect(None).ok()?;
        conn.xfixes_query_version(5, 0).ok()?.reply().ok()?;
        let root = conn.setup().roots.get(screen)?.root;
        let clipboard = conn.intern_atom(false, b"CLIPBOARD").ok()?.reply().ok()?.atom;
        conn.xfixes_select_selection_input(root, clipboard, SelectionEventMask::SET_SELECTION_OWNER).ok()?.check().ok()?;
        Some(Self(conn))
    }

    /// None when the X server no longer answers.
    fn changed(&self) -> Option<bool> {
        use x11rb::connection::Connection;
        let mut changed = false;
        while let Some(event) = self.0.poll_for_event().ok()? {
            changed |= matches!(event, x11rb::protocol::Event::XfixesSelectionNotify(_));
        }
        Some(changed)
    }
}

#[cfg(not(target_os = "linux"))]
impl Changes {
    pub fn changed(&mut self) -> bool {
        #[cfg(test)]
        if self.never {
            return false;
        }
        #[cfg(windows)]
        // SAFETY: only reads a counter. It is 0 when this session may not see the clipboard.
        let count = i64::from(unsafe { windows_sys::Win32::System::DataExchange::GetClipboardSequenceNumber() });
        #[cfg(target_os = "macos")]
        #[allow(unused_unsafe)]
        // SAFETY: reading the general pasteboard's counter has no preconditions.
        let count = unsafe { objc2_app_kit::NSPasteboard::generalPasteboard().changeCount() } as i64;
        let before = self.count.replace(count);
        count == 0 || before != Some(count)
    }
}

#[cfg(target_os = "linux")]
pub fn types() -> Vec<String> {
    wayland_types().or_else(x11_targets).unwrap_or_default()
}

/// None outside Wayland, and where the compositor doesn't let programs read the clipboard.
#[cfg(target_os = "linux")]
fn wayland_types() -> Option<Vec<String>> {
    use wl_clipboard_rs::paste::{ClipboardType, Error, Seat, get_mime_types};
    std::env::var_os("WAYLAND_DISPLAY")?;
    match get_mime_types(ClipboardType::Regular, Seat::Unspecified) {
        Ok(types) => Some(types.into_iter().collect()),
        Err(Error::ClipboardEmpty | Error::NoMimeType) => Some(Vec::new()),
        Err(_) => None,
    }
}

/// Asks the CLIPBOARD owner for its TARGETS, waiting at most half a second.
#[cfg(target_os = "linux")]
fn x11_targets() -> Option<Vec<String>> {
    use x11rb::connection::Connection;
    use x11rb::protocol::Event;
    use x11rb::protocol::xproto::{AtomEnum, ConnectionExt, CreateWindowAux, EventMask, WindowClass};

    let (conn, screen) = x11rb::connect(None).ok()?;
    let root = conn.setup().roots.get(screen)?.root;
    let window = conn.generate_id().ok()?;
    conn.create_window(0, window, root, 0, 0, 1, 1, 0, WindowClass::INPUT_ONLY, 0, &CreateWindowAux::new().event_mask(EventMask::PROPERTY_CHANGE))
        .ok()?;
    let atom = |name: &str| conn.intern_atom(false, name.as_bytes()).ok()?.reply().ok().map(|r| r.atom);
    let (clipboard, targets, property) = (atom("CLIPBOARD")?, atom("TARGETS")?, atom("TOOLBOX_TARGETS")?);
    if conn.get_selection_owner(clipboard).ok()?.reply().ok()?.owner == 0 {
        let _ = conn.destroy_window(window);
        return Some(Vec::new());
    }
    conn.convert_selection(window, clipboard, targets, property, x11rb::CURRENT_TIME).ok()?;
    conn.flush().ok()?;
    let until = std::time::Instant::now() + std::time::Duration::from_millis(500);
    let mut names = None;
    while std::time::Instant::now() < until {
        match conn.poll_for_event().ok()? {
            Some(Event::SelectionNotify(event)) if event.requestor == window => {
                if event.property != 0 {
                    let reply = conn.get_property(true, window, property, AtomEnum::ATOM, 0, 4096).ok()?.reply().ok()?;
                    let atoms: Vec<u32> = reply.value32().map(|v| v.collect()).unwrap_or_default();
                    names = Some(
                        atoms
                            .into_iter()
                            .filter_map(|a| conn.get_atom_name(a).ok()?.reply().ok())
                            .map(|r| String::from_utf8_lossy(&r.name).into_owned())
                            .collect(),
                    );
                } else {
                    names = Some(Vec::new());
                }
                break;
            }
            Some(_) => {}
            None => std::thread::sleep(std::time::Duration::from_millis(5)),
        }
    }
    let _ = conn.destroy_window(window);
    let _ = conn.flush();
    names
}

#[cfg(target_os = "macos")]
pub fn types() -> Vec<String> {
    use objc2_app_kit::NSPasteboard;
    #[allow(unused_unsafe)]
    // SAFETY: reading the general pasteboard's type list has no preconditions.
    let Some(types) = (unsafe { NSPasteboard::generalPasteboard().types() }) else { return Vec::new() };
    types.iter().map(|t| t.to_string()).collect()
}

#[cfg(windows)]
pub fn types() -> Vec<String> {
    use windows_sys::Win32::System::DataExchange::{IsClipboardFormatAvailable, RegisterClipboardFormatW};
    let mut found = Vec::new();
    for name in ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory"] {
        let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
        // SAFETY: a NUL-terminated UTF-16 string; both calls only read it.
        let available = unsafe {
            let format = RegisterClipboardFormatW(wide.as_ptr());
            format != 0 && IsClipboardFormatAvailable(format) != 0
        };
        if available {
            found.push(name.to_string());
        }
    }
    // CanIncludeInClipboardHistory on its own is set to 0 for secrets; treat it as private too.
    if found.iter().any(|f| f == "CanIncludeInClipboardHistory") {
        found.push("ExcludeClipboardContentFromMonitorProcessing".into());
    }
    found
}
