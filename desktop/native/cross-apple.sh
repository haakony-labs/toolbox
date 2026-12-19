#!/usr/bin/env bash
set -euo pipefail
arch=$1
case "$arch" in
  arm64) cpu=aarch64 ;;
  x64) cpu=x86_64 ;;
  *) exit 1 ;;
esac
archive=dist/whisper-b5907-xcframework.zip
if [[ ! -f "$archive" ]]; then
  curl -fsSL --retry 2 -o "$archive" https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-b5907-xcframework.zip
fi
build=dist/cross-$arch/worker
dir=dist/speech-darwin-$arch
mkdir -p "$build" "$dir"
python3 native/apple-runtime.py "$arch" "$archive" "$build" "$dir"
zig c++ native/speech.cpp -I"$build" -target "$cpu-macos.13.3" -mcpu=baseline -std=c++17 \
  -O2 -Wl,-headerpad,0x1000 -DTOOLBOX_APPLE native/whisper.tbd -o "$dir/whisper-gpu"
