#!/bin/bash
# Builds the installers for this OS: the Whisper workers, the ONNX Runtime library for the speaker
# model, then `tauri build`.
#   Linux:   RPM, DEB and AppImage    (target/release/bundle/{rpm,deb,appimage})
#   macOS:   .app and DMG, ad-hoc signed unless APPLE_SIGNING_IDENTITY is set
#   Windows: NSIS installer
# Run from rust/ (Git Bash on Windows). Needs Node for the Tauri CLI and the ONNX Runtime
# download. The workers come from the same whisper.cpp as the tests; CI sets the compiler.
set -euo pipefail
cd "$(dirname "$0")/.."
triple=$(rustc -vV | sed -n 's/^host: //p')
exe=''
case "$triple" in *windows*) exe=.exe ;; esac
bin=app/package/bin
(cd ../desktop && node prepare.mjs)
mkdir -p "$bin" app/package/lib
rm -f "$bin"/* app/package/lib/*.*

# Shipped workers must run on any x86-64 PC from the last decade: AVX2 and FMA, no -march=native.
case "$triple" in
  x86_64-*-linux-*|x86_64-*-windows-*)
    export GGML_NATIVE=${GGML_NATIVE:-OFF} GGML_AVX=${GGML_AVX:-ON} GGML_AVX2=${GGML_AVX2:-ON} \
      GGML_FMA=${GGML_FMA:-ON} GGML_F16C=${GGML_F16C:-ON}
    ;;
esac

# The CPU worker everywhere; macOS's is the Metal one (every Mac on 14.6 has Metal). Linux and
# Windows add a Vulkan worker, kept apart so the CPU still works without a Vulkan loader.
case "$triple" in
  *apple*)
    cargo build --release -p toolbox-speech --features metal --bin toolbox-whisper
    cp "target/release/toolbox-whisper" "$bin/toolbox-whisper-$triple"
    ;;
  *)
    gpu_dir=target/gpu
    case "$triple" in *windows*) gpu_dir=C:/g ;; esac  # MAX_PATH in the Vulkan shader build
    cargo build --release -p toolbox-speech --features whisper --bin toolbox-whisper
    cargo build --release -p toolbox-speech --features vulkan --bin toolbox-whisper --target-dir "$gpu_dir"
    cp "target/release/toolbox-whisper$exe" "$bin/toolbox-whisper-$triple$exe"
    cp "$gpu_dir/release/toolbox-whisper$exe" "$bin/toolbox-whisper-gpu-$triple$exe"
    ;;
esac

# The NPU worker (Intel NPUs through OpenVINO) on x86-64 Linux and Windows. The OpenVINO runtime
# comes from its pinned pip wheel, which also carries the CMake files and import libraries the
# build needs; only the libraries for the NPU go into the package.
case "$triple" in x86_64-unknown-linux-gnu|x86_64-pc-windows-msvc) ov=$(tools/openvino.sh) ;; *) ov='' ;; esac
case "$triple" in
  *linux*) ov_libs="libopenvino.so.2651 libopenvino_c.so.2651 libopenvino_intel_npu_plugin.so libopenvino_ir_frontend.so.2651 libtbb.so.12" ;;
  *) ov_libs="openvino.dll openvino_c.dll openvino_intel_npu_plugin.dll openvino_intel_npu_compiler.dll
      openvino_intel_npu_compiler_loader.dll openvino_intel_npu_vm_runtime.dll openvino_ir_frontend.dll tbb12.dll" ;;
esac
if [ -n "$ov" ]; then
  npu_dir=target/npu
  case "$triple" in *windows*) npu_dir=C:/n ;; esac
  TOOLBOX_OPENVINO="$ov/openvino" CMAKE_PREFIX_PATH="$ov/openvino" WHISPER_OPENVINO=ON \
    cargo build --release -p toolbox-speech --features openvino --bin toolbox-whisper --target-dir "$npu_dir"
  cp "$npu_dir/release/toolbox-whisper$exe" "$bin/toolbox-whisper-npu-$triple$exe"
  mkdir -p app/package/lib/openvino
  rm -f app/package/lib/openvino/*
  for lib in $ov_libs; do cp "$ov/openvino/libs/$lib" app/package/lib/openvino/; done
  cp "$ov"/openvino-*.dist-info/licenses/LICENSE app/package/lib/openvino/openvino-LICENSE
fi

# ONNX Runtime from the onnxruntime-node release the Electron build and the speaker tests use.
ort=1.21.1
case "$triple" in
  x86_64-unknown-linux-gnu) ort_dir=linux/x64; ort_lib=libonnxruntime.so.1 ;;
  aarch64-unknown-linux-gnu) ort_dir=linux/arm64; ort_lib=libonnxruntime.so.1 ;;
  aarch64-apple-darwin) ort_dir=darwin/arm64; ort_lib=libonnxruntime.1.21.1.dylib ;;
  x86_64-apple-darwin) ort_dir=darwin/x64; ort_lib=libonnxruntime.1.21.1.dylib ;;
  x86_64-pc-windows-msvc) ort_dir=win32/x64; ort_lib=onnxruntime.dll ;;
  *) echo "No ONNX Runtime for $triple"; exit 1 ;;
esac
download=$(mktemp -d)
(cd "$download" && npm pack --silent "onnxruntime-node@$ort" >/dev/null && tar -xzf onnxruntime-node-$ort.tgz)
found=$(find "$download/package/bin" -path "*$ort_dir/*" -name "${ort_lib%%.1*}*" -type f | sort | head -1)
[ -n "$found" ] || { echo "ONNX Runtime library missing from onnxruntime-node $ort"; exit 1; }
case "$triple" in
  *linux*) cp "$found" app/package/lib/libonnxruntime.so ;;
  *apple*) cp "$found" app/package/lib/libonnxruntime.dylib ;;
  *windows*) cp "$found" app/package/lib/onnxruntime.dll ;;
esac
rm -rf "$download"

# The macOS bundle is signed ad hoc unless a real identity is given in APPLE_SIGNING_IDENTITY.
# The installer settings live apart from tauri.conf.json because tauri-build checks that the
# bundled files exist on every build, and they only exist after the steps above.
case "$triple" in
  *apple*) os=macos; export APPLE_SIGNING_IDENTITY=${APPLE_SIGNING_IDENTITY:--} ;;
  *windows*) os=windows ;;
  *) os=linux ;;
esac
# With the update signing key (TAURI_SIGNING_PRIVATE_KEY, a CI secret), the bundles get the
# signed update files the app's updater installs.
updater=()
if [ -n "${TAURI_SIGNING_PRIVATE_KEY:-}" ]; then
  updater=(--config '{"bundle":{"createUpdaterArtifacts":true}}')
fi
cd app
npx --yes @tauri-apps/cli@2.11.5 build --config "package.$os.json" ${updater[@]+"${updater[@]}"} "$@"
