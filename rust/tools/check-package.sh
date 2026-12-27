#!/bin/bash
# Checks what tools/package.sh built: the workers, ONNX Runtime and helper files are inside the
# installers where the app looks for them (crate::resource, compute::worker_path).
# Run from rust/ after tools/package.sh.
set -euo pipefail
bundle=target/release/bundle
fail() { echo "package check failed: $*"; exit 1; }
need() { grep -qxF -- "$1" <<<"$2" || fail "missing $1"; }
case "$(uname -s)" in
  Linux)
    rpm=$(ls "$bundle"/rpm/*.rpm) && deb=$(ls "$bundle"/deb/*.deb) && ls "$bundle"/appimage/*.AppImage >/dev/null
    files=$(rpm -qlp "$rpm")
    for f in /usr/bin/haakony-toolbox /usr/bin/toolbox-whisper /usr/bin/toolbox-whisper-gpu \
      "/usr/lib/Haakony Toolbox/libonnxruntime.so" "/usr/lib/Haakony Toolbox/portal.py" /usr/bin/toolbox-whisper-npu \
      "/usr/lib/Haakony Toolbox/libopenvino.so.2651" "/usr/lib/Haakony Toolbox/libopenvino_intel_npu_plugin.so" \
      "/usr/lib/Haakony Toolbox/libtbb.so.12"; do need "$f" "$files"; done
    # The NPU worker finds OpenVINO in the package's lib folder and starts without an NPU.
    unpacked=$(mktemp -d)
    dpkg-deb -x "$deb" "$unpacked"
    "$unpacked/usr/bin/toolbox-whisper-npu" --list || fail "the NPU worker does not start"
    rm -rf "$unpacked"
    files=$(dpkg-deb -c "$deb" | sed -E 's/^([^ ]+ +){5}//; s|^\./||; s|^|/|')
    for f in /usr/bin/toolbox-whisper-gpu "/usr/lib/Haakony Toolbox/libonnxruntime.so"; do need "$f" "$files"; done
    # The AppImage doesn't use the computer's GStreamer: without these it plays no sound or video.
    for f in app coreelements playback matroska vpx opus wavparse audioconvert autodetect pulseaudio; do
      ls "$bundle"/appimage/*.AppDir/usr/lib/gstreamer-1.0/libgst$f.so >/dev/null || fail "the AppImage can't play media: libgst$f.so"
    done
    # The CPU worker must start on a PC without Vulkan.
    ! ldd target/release/toolbox-whisper | grep -q vulkan || fail "the CPU worker needs Vulkan"
    rpm -qp --recommends "$rpm" | grep -q ffmpeg-free || fail "RPM does not recommend ffmpeg-free"
    ;;
  Darwin)
    app=$(ls -d "$bundle"/macos/*.app) && ls "$bundle"/dmg/*.dmg >/dev/null
    for f in Contents/MacOS/haakony-toolbox Contents/MacOS/toolbox-whisper Contents/Resources/libonnxruntime.dylib; do
      [ -f "$app/$f" ] || fail "missing $f"
    done
    codesign --verify --deep --strict "$app" || fail "signature"
    plutil -extract NSMicrophoneUsageDescription raw "$app/Contents/Info.plist" >/dev/null || fail "no microphone text"
    [ "$(plutil -extract LSMinimumSystemVersion raw "$app/Contents/Info.plist")" = 14.6 ] || fail "minimum macOS"
    codesign -d --entitlements - "$app" 2>/dev/null | grep -q audio-input || fail "no audio-input entitlement"
    ;;
  MINGW*|MSYS*)
    ls "$bundle"/nsis/*.exe >/dev/null
    for f in toolbox-whisper.exe toolbox-whisper-gpu.exe toolbox-whisper-npu.exe onnxruntime.dll openvino.dll \
      openvino_intel_npu_plugin.dll tbb12.dll; do [ -f "target/release/$f" ] || fail "missing $f"; done
    # The NPU worker starts with the DLLs beside it, as installed, even without an NPU.
    target/release/toolbox-whisper-npu.exe --list || fail "the NPU worker does not start"
    ;;
esac
echo "package check passed"
