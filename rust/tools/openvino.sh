#!/bin/bash
# Fetches the pinned OpenVINO runtime for this PC (x86-64 Linux or Windows) from its pip wheel,
# unpacks it under target/, and prints the folder that holds libs/ and cmake/. The wheel carries
# the CMake files, headers and import libraries the NPU worker builds against; Python isn't needed
# at run time. Run from rust/.
set -euo pipefail
openvino=2026.5.1
case "$(rustc -vV | sed -n 's/^host: //p')" in
  x86_64-unknown-linux-gnu) platform=manylinux_2_28_x86_64
    sha=ee778c817e408d29066f42c3d2b2cb98d770e3d1b3e00dcfe20d9f6f71434431 ;;
  x86_64-pc-windows-msvc) platform=win_amd64
    sha=06546af15841186970f91d3f816b1dde4f3b0b58eb2d85f6030ff654316d69c2 ;;
  *) echo "No OpenVINO runtime for this platform" >&2; exit 1 ;;
esac
dir=$PWD/target/openvino-$openvino
command -v cygpath >/dev/null && dir=$(cygpath -m "$dir")  # native paths for CMake and rustc
# Checks for a runtime library, not just the folder: the CI cache can leave target/ pruned.
if ! compgen -G "$dir/openvino/libs/*openvino_c*" >/dev/null; then
  py=$(command -v python3 || command -v python)
  rm -rf "$dir" && mkdir -p "$dir"
  "$py" -m pip download --quiet --dest "$dir" --no-deps --only-binary=:all: --platform "$platform" \
    --implementation cp --python-version 3.15 --abi cp315 "openvino==$openvino" >&2
  wheel=$(ls "$dir"/openvino-*.whl)
  echo "$sha  $wheel" | sha256sum --check - >&2
  (cd "$dir" && "$py" -m zipfile -e "$wheel" .)
fi
echo "$dir"
