#!/usr/bin/env bash
# Build a local CPU runtime, pinned to whisper.cpp v1.9.6. No model downloads.
set -euo pipefail
cd "$(dirname "$0")"
target="dist/speech-$(node -p 'process.platform + "-" + process.arch')"
mkdir -p "$target"
src=dist/whisper.cpp
if [[ ! -d "$src/.git" ]]; then
  git clone --depth 1 --branch v1.9.6 https://github.com/ggml-org/whisper.cpp.git "$src"
fi
test "$(git -C "$src" rev-parse HEAD)" = 96ec4d9823e9d0211944172da35f9f29134af990
cmake -S "$src" -B "$src/build" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF \
  -DWHISPER_BUILD_TESTS=OFF -DGGML_NATIVE=OFF -DGGML_OPENMP=OFF -DGGML_METAL=OFF
cmake --build "$src/build" --target whisper-cli --config Release -j 4
install -m 755 "$src/build/bin/whisper-cli" "$target/whisper-cli"
cp "$src/LICENSE" "$target/whisper.cpp-LICENSE"
