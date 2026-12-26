# Haakony Toolbox in Rust

One Tauri 2 app for Windows, macOS (14.6 or later) and Linux that replaces the Electron app in
`desktop/` and, later, the .NET app in `src/`. It loads the same screens as Electron
(`desktop/app`); `app/src/shim.js` gives them the `window.toolbox` that `preload.cjs` gave, and
everything behind it is Rust.

## Layout

- `app/`: the Tauri app. `ipc.rs` answers the screens, `call.rs` runs live transcription,
  `clips.rs`/`quick.rs` the clipboard history and quick picker, `snip.rs` the frozen screens to
  mark an area on, `editors.rs` the screenshot editor windows, `capture.rs`/`recorder.rs` screens
  and screen recording, `switching.rs` Alt+F6, `login.rs` start at login, `portal.rs` the Wayland
  clipboard session, `wayland.rs` shortcuts and screenshots on Wayland.
- `crates/audio`: capture with cpal, resampling, putting inputs on one clock, phrase chunking.
- `crates/speech`: the `toolbox-whisper` worker (whisper.cpp) and the client that drives it.
- `crates/speakers`: the speaker model, and the detector that keeps sound without speech away from
  Whisper (Silero VAD). Both run on ONNX Runtime, loaded at run time.
- `crates/helpdesk-protocol`, `crates/helpdesk-link`: the HelpDesk link and pairing.
- `crates/helpdesk-speech`: phone-call audio to HelpDesk for transcription there or by ElevenLabs,
  when the agent picks it (`app/src/external.rs` decides what may leave the PC).

## Build and run

```sh
(cd ../desktop && node prepare.mjs)        # the app icon
cargo build -p haakony-toolbox
cargo build -p toolbox-speech --features whisper --bin toolbox-whisper   # vulkan or metal for the GPU
./target/debug/haakony-toolbox
```

Linux needs the WebKitGTK, GTK, ALSA/PulseAudio/PipeWire, Vulkan and GBM development packages
(see `.github/workflows/rust.yml`). Screen recording and GIF/MP4 export use FFmpeg from the
system, as the Electron app did.

## Tests

- `cargo test --workspace`. With `TOOLBOX_ORT_LIB` set to an ONNX Runtime 1.21 library,
  `cargo test -p toolbox-speakers --features onnx` also checks the speech detector
- `./target/debug/haakony-toolbox --smoke-test` (under `xvfb-run -a dbus-run-session` on Linux)
- `tools/call-test.sh <model>`: a live call through PulseAudio null sinks to a fake HelpDesk
- `tools/call-test.sh <model> 72 external`: the same with the fake HelpDesk transcribing, until it
  goes away and the local model takes over (build `-p helpdesk-speech --example fake-speech` first)
- `tools/demo-test.sh <model> [folder for pictures]`: HelpDesk starts and stops demo conversations,
  noise stays out of them, and a lost link ends one
- `tools/picker-test.sh`: quick picker, paste and Alt+F6 on X11
- `tools/portal-test.sh`: the Wayland clipboard session, shortcuts and a screenshot against a fake
  portal

## Wayland

An app sees neither other apps' keys nor the screen there, so shortcuts and screenshots go through
the desktop's portals. GNOME asks the user once for the shortcuts, again for a changed one, and
once whether Toolbox may take screenshots. It knows the app by its installed desktop file: from a
checkout, install `app/linux/haakony-toolbox.desktop` as `Haakony Toolbox.desktop` with `Exec` and
`StartupWMClass` set to a `haakony-toolbox` on the `PATH`, or GNOME refuses. The Shortcuts and
Captures pages say when a shortcut is not active, and `TOOLBOX_TRACE=1` logs how far a capture came.

## Installers

`tools/package.sh` builds the installers for the system it runs on (RPM, DEB and AppImage; .app
and DMG; NSIS), and `tools/check-package.sh` checks what is inside. The `rust-package` workflow
runs both on all three systems. Each installer has a CPU Whisper worker and, on Linux and
Windows, a separate Vulkan worker, so transcription works on a PC without Vulkan.

Signing is not set up yet. The macOS build is signed ad hoc (set `APPLE_SIGNING_IDENTITY` and the
Tauri notarization variables for a Developer ID build); the Windows installer is unsigned, so
SmartScreen warns on first run.
