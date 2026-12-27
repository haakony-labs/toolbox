//! The calls and events of desktop/app/preload.cjs, which shim.js also lists.

pub const CALLS: &[&str] = &[
    "windowKeys", "waylandSession", "quick", "pick", "dismiss", "readText", "readImage", "copyFile",
    "reveal", "trash", "saveAs", "chooseFolder", "startSound", "stopSound", "tools", "devices", "testDevice",
    "cancelDeviceTest", "download", "cancelDownload", "clearSpeech", "forgetModel", "beginAudio",
    "appendAudio", "startText", "addLine", "splitText", "finishText", "state", "settings", "history",
    "remove", "clear", "copy", "snippet", "edit", "editFolder", "sources", "show", "minimize", "activity",
    "saveImage", "copyImage", "begin", "append", "end", "list", "open", "folder", "convert", "model",
    "speech", "identify", "cancelDraft", "replaceTranscript", "saveText", "copyText", "practiceAudio",
    "sampleCall", "sampleAudio", "quit", "phoneDevices", "setPhone", "helpdeskConfig", "helpdeskToken",
    "helpdeskTest", "helpdeskOpen", "helpdesk", "helpdeskConnect", "helpdeskCancel",
];

/// Calls only the Tauri build has: sound is captured in Rust instead of the web view.
pub const NATIVE_CALLS: &[&str] = &[
    "audioDevices", "listenStart", "listenFlush", "listenRecord", "screenSources", "shot", "snip", "editCapture", "editorReady", "editorClose", "pauseShortcuts", "helpdeskRefresh", "helpdeskPairPage", "benchmark",
    "startRecording", "pauseRecording", "stopRecording", "speechRoute", "helpdeskDemo",
    "unsaved", "typing", "leave", "checkUpdate", "answerUpdate",
];

/// Calls that send a picture, as bytes through `ipc_put`.
#[cfg_attr(not(test), allow(dead_code))]
pub const PICTURE_CALLS: &[&str] = &["saveImage", "saveAs", "copyImage"];

/// Calls answered with bytes through `ipc_bytes`.
#[cfg_attr(not(test), allow(dead_code))]
pub const BYTE_CALLS: &[&str] = &["practiceAudio", "sampleAudio", "readImage", "grabScreen", "editorImage"];

/// Sent with `Emitter::emit`; listed for the test below.
#[cfg_attr(not(test), allow(dead_code))]
pub const EVENTS: &[&str] = &[
    "action", "choices", "changed", "progress", "sound", "soundError", "speechWarning", "cpuFallback",
    "portalNotice", "preferences", "helpdesk", "helpdeskPairing",
];

#[cfg(test)]
mod tests {
    #[test]
    fn shim_and_preload_list_the_same_channels() {
        let preload = include_str!("../../../desktop/app/preload.cjs");
        let shim = include_str!("shim.js");
        for name in super::NATIVE_CALLS.iter().chain(super::BYTE_CALLS) {
            assert!(shim.contains(&format!("'{name}'")) || shim.contains(&format!("{name}:")), "{name} missing from shim.js");
        }
        let pictures = shim.split("const pictures = [").nth(1).and_then(|s| s.split(']').next()).unwrap_or_default();
        for name in super::PICTURE_CALLS {
            assert!(pictures.contains(&format!("'{name}'")), "{name} missing from the picture calls in shim.js");
        }
        for name in super::CALLS.iter().chain(super::EVENTS) {
            let quoted = format!("'{name}'");
            assert!(preload.contains(&quoted), "{name} missing from preload.cjs");
            assert!(shim.contains(&quoted), "{name} missing from shim.js");
        }
        let count = |text: &str| text.matches('\'').count() / 2;
        let preload_lists: usize = preload.split("for (const channel of [").skip(1).map(|s| count(s.split(']').next().unwrap())).sum();
        assert_eq!(preload_lists, super::CALLS.len() + super::EVENTS.len(), "preload.cjs has channels the shim lacks");
    }
}
