#!/usr/bin/env bash
# Prepare the matching macOS runtimes on Linux before npm run build -- darwin ARCH.
# Requires Zig 0.14.1, CMake, and Git.
set -euo pipefail
cd "$(dirname "$0")"
arch=${1:?Choose arm64 or x64}
case "$arch" in
  arm64) cpu=aarch64 ;;
  x64) cpu=x86_64 ;;
  *) echo "Unsupported architecture" >&2; exit 1 ;;
esac
zig=$(command -v zig)
test "$("$zig" version)" = 0.14.1
src=dist/whisper.cpp
mkdir -p dist
if [[ ! -d "$src/.git" ]]; then
  git clone --depth 1 --branch v1.9.6 https://github.com/ggml-org/whisper.cpp.git "$src"
fi
test "$(git -C "$src" rev-parse HEAD)" = 96ec4d9823e9d0211944172da35f9f29134af990
build="$PWD/dist/cross-$arch"
export ZIG_GLOBAL_CACHE_DIR="$PWD/dist/zig-cache" ZIG_LOCAL_CACHE_DIR="$build/zig-local"
# This target links static archives. Fail if CMake unexpectedly tries to rewrite a dylib.
mkdir -p "$build"
for exe in cc c++ ar ranlib; do
  opts=""
  if [[ "$exe" = cc || "$exe" = c++ ]]; then opts="-target $cpu-macos.13.0 -mcpu=baseline"; fi
  printf '#!/bin/bash\nexec "%s" %s %s "$@"\n' "$zig" "$exe" "$opts" > "$build/tool-$exe"
  chmod +x "$build/tool-$exe"
done
cmake -S "$src" -B "$build" -DCMAKE_SYSTEM_NAME=Darwin -DCMAKE_INSTALL_NAME_TOOL=/usr/bin/false -DCMAKE_SYSTEM_PROCESSOR="$cpu" \
  -DCMAKE_C_COMPILER="$build/tool-cc" -DCMAKE_CXX_COMPILER="$build/tool-c++" \
  -DCMAKE_AR="$build/tool-ar" -DCMAKE_RANLIB="$build/tool-ranlib" \
  -DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF \
  -DWHISPER_BUILD_TESTS=OFF -DGGML_NATIVE=OFF -DGGML_OPENMP=OFF -DGGML_METAL=OFF \
  -DGGML_ACCELERATE=OFF -DGGML_BLAS=OFF -DGGML_CCACHE=OFF -DGGML_AVX2=OFF -DGGML_FMA=OFF
cmake --build "$build" --target whisper-cli -j 5
dir="dist/speech-darwin-$arch"
mkdir -p "$dir"
install -m 755 "$build/bin/whisper-cli" "$dir/whisper-cli"
cp "$src/LICENSE" "$dir/whisper.cpp-LICENSE"
file "$dir/whisper-cli"
bash native/cross-apple.sh "$arch"
