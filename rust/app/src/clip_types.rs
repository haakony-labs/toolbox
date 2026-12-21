//! The formats on the clipboard now, so copies marked private (password managers) are skipped.
//! Electron's clipboard.read() gave these; arboard does not, so each system is asked directly.

#[cfg(target_os = "linux")]
pub fn types() -> Vec<String> {
    if std::env::var_os("WAYLAND_DISPLAY").is_some()
        && let Ok(types) = wl_clipboard_rs::paste::get_mime_types(wl_clipboard_rs::paste::ClipboardType::Regular, wl_clipboard_rs::paste::Seat::Unspecified)
    {
        return types.into_iter().collect();
    }
    x11_targets().unwrap_or_default()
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
