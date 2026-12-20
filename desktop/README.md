# Haakony Toolbox 0.13 for Fedora and macOS

The desktop app includes Clipboard, Captures, local transcription and Settings.
Transcripts opens a single full-width editor. Whisper runs on this computer, with
optional local speaker recognition. No call text or audio goes to a model service.
This build shares the Windows artwork and leaves the original Windows project unchanged.

## Run the app

Builds are in `desktop/dist/`. No Node.js installation is required to use them.

- **Fedora** — Extract the Linux tarball into a new folder and run `./haakony-toolbox` there. Keep all the files
  together. For a system installation, run `sudo dnf install ./dist/haakony-toolbox-0.14.2-*.rpm` from
  `desktop/`. The local RPM is unsigned. Its launcher includes quick actions.
- **macOS 13 or later** — Unzip `darwin-arm64` for Apple silicon or `darwin-x64` for Intel and move **Haakony
  Toolbox.app** to Applications. Local builds are ad hoc signed and have no Apple notarization. macOS may
  require approval under **System Settings → Privacy & Security**. Grant microphone and screen recording
  access when using those features and restart the app if prompted. Run **Test Toolbox.command** beside
  the extracted app for a signature check, a temporary-profile launch and a prerecorded speech test.
  The speech check downloads a verified sample and a 78 MB Whisper model to a temporary folder.
- **Updating** — Quit the previous copy before launching a new build. Settings and snippets carry over.
  If you use login startup, keep the executable in a stable location.

## Clipboard and shortcuts

Enable history on the Clipboard page. Search recent copies and saved snippets, or use **Quick picker**.

| Key | Action |
| --- | --- |
| 1–9, 0 | Choose the first through tenth entry with an empty search |
| Up, Down, Enter | Navigate and choose an entry |
| Delete | Remove the selected copy with an empty search |
| Escape | Clear a search or dismiss the picker |

Settings has separate General, Shortcuts and Storage pages for startup, keyboard bindings and library folders.
You can override the folder separately for screenshots, recordings and transcripts. Changing a folder leaves
old files in place. Audio saved with a transcript stays alongside the text.
Global shortcuts are opt-in. The defaults use Ctrl+Alt on Fedora or Cmd+Option on Mac.

| Key | Action | Launcher command |
| --- | --- | --- |
| V | Quick picker | `haakony-toolbox --clipboard` |
| S | Screenshot | `haakony-toolbox --screenshot` |
| Shift+S | Screenshot after 3 seconds | `haakony-toolbox --screenshotDelay` |
| R | Start or stop recording | `haakony-toolbox --record` |
| T | Start or stop transcription | `haakony-toolbox --transcribe` |

Enable individual actions from the tray or the shortcut list. Use F13–F24 alone or a modifier plus
a letter, digit or function key. **Captures** shows the screenshot keys, or a **Turn on** button while
shortcuts are off. On GNOME Wayland the desktop asks once, in an Add Keyboard Shortcuts dialog, and you
can change them later in GNOME Settings under Apps. If registration fails, bind the launcher commands in desktop settings using the full path. On native Wayland, Toolbox uses OpenGL ES for
WebGPU by default. The window opens immediately while Toolbox waits up to ten seconds for a tray
host. On GNOME without tray support, use the launcher or run the same executable again to reopen a
background window. Use **Quit Toolbox** before switching builds.

- **Wayland** — Without extra permissions Toolbox may receive only the latest copy on focus. For background
  history enable history and use **Settings → Clipboard → Connect**. The XDG RemoteDesktop and Clipboard
  portals request keyboard and clipboard access for this session. Approve clipboard sharing in the system
  prompt. Toolbox requests no screen sharing for this session. Requires Python 3 with PyGObject and a
  supporting portal. Disconnect, disable history or quit to end access. Optional paste requires a separate
  toggle after connecting. Wayland cannot verify the destination window. Use manual paste for sensitive data.
- **Mac and X11** — Optional automatic paste checks focus after the quick picker closes. Mac requires
  Accessibility and Automation permission. X11 requires xdotool. Choose a centered picker or pointer placement.
- **Window switching** — On GNOME Wayland the desktop handles same-app switching. Try Alt and the key
  above Tab, adding Shift for reverse. The Shortcuts page can add or remove Alt+F6 and Shift+Alt+F6 in GNOME
  with your confirmation. Those bindings persist outside Toolbox. Other Wayland desktops use their own
  keyboard preferences. On X11 and macOS enable the Next and Previous window shortcuts to cycle through
  the active app, including minimized windows if selected. Repeat within a second to keep cycling. X11
  requires xprop and xdotool. Mac uses System Events and also supports the built-in Cmd and backtick shortcut.

