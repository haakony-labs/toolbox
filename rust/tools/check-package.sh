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
      "/usr/lib/Haakony Toolbox/libonnxruntime.so" "/usr/lib/Haakony Toolbox/portal.py"; do need "$f" "$files"; done
    files=$(dpkg-deb -c "$deb" | sed -E 's/^([^ ]+ +){5}//; s|^\./||; s|^|/|')
    for f in /usr/bin/toolbox-whisper-gpu "/usr/lib/Haakony Toolbox/libonnxruntime.so"; do need "$f" "$files"; done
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
    for f in toolbox-whisper.exe toolbox-whisper-gpu.exe onnxruntime.dll; do [ -f "target/release/$f" ] || fail "missing $f"; done
    ;;
esac
echo "package check passed"
