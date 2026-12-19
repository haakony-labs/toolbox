#!/usr/bin/env bash
# Run from desktop after npm run speech. No system libraries are installed.
set -euo pipefail
cd "$(dirname "$0")/.."
test "$(git -C dist/whisper.cpp rev-parse HEAD)" = 96ec4d9823e9d0211944172da35f9f29134af990
target="dist/speech-$(node -p 'process.platform + "-" + process.arch')"
test -x "$target/whisper-cli"
build_worker() {
  local build=$1 name=$2
  shift 2
  cmake -S native -B "$build" -DCMAKE_BUILD_TYPE=Release -DGGML_CCACHE=OFF "$@"
  cmake --build "$build" --config Release --target toolbox-speech -j 4
  install -m 755 "$build/toolbox-speech" "$target/$name"
}
if [[ $(uname) == Darwin ]]; then
  build_worker dist/compute-metal whisper-gpu -DGGML_METAL=ON -DWHISPER_COREML=ON -DWHISPER_COREML_ALLOW_FALLBACK=ON
  exit
fi
if [[ ${1:-all} != npu ]]; then
  build_worker dist/compute-vk whisper-gpu -DGGML_VULKAN=ON
fi
if [[ ${1:-all} == gpu || $(uname -m) != x86_64 ]]; then exit; fi

# The wheel is a pinned source of C++ headers and redistributable runtime
# libraries. Neither Python nor any Python package is needed at runtime.
ov="$PWD/dist/openvino-sdk"
wheel=openvino-2026.5.1-23908-cp315-cp315-manylinux_2_28_x86_64.whl
if [[ ! -f "dist/$wheel" ]]; then
  python3 -m pip download --dest dist --no-deps --only-binary=:all: --platform manylinux_2_28_x86_64 \
    --implementation cp --python-version 3.15 --abi cp315 openvino==2026.5.1
fi
echo "ee778c817e408d29066f42c3d2b2cb98d770e3d1b3e00dcfe20d9f6f71434431  dist/$wheel" | sha256sum --check -
unzip -oq "dist/$wheel" -d "$ov"
build_worker dist/compute-ov whisper-npu -DWHISPER_OPENVINO=ON -DOpenVINO_DIR="$ov/openvino/cmake"
cp "$ov"/openvino/libs/{libopenvino.so.*,libopenvino_intel_npu_plugin.so,libopenvino_ir_frontend.so.*,libtbb.so.12} "$target/"
cp "$ov"/openvino-*.dist-info/licenses/LICENSE "$target/openvino-LICENSE"
cp "$ov"/openvino-*.dist-info/licenses/licensing/*.txt "$target/"