**Snippets** use the Windows `snippets.json` structure. Type a path such as `Work / Mail` to create a nested
folder or choose an existing one. Use **New folder** and **Edit folder** to move or rename a branch.
Drag a snippet or folder onto a folder button to move it, or onto **All snippets** to return it to the root.
In the picker press Tab for folders, Right to enter and Left to go back. Typing searches all folders.
The editor supports `{date}`, `{time}`, `{datetime}`, `{clipboard}`, doubled
braces, and the format tokens `yyyy yy MM dd HH mm ss`. Automatic paste can move back up to 500 characters
to the first `{cursor}` marker. Manual copying removes the marker.

## Screenshots and recording

Select **Captures**. On Linux, **Screenshot** freezes every monitor as on Windows. Drag an area, even across
monitors, or click to take the whole monitor. Esc or right-click cancels. A magnifier and the selection size
show exact pixels. The first time, your desktop asks once whether Toolbox may take screenshots. Screenshots
also work while you record or transcribe. Every screenshot opens in an editor window of its own, as on
Windows, so you can keep several open.

- Turn on **Screenshot after 3 s**, or use Ctrl+Alt+Shift+S or the tray's **Take screenshot in 3 seconds**, to
  open a menu or hover over something before the screen freezes. Toolbox hides at once and waits three seconds.

- The overlay needs Python 3 with PyGObject and GTK 4 (`sudo dnf install python3-gobject-base gtk4`).
  Without them, or with **Use screen sharing**, Toolbox uses the screen-sharing picker instead.
- GNOME may not give the overlay keyboard focus until you click once. Dragging and right-click always work.
- Turn on **Select region** to drag over a frozen preview when recording, on a Mac or through screen sharing.
  On Wayland, screen sharing requires PipeWire and a working desktop portal.

- Use **V** to select, drag, recolor or resize a mark. Double-click a label to edit it. Delete removes a mark.
- **A** draws arrows, **R** boxes, **T** text, **N** numbered steps, **H** highlights, **B** blur and **C** crops.
  Shift snaps arrows to 45 degrees and draws square boxes. Use opaque **Redact** for sensitive information.
- Ctrl/Cmd+Z undoes edits, Ctrl/Cmd+Shift+Z redoes them, Ctrl/Cmd+C copies and Ctrl/Cmd+S saves.
  Use **Save as** for PNG or JPEG. Closing an editor window with an unsaved screenshot asks first, or
  saves a PNG when **Save PNG on editor close** is on. Quitting Toolbox closes the editor windows the same way.
- Choose 15, 30 or 60 fps and optional microphone and computer sound. Toolbox minimizes while recording.
  Restore the window to pause, resume, stop or discard. Discard moves the file to the trash after confirmation.
  A WebM file is written as you go. The system capture provider can override the pointer preference.
- Filter, preview, copy, reopen a PNG for editing, show files in the file manager or move them to the trash.
  Export WebM to MP4 or a GIF of the first minute. **Settings → Captures** enables automatic MP4 export
  alongside the original. Export requires FFmpeg with libx264 or libopenh264 for MP4 and AAC for audio.
  On Fedora try `sudo dnf install ffmpeg-free`. On macOS use `brew install ffmpeg`.

## Local transcription

