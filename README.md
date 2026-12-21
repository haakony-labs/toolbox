# Haakony Toolbox

**Fedora and macOS** have a separate [desktop app](desktop/README.md) with Clipboard, Captures and
local transcription. The call assistant, downloads and shortcuts described below apply to the original Windows app.

A small Windows tray app that adds the things Windows should have had all along:

- **Switch between windows of the same app** with <kbd>Alt</kbd>+<kbd>|</kbd>, the way <kbd>Cmd</kbd>+<kbd>`</kbd> works on macOS.
- **Clipboard history and snippets**: your last 10 copies (text, images and files) one shortcut away, in the spirit of
  ArsClip, plus saved snippets in folders, with placeholders like the date or the clipboard.
- **Screenshots with annotations**: grab a region, window or screen, then add arrows, boxes, labels, numbered steps,
  highlights and blur so it looks professional.
- **Screen recording**: record a region, window or screen to MP4, with sound if you like, and turn it into a GIF.
- **Live transcription** of meetings and calls, on your own PC: your microphone and the computer's sound are written
  down with Whisper, running on the laptop's GPU or NPU, with each speaker labelled. Nothing is sent anywhere (unless
  you link it to HelpDesk, below).
- **Call assistant** for helpdesk calls (off until you turn it on): beside the live transcript it suggests likely fixes
  with steps, questions to ask next and notes for the ticket, optionally using your own help articles. It runs on the
  PC (Qwen3 4B), on your own Ollama server, or, if you choose, with Claude or OpenAI, which then get the call's text.
- **HelpDesk link** for support teams (off until you activate it): sends the text of the calls you transcribe to your
  team's HelpDesk server, which shows suggested answers, solutions and a chat. Audio is never sent.

It lives in the system tray. Double-click the icon to open the app window: your clipboard history and snippets, a
browser for your transcripts, your screenshots and recordings, and all the settings. Every window follows Windows'
light or dark app mode and your accent colour.

## Download

Get the latest version from the **[Releases page](https://github.com/haakony-labs/toolbox/releases/latest)**. There are
two files; both are the same app:

| File | Size | Needs |
| --- | --- | --- |
| `HaakonyToolbox-standalone.exe` | 57 MB | Nothing, .NET is built in. **Pick this if you're not sure.** |
| `HaakonyToolbox.exe` | 17 MB | The [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed |

Works on Windows 10 and 11.

## Install

1. Download one of the files above.
2. Put it somewhere permanent, for example `%LOCALAPPDATA%\Programs\Haakony Toolbox`. (Not your Downloads folder: the
   "Start with Windows" option remembers where the exe is.)
3. Run it. The blue icon appears in the tray. It may be hidden under the **^** arrow; drag it onto the taskbar to keep it
   visible.
4. To start it automatically, right-click the tray icon and tick **Start with Windows**.

The exe isn't code-signed, so Windows SmartScreen may warn the first time you run it. Choose **More info → Run anyway**.

**Updating:** right-click the tray icon, choose **Exit**, replace the exe with the new download, and run it again. Your
settings are kept.

**Upgrading from UnshitWindows** (the app's old name): exit the old one from its tray icon, then run Haakony Toolbox.
Your settings and **Start with Windows** are carried over automatically on first start. You can delete the old
`UnshitWindows.exe` afterwards.

### Building from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). From PowerShell:

```powershell
git clone https://github.com/haakony-labs/toolbox.git
cd toolbox
.\tools\publish.ps1 -Start
```

This builds a Release version, puts `HaakonyToolbox.exe` in `%LOCALAPPDATA%\Programs\Haakony Toolbox` and starts it. Add
`-SelfContained` for the standalone version, or `-OutDir 'D:\Tools\Haakony Toolbox'` to install elsewhere. Run it again
after pulling new code: it closes the running copy, replaces the exe and starts it again.

## Usage

### Same-app window switching

| Shortcut | What it does |
| --- | --- |
| <kbd>Alt</kbd>+<kbd>\|</kbd> | Switch to the next window of the app you're in |
| <kbd>Alt</kbd>+<kbd>Shift</kbd>+<kbd>\|</kbd> | Same, in the other direction |

- A **single tap** flips between the two most recently used windows of the app.
- **Hold Alt and keep tapping** to walk through all of its windows, most recent first. Release Alt to stay where you
  are.
- Minimized windows are included and are restored when you land on them (you can turn this off).
- Windows of other apps are never selected. If the app has only one window, nothing happens.

The default key is whichever key sits **above Tab** on your keyboard layout: <kbd>|</kbd> on Norwegian,
<kbd>`</kbd> on US English, and so on.

