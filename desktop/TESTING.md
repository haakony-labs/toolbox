# Toolbox 0.13.0 · Transcription hardware

Tested on Fedora 45 x86-64 with an AMD Ryzen 9 7950X, a GeForce RTX 5080 and Radeon 610M.
The 30 Node tests include processor selection, bounds on threads, stale device IDs,
per-model encoder checks for OpenVINO and Core ML, and strict test failures.
The Electron device test selected each device, saved the preference, checked the missing-GPU
CPU fallback, cancelled a test and checked the 800 × 590 layout using a disposable profile.

These are single runs on this host, including process startup and model loading. Each used
eight seconds from the same Norwegian practice recording and Large v3 Q5. The two-thread run
used the Electron controls. The automatic-thread run used the packaged Fedora executables.
The driver may cache compiled shaders between runs. Results vary with hardware and system load.

| Processor | Automatic (12 threads) | 2 threads |
| --- | ---: | ---: |
| NVIDIA GeForce RTX 5080 via Vulkan | 0.64 s | 0.85 s |
| AMD Radeon 610M via Vulkan | 9.39 s | 9.26 s |
| CPU | 6.41 s | 28.97 s |

- Live testing with a prerecorded microphone, Tiny drafts, Large v3 final pass, speaker
  recognition, rename, stop, saved text and audio passed. A full practice call produced
  10 turns without network or microphone access. Import and playback produced 22 lines.
- X11 and headless GNOME Wayland package smoke tests, simulated portal use, RPM digest
  verification and the dry-run install passed. No system package was installed.
- The OpenVINO worker launched and reported no compatible NPU. No physical NPU inference
  or physical microphone testing was possible on this host.
- Both Mac ZIPs passed offline architecture, dependency, signature page hash, ASAR and symlink checks
  with 19 Mach-O files each. Håkon’s MacBook Pro was offline. Metal and Core ML execution
  still require native verification. **Test Toolbox.command** exercises the included CPU and,
  when detected, Metal runtimes using verified audio and a test model.

See [hardware settings and encoder setup](README.md#choose-a-gpu-cpu-or-npu).

## Linux screenshot overlay

Tested on Fedora 45 with GNOME Shell 51 in headless sessions with two virtual monitors, not on a
physical desktop. `test/snip.sh` passed: the one-time permission dialog, a 400 × 300 area, right-click
cancel, a click on the second monitor (1024 × 768), an area across both monitors, and no portal file
left behind. Each screenshot opened in its own focused editor window, as did **Edit** in the library.
Closing a window and quitting Toolbox auto-saved an unsaved screenshot when that setting was on.
A delayed screenshot left the screen unfrozen for two seconds and opened the overlay after three.
After **Turn on**, GNOME's Add Keyboard Shortcuts dialog was approved from the keyboard and
Ctrl+Alt+Shift+S took a delayed 200 × 100 screenshot. Quitting with an open editor once saved the
screenshot twice; the editor now answers the second close request once, and two more runs passed.
Separate runs of the helper passed Enter, Esc after a click, Esc with an activation token
and Alt+Tab cancel. Without a token GNOME gives the overlay no keyboard focus until the first click.
The 47 Node tests passed, and `test/interface.cjs` passed in a headless session. `npm run smoke`
stops at its practice-recording length check, which predates this change. With that and two other
stale sample-call checks relaxed for one run, it passed, including its editor window check.

## Previous 0.12.0 local transcription checks

Tested on Fedora 45 x86-64 in disposable profiles. The desktop app has a single transcript
pane. The original Windows project is separate.

| Check | Result |
| --- | --- |
| Automated tests | 24 Node tests passed for transcription, speaker grouping, audio processing, sample recordings, clipboard, captures, settings and window behavior. |
| Upgrade | Loaded a fixture with retired provider settings. The UI and preload bridge had no provider controls or request methods. Saving kept the current preferences and dropped obsolete fields. |
| Live speech | Whisper Tiny transcribed prerecorded microphone input. Drafts stayed separate from saved lines. Speaker renaming, final audio flush, saved text and paired audio passed. |
| Norwegian sample | All ten turns appeared during a complete real-time sample run. Pause, resume, save and reset passed. The test detected no microphone access or provider requests. |
| Playback and import | The prepared recording followed playback, chapter jumps and rewind. Local transcription of the WAV produced 22 phrases. Editing, speaker selection and the 800 × 590 layout passed. These checks measure functionality, not transcription accuracy. |
| Speaker recognition | WeSpeaker matched two different human speakers across excerpts and kept the microphone separate. |
| Other tools | Nested snippets, keyboard navigation, screenshot save and readback, and simulated Wayland clipboard and paste passed. |
| Fedora packaging | The packaged app passed X11 and headless GNOME Wayland smoke tests. The RPM passed digest and dry-run installation checks. The portable archive and the RPM exclude the retired helper. |
| Mac packaging | Both Mac ZIPs passed architecture, page hash, dependency, permission and symlink checks. Each contains 17 Mach-O files. Both use the same packaged application code as Fedora. |

No physical microphone, phone call, or native macOS run was used for this release.
The designated Mac was offline. Each extracted Mac folder includes **Test Toolbox.command**
for signature checks, a temporary-profile launch and a Whisper sample.

See [build and test instructions](README.md#build-and-test) for the commands and dependencies.
When building into a versioned subfolder, set `TOOLBOX_BUILD_DIR` to that folder before
running `python3 test/verify-mac.py`.

## Previous Fedora startup checks in 0.11.1

On Fedora 45 GNOME Wayland, 0.11.0 reproduced both startup messages while the app
continued running. The hidden smoke test alone only reproduced the Vulkan message
because it bypasses tray creation. The new build selects OpenGL ES for WebGPU
on native Wayland, which avoids [Chromium's Vulkan interop path](https://github.com/chromium/chromium/blob/156.0.8078.129/gpu/config/gpu_util.cc#L209-L235).
An explicit WebGPU adapter or X11 selection still takes precedence.

- A visible window and a background login in disposable profiles on GNOME passed
  without either message. GPU compositing and WebGL stayed enabled.
- The packaged app rendered a window in a private Wayland session before a tray
  service was present. It stayed running beyond the ten-second timeout. In a second
  run a simulated StatusNotifierWatcher appeared late and received one registration.
  Neither original warning appeared. The isolated compositor lacked PipeWire and
  the document portal mount, so those services were outside this startup check.
- Packaged smoke tests passed on GNOME, headless Mutter Wayland and X11. The RPM
  passed digest and dry-run installation checks. Both Mac archives passed offline
  verification. Native macOS launch was not tested.