1. In **Settings → Speech**, check that Whisper is ready. The 0.14.2 Fedora and Mac packages include
   [whisper.cpp](https://github.com/ggml-org/whisper.cpp) 1.9.6 and ONNX Runtime 1.21.1.
   Speech model weights are downloaded separately.
2. Choose a multilingual Whisper model or an existing GGML file. Start with Base for speed. Downloads
   use pinned Hugging Face revisions, sizes and SHA-256 hashes. **Best accuracy** adds a 1.08 GB Large v3
   model for finished phrases. Drafts keep using the selected model. CPU recognition can fall behind on
   larger models. Toolbox shows the queue and finishes pending phrases when you stop.
3. Choose a language or automatic detection. **Find devices** requests microphone permission to list inputs.
   Fedora computer sound uses the default output monitor through parec from pulseaudio-utils. On macOS
   14.2 or later, choose System output and approve the screen and system audio request. For transcription
   Toolbox stops the video track immediately. If loopback is unavailable select a virtual audio input.
4. **Tell speakers apart** downloads the 29 MB [WeSpeaker CAM++](https://huggingface.co/Wespeaker/wespeaker-voxceleb-campplus-LM)
   model. It clusters voices per input in memory for the session. The first microphone voice is Me.
   Other voices become Person 1, Person 2 and so on. Short replies may inherit the previous label.
   Simultaneous speech, noise and similar voices can cause errors. Without voice detection the two
   inputs are Me and Them. Matching text from both in the same phrase is deduplicated.
5. In **Transcripts** select one or both inputs. **Live drafts** update roughly every two seconds when
   the recognizer is free. A pause or eight seconds of continuous speech finalizes a phrase. Drafts
   are never saved or sent. Use **Latest** to resume following, **Copy line** for the line at the caret,
   or **Rename speaker** during the session to update old and future lines, including the live file.
6. Choose **Save text** or **Save audio** before starting. Audio saving enables text saving.
   The matching WebM/Opus audio appears beside the transcript for playback. Text and audio can be moved
   to the trash separately. Search transcripts by date, speaker or words in the transcript.
7. Each session, sample call, opened file or imported recording becomes a conversation in the list on the
   left, newest first. Nothing replaces the editor, so no confirmation is needed. Click a conversation to
   go back to it. Closing one with unsaved text asks first, and so does quitting. **New** during a live
   session starts the next conversation without stopping. **New conversation after a pause** in
   Settings → Speech does this when nobody has spoken for 30 seconds to 5 minutes (default 1 minute).

### Choose a GPU, CPU or NPU

Go to **Settings → Speech → Transcription hardware**. The same setting applies to live
speech, imported files, sample calls and the optional Large v3 pass. Recognition stays on
this computer. Speaker detection and desktop graphics have separate runtimes.

- **Automatic** chooses the first dedicated GPU, then integrated graphics, then CPU.
  Choose a specific GPU for more control. Fedora uses Vulkan and Mac uses Metal
  (macOS 13.3 or later for the cross-built accelerator). **Refresh devices** rescans
  the drivers. Where available, Toolbox saves the PCI address to handle changes in GPU order.
- **CPU only** runs whisper-cli with GPU off. **CPU threads** controls how many threads
  Whisper can use for CPU work, including when an accelerator is selected. Automatic uses
  half the available logical CPUs, rounded up and capped at 12.
- **Test device** runs eight seconds of bundled Norwegian speech with the selected model,
  displays the recognized text and measures the elapsed time including model loading.
  The first run can take longer. Accelerator workers keep each model loaded until the session ends.
  A test reports failure if the selected accelerator fails. A real session warns and retries on
  CPU for that model. The saved preference stays in place.
- **Intel NPU on Fedora x64** needs an Intel NPU driver with device access and matching
  [OpenVINO encoder files](https://github.com/ggml-org/whisper.cpp/blob/v1.9.6/README.md#openvino-support).
  Place both files beside the GGML model, for example `ggml-base-encoder-openvino.xml` and
  `ggml-base-encoder-openvino.bin` beside `ggml-base.bin`. Run **Test device** first to compile
  and cache the encoder under `encoder-cache` in the application profile. The decoder uses CPU.
- **Core ML on Apple silicon** requires the corresponding
  [compiled encoder](https://github.com/ggml-org/whisper.cpp/blob/v1.9.6/README.md#core-ml-support),
  such as `ggml-base-encoder.mlmodelc` beside `ggml-base.bin`. Core ML chooses the Neural Engine, GPU
  or CPU. Toolbox cannot force or confirm Neural Engine execution.

Accelerator packages include the software runtimes. NPU encoders are separate from regular
Whisper downloads. For a quantized model, omit the quantization suffix in the encoder name.
Click **Refresh devices** after adding files. Each model used with an NPU needs its own encoder.

### Transcribe a sample recording

Go to **Transcripts → Sample calls** and choose a recording. The four [audio-only exercises](app/samples/wattn/audio)
cover a spot-price bill, a cabin meter, a missing invoice and New Year renewal. Each has ten alternating turns
between two synthetic Norwegian voices, spaced about two to three seconds apart. Tick **Natural pace** for versions
with half-second pauses, as in a real call, which leave a slower model less time to catch up. The player sends only audio
already played to your live Whisper model in Norwegian. It infers the speaker from the stereo balance.
A multilingual model is required. Large v3 Turbo is a good starting point. Microphone and system capture
stay off. **Pause** stops playback while recognition catches up. **Stop sample** finishes the audio already heard.
Select **Save** if you want to keep a transcript. The new recordings have no accompanying scripts or transcripts.
The voices are ElevenLabs Eleven v4 voices. [samples/make-calls.py](samples/make-calls.py) regenerates the recordings,
the replay call and its transcript with the key in `desktop/.env`.

### Review a recording

Choose **Replay with a prepared transcript** to try playback without a model download.
The [prepared text](app/samples/wattn/transcript.txt) appears one phrase at a time.
Use the chapter buttons to pause at a particular topic, or **Full call** to see all
the text. Resuming playback returns to the timed view.

To compare models choose **Transcribe again**. For other short recordings choose **Open audio**.
Audio files up to 128 MB are decoded to mono in memory. Stop finishes the current phrase. Save the
result as text to keep it. Import leaves the source file where it is. Click a timestamp to play that part,
a speaker to rename them or **Edit** to correct the text. Reopening paired live recordings restores playback.

## HelpDesk link

Toolbox can stream calls to a separate HelpDesk server, which runs the assistant and shows the agent screen.
Toolbox only captures and transcribes.

1. In **Settings → HelpDesk**, enter the HelpDesk address (such as `helpdesk.example` or `192.168.1.10:8700`)
   and press **Connect**. Toolbox shows a code and opens HelpDesk in the browser, where you sign in and approve
   this PC. Toolbox then saves the key, learns your agent id and switches the link on. An admin can instead give
   you a key line from HelpDesk settings (`https://…/pair#hd_…`): paste it into the same field and press
   **Connect**. HTTPS is required except on this computer and private networks, which get a warning.
2. Pairing sends this PC's host name and the Toolbox version to HelpDesk, which shows them while you approve and
   names the key after the host. The key is encrypted with the OS keyring (Electron safeStorage) and never
   written to the settings file. Without a keyring, as with the Linux `basic_text` backend, it is kept in memory
   until you quit. When the key is revoked in HelpDesk the link stops and asks you to press **Connect** again.
3. **Phone device** in **Settings → Speech** picks a headset or USB phone. Its input is the agent, and its
   output is read through the PulseAudio/PipeWire monitor with parec as the caller. On macOS the microphone
   is the agent and computer sound is the caller.
4. While a call runs, the **HelpDesk** panel shows the link state, the call id, **Åpne i HelpDesk** to open the
   call in the default browser, and **Pause AI**. The chip reads HelpDesk: tilkoblet, kobler til,
   frakoblet or av. Transcription keeps working locally when the link is down.

What is sent, only while the switch is on: call start and end with language, channels and device name;
drafts (at most one a second per channel); final lines with speaker, times and text; speaker renames;
and Pause AI. Never sent: audio, the caller's number, API keys, or files. Each message has a per-call
sequence number. Unacknowledged messages, up to 5000 per call, are held in memory and resent after a
reconnect (1, 2, 5, 10, then every 30 seconds). An `auth` error stops reconnecting. The server may send
glossary terms, which are added to Whisper's prompt for the rest of the session.

The protocol is [app/helpdesk-protocol.schema.json](app/helpdesk-protocol.schema.json).
To try it without a server, run the fake server and connect Toolbox to `localhost:8710`. It approves the
pairing as soon as the browser opens its page:

```sh
node test/fake-helpdesk.cjs            # prints every message, acks it and serves /call/<id>
node test/fake-helpdesk.cjs --refuse   # answers hello with an auth error
node test/fake-helpdesk.cjs --no-ack   # never acks, to watch resending
node_modules/.bin/electron test/helpdesk-pair.cjs   # Connect, Cancel, key line and Forget, against the fake
```

`HELPDESK=192.168.1.10:8700 HELPDESK_ADMIN=<admin token>` runs `test/helpdesk-pair.cjs` against a real HelpDesk
instead. It creates the user `kari` there.

## Privacy and storage

- Clipboard monitoring starts off. Enabling includes the current clipboard. History holds 5–30 copies in
  memory, up to 16 MiB per entry, including optional PNG images and local file URLs. Files are restored as
  copies. Recognized private formats are skipped, but unmarked sensitive text can appear. Rapid changes
  between polls may be missed. Disabling history clears it.
- Settings and saved snippets persist in the app data folder. Open it from **Settings → Storage**.
  To move snippets from Windows, quit Toolbox and back up the existing file before replacing `snippets.json`.
  Downloaded models are stored in the `speech` subfolder.
- The library defaults to **Documents/Haakony Toolbox**. Changing folders changes which files appear and
  where new files go. Existing files stay in place. Your OS may sync the chosen folder. Video and saved
  meeting audio include the selected inputs. Let others know before recording.
- Audio goes to local recognition. Speaker vectors stay in memory and are discarded on stop. Audio is kept
  only if you enable saving. Each finalized phrase appears in the transcript as
  `[HH:MM:SS] Speaker: text`. With **Save text** enabled the app appends those lines
  to a local UTF-8 file during the session. Renaming a speaker rewrites the file.
  Nothing is forwarded unless the HelpDesk link is switched on. The app has no network listener.
- Linux screenshots go through the desktop's Screenshot portal, which saves the whole desktop as a PNG,
  usually in Pictures. Toolbox reads that file and deletes it at once. Only the area you pick reaches the
  editor, through a private temporary folder.
- An upgrade reads only current settings. The next preferences save drops obsolete fields.
  Previously stored service keys and unrelated model files are left untouched and unused.

## Build and test

Use Node.js 24, npm, CMake, Git, FFmpeg and a C++ compiler from `desktop/`.
The Fedora Vulkan build needs glslc, spirv-headers-devel, vulkan-headers and
vulkan-loader-devel. For OpenVINO, Python with pip and unzip extract the C++ SDK locally.
Use `npm run accelerators -- gpu` for Vulkan alone, or skip the accelerator step for CPU only.
Native Mac builds need the Xcode tools. Cross-building also uses Python 3 and curl.

```sh
ONNXRUNTIME_NODE_INSTALL_CUDA=skip npm ci
npm test
npm run speech
npm run accelerators
npm run smoke
npm run fixtures
npm run voices
npm run live
node_modules/.bin/electron test/interface.cjs
node_modules/.bin/electron test/devices.cjs
node_modules/.bin/electron test/wattn.cjs
node_modules/.bin/electron test/practice.cjs
node_modules/.bin/electron test/helpdesk.cjs
bash test/snip.sh
npm start
```

Smoke and UI tests require a graphical session. The speech test uses a temporary profile and simulated
microphone input. Fixtures download Tiny and WeSpeaker. The voice test also downloads a verified second
recording. Use `TOOLBOX_ACCURACY=1 npm run live` with a cached Large v3 Q5 model,
or `TOOLBOX_REPLAY=tiny node_modules/.bin/electron test/wattn.cjs` to test local audio import.
On Fedora use `dbus-run-session -- python3 test/portal.py` for simulated portal calls.
`test/snip.sh` runs the screenshot overlay in a throwaway headless GNOME session with two virtual
monitors, so nothing opens on your screens. It also approves the shortcuts in GNOME's dialog and presses
Ctrl+Alt+Shift+S. On a Mac
`bash test/mac.sh` builds native helpers and runs the full local suite.

```sh
npm run build                   # portable build for the host
npm run rpm                     # Fedora, requires rpm-build and tar
bash cross-mac.sh arm64         # Linux cross-build helper, needs Zig 0.14.1
npm run build -- darwin arm64   # Apple silicon
bash cross-mac.sh x64
npm run build -- darwin x64     # Intel Mac
```

A helper is included for its matching architecture when present. Otherwise Toolbox looks for
`whisper-cli` on PATH. Native Mac builds use codesign, verify the bundle and
archive with ditto. Cross-building on Linux needs [rcodesign](https://github.com/indygreg/apple-platform-rs)
and zip. Cross-built apps include the CPU runtime and a [pinned Apple framework](https://github.com/ggml-org/whisper.cpp/releases/tag/b5907) for Metal and Core ML. The Linux packager skips
Electron's optional embedded ASAR integrity digest. Test on macOS before distribution.

### Differences from Windows

The desktop build uses native desktop controls, local Whisper and WebM recording with optional MP4 export.
It does not provide the always-on-top Windows recording frame and bar, retroactive audio saving, or full Windows
shortcut behavior. Wayland does not tell apps where windows are, so the Linux screenshot overlay cannot capture
a window with one click. Drag around it instead. Capture permissions, pointer visibility, background clipboard access and
minimized-window restoration depend on the desktop and compositor.

See [test results and outstanding checks](TESTING.md) for what has been verified on each platform.