### Clipboard history

Copy as usual. Press <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>V</kbd> to open the picker next to the text cursor (or the
mouse pointer, in apps that don't report a cursor).

| In the picker | |
| --- | --- |
| <kbd>1</kbd>–<kbd>9</kbd>, <kbd>0</kbd> | Paste that entry (<kbd>0</kbd> is the tenth) |
| <kbd>↑</kbd> <kbd>↓</kbd> then <kbd>Enter</kbd>, or click | Paste the selected entry |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>V</kbd> again | Move the selection down |
| <kbd>Del</kbd> | Remove the entry from history |
| <kbd>Esc</kbd>, or click elsewhere | Close without pasting |

The picked entry is pasted into the window you were in and also becomes the current clipboard, so a plain
<kbd>Ctrl</kbd>+<kbd>V</kbd> pastes it again.

What gets kept:

- **Text** is kept as plain text, without formatting.
- **Images** (screenshots, copied pictures) are shown with a thumbnail.
- **Copied files** from Explorer can be pasted back into a folder.
- Copying something that's already in the list moves it to the top instead of adding a duplicate.
- Copies that the source app marks as private are **not recorded**. Password managers use this to keep passwords out of
  clipboard history.
- History is kept **in memory only**. Nothing is written to disk, and it is empty after a restart or when you exit.

### Snippets

Snippets are texts you paste again and again: a sign-off, an address, a template. They live in folders, and show up at
the bottom of the picker: press <kbd>Tab</kbd> (or click **Snippets**) to open them, <kbd>→</kbd>/<kbd>←</kbd> to open and
close folders, <kbd>Enter</kbd> to paste. **Typing in the picker searches** both the history and every snippet, by name
and text; <kbd>Esc</kbd> clears the search, and the digit shortcuts work again once it's empty.

Make and edit them on the **Clipboard** page of the app window: **New snippet**, **New folder**, drag snippets and folders
into other folders, or pick a copy in the history and choose **Save as snippet**. Changes are saved as you type, to
`%APPDATA%\Haakony Toolbox\snippets.json`. A few examples come with the app.

Placeholders are filled in when a snippet is pasted:

| Placeholder | Becomes |
| --- | --- |
| `{date}`, `{time}`, `{datetime}` | Now, in your regional format |
| `{date:yyyy-MM-dd}`, `{time:HH.mm}`… | Now, in the format you give ([.NET date format](https://learn.microsoft.com/dotnet/standard/base-types/custom-date-and-time-format-strings)) |
| `{clipboard}` | The text on the clipboard |
| `{cursor}` | Nothing; the text cursor ends up here after pasting |
| `{{` and `}}` | A literal `{` or `}` |

### Screenshots

Press <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>S</kbd>, or choose **Take screenshot** in the tray menu. The screen freezes
and dims, and a magnifier shows the exact pixel under the pointer.

| To capture | Do this |
| --- | --- |
| A region | Drag a rectangle (its size is shown as you drag) |
| A window | Hover it (it lights up) and click |
| The whole monitor | Press <kbd>Enter</kbd> |
| Cancel | <kbd>Esc</kbd> or right-click |

The screenshot then opens in the editor:

| Tool | Key | How |
| --- | --- | --- |
| Select | <kbd>V</kbd> | Click a mark to select it, drag to move it, <kbd>Del</kbd> removes it. Double-click a label to edit its text. |
| Arrow | <kbd>A</kbd> | Drag from tail to tip. Hold <kbd>Shift</kbd> to snap to 45°. |
| Box | <kbd>R</kbd> | Drag. Hold <kbd>Shift</kbd> for a square. |
| Text | <kbd>T</kbd> | Click and type. <kbd>Enter</kbd> finishes, <kbd>Shift</kbd>+<kbd>Enter</kbd> adds a line, <kbd>Esc</kbd> cancels. |
| Step | <kbd>N</kbd> | Click to drop the next number: 1, 2, 3… |
| Highlight | <kbd>H</kbd> | Drag over what you want to stand out. |
| Blur | <kbd>B</kbd> | Drag over anything you want to hide, like passwords, emails or names. |
| Crop | <kbd>C</kbd> | Drag the area to keep. |

- **Colour** (eight choices) and **Size** (thin, medium, thick) apply to new marks, and also restyle the selected one.
  Sizes scale with the monitor's display scaling, so marks look the same on any screen.
- Every shape gets a soft shadow so it stands out on light and dark backgrounds.
- <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes anything, crop included; <kbd>Ctrl</kbd>+<kbd>Y</kbd> redoes. Right-click cancels a
  shape you're in the middle of drawing.

When you're done:

| Key | What it does |
| --- | --- |
| <kbd>Ctrl</kbd>+<kbd>C</kbd> or **Copy** | Copy the finished picture to the clipboard |
| <kbd>Enter</kbd> | Copy and close |
| <kbd>Ctrl</kbd>+<kbd>S</kbd> or **Save** | Save as PNG or JPEG; the dialog remembers the last folder |
| <kbd>Esc</kbd> | Close |

Every screenshot is also **saved automatically** to `Pictures\Screenshots\Haakony Toolbox` when its editor closes, with
a name like `Screenshot 2026-11-30 14.05.09.png`. You can pick another folder or turn this off in Settings. Copied
screenshots also show up in the clipboard history.

Prefer the <kbd>Print Screen</kbd> key? Set it in Settings. Windows 11 sends Print Screen to its own Snipping Tool by
default; to stop that, turn off **Use the Print screen key to open screen capture** in Windows Settings → Accessibility →
Keyboard. Haakony Toolbox reminds you of this, with a link, if it's still on.

### Transcription

Press <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd> (or **Start transcription** in the tray menu) to start, and the same
shortcut or **Stop** to finish. A window shows the conversation as it happens, grouped by speaker:

```
(T) Them  00:00:02
    Good morning everyone.
    Let's go through the budget for the next quarter.

(M) Me  00:00:09
    Sounds good, I have the numbers here.
    and then I thought we could …        ← live draft, greyed
```

- **Live text**: while someone is still talking, a greyed draft of what they've said so far appears and grows every
  second or two; when they pause, the finished sentence replaces it. Finished sentences always come first, so drafts
  never delay the real text. Turn drafts off in Settings if the PC is busy (they cost extra work, more so on the NPU).
- **Easy to follow**: the transcript scrolls smoothly and follows new text while you're at the bottom. Scroll up to
  read back and it stays put, even as lines arrive, with a **Latest** button to jump back down. Right-click a line to
  copy it.

- **Who said what**: every sentence gets a voice fingerprint (WeSpeaker's speaker model), and sentences that sound
  like the same person get the same label: **Person 1**, **Person 2**, … for the people on a call, and **Me** for the
  first voice on your microphone (others in the room become Person *n* too). Click a name (or right-click a line →
  **Rename this speaker…**) to call them "Kari" instead; every line and the saved file follow. Short replies ("Ja.")
  are too short to fingerprint reliably, so they go to whoever spoke last; a new person is only started by a longer,
  clearly different sentence. It works well for clearly different voices; people talking over each other, or with very
  similar voices, can be mixed up. Turn **Tell speakers apart** off in Settings to just get **Me** (your microphone)
  and **Them** (everything the PC plays).
- **Echo**: if the mic also picks up the speakers, that echo is recognised and kept only once, as the other side's.
  Turn off computer sound in Settings to record the microphone only, for example for a conversation in the room.
- **Saved as you go**: every line is written straight to `Documents\Transcripts\Haakony Toolbox\Transcript
  2026-12-01 14.03.00.txt`, so nothing is lost if something crashes. **Copy all** puts the whole transcript on the
  clipboard; **Open file** opens it; **Show in folder** shows it (and the recording) in Explorer.
- **Save audio**: tick it in the window to also keep the conversation as `Transcript 2026-12-01 14.03.00.m4a` next to
  the transcript (your mic and the computer's sound mixed, about 14 MB an hour; the transcript's header names the file).
  The whole conversation is recorded in the background either way, so ticking it near the end still keeps everything
  from the start; if it's not ticked when you stop, the audio is deleted. To have it ticked from the start every time,
  turn on **Save the audio recording too** in Settings. While recording, the audio is kept in
  `%LOCALAPPDATA%\Haakony Toolbox\Recordings`.
- **On your PC only**: speech recognition is OpenAI's Whisper model, run with Intel's OpenVINO runtime. Audio never
  leaves the computer and nothing is stored except the text.
- **Languages**: Whisper detects the language by itself, leaning towards your Windows language. Left alone, Whisper
  guesses the language anew for every few seconds of speech and often guesses wrong on a so-so microphone (Norwegian
  coming out as Danish, Swedish or Icelandic-looking text). So each piece starts from a short sentence in your Windows
  language plus the previous line, which keeps it on the right language and spelling while English still comes out
  as English. If only one language will be spoken, choose it in Settings for the best result.

**Nothing is downloaded until you ask.** The speech runtime and model are too big for the exe, so the first time you
start a transcription (or choose **Download…** on the Transcription tab in Settings) the app asks to download them:

| Download | Size |
| --- | --- |
| Intel OpenVINO speech runtime | 254 MB (about 220 MB unpacked) |
| Whisper Large v3 Turbo (default, best for Norwegian) | 475 MB |
| Whisper Small / Base (faster, less accurate) | 245 MB / 81 MB |
| Speaker recognition: WeSpeaker CAM++ voice model + OpenVINO's ONNX reader | 29 MB + 2 MB |
| Best accuracy (optional): Whisper Large v3 for finished sentences | 1.5 GB |

Files come from Intel's download server, the official [OpenVINO models on Hugging Face](https://huggingface.co/OpenVINO)
and [WeSpeaker](https://huggingface.co/Wespeaker/wespeaker-voxceleb-campplus-LM) (Apache-2.0), are checked against
pinned SHA-256 checksums, and are kept in `%LOCALAPPDATA%\Haakony Toolbox\Speech`. The ONNX reader is a single file
from Intel's runtime archive; the app fetches just that file (about 2 MB) instead of the whole 254 MB archive. Settings
shows how much space everything uses and can remove a model or everything.

**GPU or NPU.** *Automatic* runs Whisper on the GPU, which is ready in seconds and transcribes a 10-second sentence in
well under a second on the laptop it was developed on (Intel Core 7 350). Choose **NPU** in Settings to run it on the NPU instead, which
uses less power. The first time a model runs on the NPU it has to be compiled for it: about 45 minutes for the big model
on the development laptop (recording works meanwhile; the text catches up once it's ready). That happens once. The
compiled copy is kept (about 2.7 GB), later starts take about 2 seconds, and a 10-second sentence takes about 1.3
seconds. From then on *Automatic* uses the NPU when a language is chosen in Settings. With **Detect automatically** it
stays on the GPU: the NPU version of Whisper can't take the leading sentence that keeps detection on track.

**Best accuracy (optional).** Turn on **Best accuracy** in Settings to have the full Whisper Large v3 write the finished
sentences, while the chosen model (Large v3 Turbo) keeps showing the live text. Turbo is Large v3 with most of its
decoder removed to make it fast; the full model is slower but generally more accurate, especially for languages like
Norwegian. It runs as a second engine on the GPU, side by side with the live one, so drafts keep flowing while a
sentence is finalised. It costs a 1.5 GB download (asked for when needed), more memory while transcribing, and finished
sentences can take a few seconds longer to appear. It always uses the GPU (or the CPU if you chose CPU): preparing a
model this size for the NPU would take hours, and the NPU can't take the leading sentence that keeps the language on
track. If it can't start, the live model writes the finished sentences too.

Recording other people? Let them know first; in many places it's required.

**Browsing transcripts.** The **Transcriptions** page of the app window lists every transcript, newest first, with its
length, speakers and first line. Search finds words in all of them (the matches are highlighted), and each one can be
read right there, opened, played back when its audio was saved, shown in Explorer, or moved to the Recycle Bin.

### Call assistant

For helpdesk calls. Turn on **Call assistant** in Settings, and the transcription window (<kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd>)
opens wider: the transcript on the left and, on the right, what the assistant makes of the call. It's asked again
after every finished sentence:

- **What we know**: the problem, when it started, what's affected and what has been tried.
- **Suggested fixes**, most likely first, each with why it fits what the caller said, steps to read out and **Copy steps**.
- **Ask next**: questions that would narrow the problem down.
- **Ticket notes** to copy into the ticket, shown at the top once the caller confirms it's solved.

Nothing it writes is saved. Where the language model runs is up to you (Settings → Call assistant):

| Choice | Where the call's text goes |
| --- | --- |
| **On this PC** (default): Qwen3 4B, run by the same Intel OpenVINO runtime as Whisper, on the GPU | Nowhere. A one-time 2.3 GB download, asked for when needed, pinned and checksum-verified like the Whisper models. |
| **Ollama**, on this PC or a server on your network | To that server. Ollama only listens to its own PC unless started with `OLLAMA_HOST=0.0.0.0`. |
| **Claude** (Anthropic), with your API key | To Anthropic, while the assistant is on. |
| **OpenAI**, with your API key | To OpenAI, while the assistant is on. |

Only the transcript text is sent, never the audio. The window says where it goes, and the **Assistant** switch at its top
stops all sending, for example while the caller gives personal details. API keys are kept in Windows Credential Manager,
not in the settings file. **Try it** in Settings sends a short made-up call to check the setup.

**Your help articles (optional).** Point Settings at a folder of your own `.md` and `.txt` articles. The sections that
best match the call (by shared words, BM25) go to the model with the transcript, so suggestions follow your routines.

### HelpDesk

For support teams with a HelpDesk server (the same link as in the Fedora and macOS Toolbox). Off until you turn on
**Activate HelpDesk features** on the **General** settings page; while it's off nothing is sent and the HelpDesk
settings are hidden. Turned on, a **HelpDesk** page appears:

1. Enter the HelpDesk address (`helpdesk.example` or `192.168.1.10:8700`) and press **Connect**. HelpDesk opens in the
   browser with a code: sign in there if asked and approve this PC. An admin can instead give you a key line from
   HelpDesk's settings to paste into the same field.
2. The key HelpDesk gives this PC is kept in Windows Credential Manager, not in the settings file. **Forget key**
   deletes it, and **Test connection** checks the saved address and key.
3. Under **Phone or headset**, pick the device you take calls with: its microphone is you (the agent) and what it plays
   is the caller. It sets the microphone and **Sound from** on the Transcription page.

From then on, every transcription (<kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd>) is also a call in HelpDesk. As people
talk, the live text and each finished sentence go to HelpDesk, with who said it; renaming a speaker renames them there
too. A bar in the transcription window shows whether HelpDesk is connected, **Open in HelpDesk** opens the call's page
with the suggested answers, solutions and chat, and **Pause AI** lets HelpDesk keep showing what's said without sending
it to its language model, for example while the caller gives personal details.

- **What is sent**: the call's text, the speakers' names, the spoken language setting and the names of the sound
  devices, and when pairing this PC's name and the app version. Never audio. **Send calls to HelpDesk** on the HelpDesk page stops it without forgetting the connection.
- **Encrypted**: the link uses `wss://` (TLS). Plain `ws://` is only allowed to this PC or an address on the local
  network, with a warning in Settings.
- **Nothing lost**: if the network drops, the link reconnects by itself and sends again whatever HelpDesk hadn't
  confirmed (up to 5,000 messages a call). It notices a silent drop within half a minute.
- **Better spelling**: HelpDesk sends the words it expects in calls (product names, places); they're added to Whisper's
  leading sentence so they come out spelled right.

### Screen recording

Press <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>R</kbd> (or **Record screen** in the tray menu, or **New recording** on the
Captures page). The screen freezes like for a screenshot: drag a region, click a window, or press <kbd>Enter</kbd> for the
whole monitor. Recording starts right away: a thin red frame marks the area, and a small bar next to it shows the time
with **Stop** and a discard button. Press the shortcut again or **Stop** to save. The frame and the bar never show up in
the video.

- Recordings are saved as MP4 (H.264, hardware-encoded when the PC can) to `Videos\Haakony Toolbox`, named by date.
- **Sound**: the computer's sound and/or your microphone (the one chosen for transcription), mixed, in AAC. Set them in
  Settings, along with the frame rate (15, 30 or 60 a second) and whether the mouse pointer is shown.
- **GIF**: on the Captures page, pick a recording and choose **Make GIF**. It keeps 10 frames a second, scales to at most
  800 pixels wide and takes the first minute; each frame only stores what changed, so screen recordings stay small.

### The app window

Double-click the tray icon, or choose **Open Haakony Toolbox**:

- **Clipboard**: the recent copies (copy one again, save it as a snippet, delete, clear) and the snippet editor.
- **Transcriptions**: the transcript browser, and **New transcription**.
- **Captures**: thumbnails of your auto-saved screenshots and your recordings and GIFs, with **New screenshot**,
  **New recording**, Open, Copy (a picture, or the files for pasting into a chat), **Make GIF**, Show in folder and
  Delete (to the Recycle Bin).
- **Settings**: a page per feature (below).

### Tray menu

Right-click the tray icon for:

- **Open Haakony Toolbox** (or double-click the icon, or launch the exe again while it's running)
- **Take screenshot**, **Record screen** / **Stop recording**, **Start transcription** / **Stop transcription**
- **Window switching** / **Clipboard history** / **Screen capture** / **Screen recording** / **Transcription**: turn each
  feature on or off. Turning clipboard history off also clears it.
- **Clear clipboard history**
- **Start with Windows**, **Settings…**
- **About Haakony Toolbox**
- **Exit** (finishes a running transcription or recording first)

### Settings

Settings are the last pages of the app window, one per feature, each with that feature's on/off switch, shortcuts and
options:

- **General**: start with Windows; reset all shortcuts to their defaults; open the settings folder.
- **Window switching**: shortcuts for next and previous window, and whether to include minimized windows.
- **Clipboard history**: shortcut; how many entries to keep (5–30); whether to keep images and copied files; where the
  picker appears; and whether picking an entry pastes it right away or only puts it on the clipboard.
- **Screenshots & recording**: screenshot shortcut, and whether to auto-save every screenshot and to which folder;
  recording shortcut, folder, microphone, computer sound, mouse pointer and frame rate.
- **Transcription**: shortcut; speech model (with its download status, **Download…** and **Remove**); spoken language;
  microphone; whether to record the computer's sound, and from which speakers or headset; GPU, NPU or CPU; transcript
  folder; whether to save the audio by default; and the space the speech files use, with **Remove all speech files**.
- **HelpDesk** (once activated on General): Connect, the key, Test connection, whether calls are sent, and the phone or
  headset calls go through.

To change a shortcut, click its box and press the keys you want. It needs at least one of Ctrl, Alt, Shift or Win
(except <kbd>Print Screen</kbd> and <kbd>F13</kbd>–<kbd>F24</kbd>, which work alone). <kbd>Backspace</kbd> clears it
(the action then has no shortcut).

**Save** takes effect immediately, and **Revert** undoes unsaved changes; closing the window with unsaved changes asks
first. If a shortcut is already used by Windows or another program, or two
actions share the same shortcut, the box is flagged with the reason and nothing is saved.

### Config file

Settings are stored in `%APPDATA%\Haakony Toolbox\config.json`. You can also edit it by hand while the app is closed:

```json
{
  "nextWindowHotkey": "Alt+OemPipe",
  "previousWindowHotkey": "Alt+Shift+OemPipe",
  "clipboardHotkey": "Ctrl+Shift+V",
  "windowSwitchingEnabled": true,
  "includeMinimizedWindows": true,
  "clipboardHistoryEnabled": true,
  "historySize": 10,
  "keepImages": true,
  "keepFiles": true,
  "popupPosition": "Caret",
  "pasteAfterPick": true,
  "captureHotkey": "Ctrl+Shift+S",
  "screenCaptureEnabled": true,
  "autoSaveCaptures": true,
  "captureFolder": "",
  "lastSaveFolder": "",
  "transcriptionHotkey": "Ctrl+Alt+T",
  "transcriptionEnabled": true,
  "speechModel": "large-v3-turbo",
  "speechLanguage": "auto",
  "speechDevice": "Auto",
  "microphoneId": "",
  "recordComputerAudio": true,
  "computerAudioId": "",
  "transcriptFolder": "",
  "saveRecordings": false,
  "liveDrafts": true,
  "speakerRecognition": true,
  "bestAccuracy": false,
  "helpDeskFeatures": false,
  "helpDeskEnabled": false,
  "helpDeskUrl": "",
  "helpDeskAgent": "",
  "helpDeskName": "",
  "recordingHotkey": "Ctrl+Alt+R",
  "screenRecordingEnabled": true,
  "recordingFolder": "",
  "recordMicrophone": false,
  "recordComputerSound": true,
  "recordingFps": 30,
  "recordCursor": true
}
```

`speechModel` is `large-v3-turbo`, `small` or `base`. `speechLanguage` is `auto` or a Whisper language code such as `no`
or `en`. `speechDevice` is `Auto`, `Npu`, `Gpu` or `Cpu`. An empty `microphoneId` means the Windows default microphone,
an empty `computerAudioId` the default speakers, and an empty `transcriptFolder` means
`Documents\Transcripts\Haakony Toolbox`. `helpDeskUrl`, `helpDeskAgent` and `helpDeskName` are set by **Connect**. An empty `recordingFolder` means
`Videos\Haakony Toolbox`, and `recordingFps` is 15, 30 or 60. Snippets are kept in their own file next to it,
`snippets.json`.

Shortcuts are modifiers (`Ctrl`, `Alt`, `Shift`, `Win`) plus one key name from .NET's
[`Keys`](https://learn.microsoft.com/dotnet/api/system.windows.forms.keys) enum, such as `V`, `F12`, `D1`, `OemPipe` or
`PrintScreen`. An empty string means no shortcut. `popupPosition` is `Caret` or `Mouse`. An empty `captureFolder` means
`Pictures\Screenshots\Haakony Toolbox`; environment variables like `%USERPROFILE%` work. Missing fields fall back to their
defaults. If the file can't be read, the app starts with defaults, shows a notification, and keeps the broken file as
`config.json.bak`.

## Known limitations

- Windows doesn't let a normal app control windows running as administrator (elevated terminals, Task Manager). It
  can't paste into them or restore them when they're minimized. Switching to a non-minimized elevated window still
  works. Run Haakony Toolbox as administrator if you need more.
- With the default shortcuts, <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>V</kbd> no longer reaches apps that use it for
  "paste as plain text" (Chrome, Teams), and <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>S</kbd> no longer reaches apps that
  use it for "Save As" (Office, browsers, editors). Pick other shortcuts in Settings if that matters to you.
- Win-key combinations Windows reserves for itself (<kbd>Win</kbd>+<kbd>V</kbd>, <kbd>Win</kbd>+<kbd>L</kbd>,
  <kbd>Win</kbd>+<kbd>Shift</kbd>+<kbd>S</kbd>, …) can't be used.
- Rich text formatting (HTML/RTF) isn't kept; entries from history paste as plain text.
- A minimized Store (UWP) app, such as Settings or Calculator, can't be matched to its app, so switching won't reach it
  from that app's other windows until it is restored.
- Clicking a window captures that area of the screen as it looked, including anything overlapping the window.
- Blur pixelates; the **Thick** size gives the biggest blocks. For really sensitive text (passwords, keys), crop it out
  instead, since pixelated text can sometimes be partly reconstructed.
- Speaker recognition labels each sentence as a whole: when two people talk in the same sentence (no pause between
  them) or over each other, it goes to one of them. Very similar voices can be merged into one person. In testing,
  two of Windows' own English voices (Hazel and Susan) were treated as the same person; they may well be built from
  the same voice.
- Saved audio is speech quality (16 kHz mono, the same sound the speech model hears), not music quality. With
  speakers instead of headphones the other side can be heard twice in it, once directly and once through the mic.
- Bluetooth headsets such as AirPods switch to their low-quality "headset" mode while their microphone is in use, so
  music and call audio sound worse until recording stops. The laptop's built-in microphone or a USB one avoids that.
- Transcription needs x64 Windows (the speech runtime has no ARM build). It uses Intel's OpenVINO, so the GPU and NPU
  options are for Intel graphics and NPUs with a recent driver; elsewhere it falls back to the slower CPU.
- Screen recordings have mono sound (the microphone and computer sound mixed). The recording bar and frame are left out
  of the video on Windows 10 version 2004 and later; on older versions they show up in it.
- A GIF covers at most the first minute of a recording, at 10 frames a second and up to 800 pixels wide. GIFs have 256
  colours per frame, so photos and gradients look grainier than in the MP4.
- Whisper sometimes invents a short line from noise; the most common ones ("Thank you.", "Takk for at du så på!") are
  filtered out.

## Uninstall

1. Right-click the tray icon, untick **Start with Windows**, then choose **Exit**.
2. Delete the exe (or the install folder, e.g. `%LOCALAPPDATA%\Programs\Haakony Toolbox`).
3. Optionally delete your settings (`%APPDATA%\Haakony Toolbox`), the speech files (`%LOCALAPPDATA%\Haakony Toolbox`,
   or **Remove all speech files** in Settings first), saved screenshots (`Pictures\Screenshots\Haakony Toolbox`),
   recordings (`Videos\Haakony Toolbox`) and transcripts (`Documents\Transcripts\Haakony Toolbox`). Your snippets are in
   the settings folder, as `snippets.json`.

## Development

```powershell
dotnet build             # build everything
dotnet test              # run the unit tests
dotnet run --project src/HaakonyToolbox
```

| Path | Contents |
| --- | --- |
| `src/HaakonyToolbox/TrayContext.cs` | Tray icon and menu; wires hotkeys, settings and features together |
| `src/HaakonyToolbox/Switching/` | Finding the app's windows and cycling through them |
| `src/HaakonyToolbox/App/` | The app window's Clipboard, Transcriptions and Captures pages |
| `src/HaakonyToolbox/Clips/` | Clipboard capture, history, snippets, the picker and pasting |
| `src/HaakonyToolbox/Capture/` | Screen grab, the selection overlay, the annotation editor and its shapes |
| `src/HaakonyToolbox/Recording/` | Screen recording (Media Foundation H.264/AAC), the recording bar, and the GIF encoder |
| `src/HaakonyToolbox/Transcription/` | Audio capture, speech chunking, the downloads, the speech worker process and the transcript window |
| `src/HaakonyToolbox/Settings/` | The app window with its settings pages, the page navigation and the shortcut capture box |
| `src/HaakonyToolbox/Ui/` | Theme (light/dark, accent colour, fonts) and the app's own buttons, switches, cards and menu renderer |
| `src/HaakonyToolbox/Config/` | Shortcut parsing and the JSON config file |
| `src/HaakonyToolbox/Native/` | Win32 interop |
| `tests/HaakonyToolbox.Tests/` | xUnit tests for the logic that doesn't need a desktop |
| `tools/publish.ps1` | Builds and installs a Release copy (`-SelfContained` for the standalone version) |
| `tools/make-icon.ps1` | Regenerates `app.ico` |

Only one copy runs at a time. Exit the tray copy before running a debug build, otherwise the debug build just opens the
tray copy's window and exits.
