#!/bin/bash
# Run beside the extracted app on a Mac, or pass its absolute path.
set -euo pipefail
cd "$(dirname "$0")"
if [[ $(uname -s) != Darwin ]]; then echo 'Run this on macOS.' >&2; exit 1; fi
bundle=${1:-"$PWD/Haakony Toolbox.app"}
if [[ ! -d "$bundle" ]]; then bundle="/Applications/Haakony Toolbox.app"; fi
bundle=$(cd "$bundle" && pwd)
bin="$bundle/Contents/MacOS/Haakony Toolbox"
if [[ ! -x "$bin" ]]; then echo 'Extract the matching Mac ZIP first.' >&2; exit 1; fi
work=$(mktemp -d "${TMPDIR:-/tmp}/toolbox-check.XXXXXX")
echo "Testing $bundle on macOS $(sw_vers -productVersion) ($(uname -m))"
codesign --verify --deep --strict --verbose=2 "$bundle"
"$bin" --smoke-test 2>&1 | tee "$work/desktop.log"
grep -q 'Haakony Toolbox smoke test passed' "$work/desktop.log"
cd "$work"
echo "Downloading the pinned test recording and Tiny speech model (78 MB) to $work"
curl --fail --location --silent --show-error --retry 2 -o sample.wav \
  https://raw.githubusercontent.com/ggml-org/whisper.cpp/96ec4d9823e9d0211944172da35f9f29134af990/samples/jfk.wav
curl --fail --location --silent --show-error --retry 2 -o tiny.bin \
  https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-tiny.bin
shasum -a 256 -c <<'SUMS'
59dfb9a4acb36fe2a2affc14bacbee2920ff435cb13cc314a08c13f66ba7860e  sample.wav
be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21  tiny.bin
SUMS
"$bundle"/Contents/Resources/speech-darwin-*/whisper-cli -m tiny.bin -l en -np -nt -of /dev/null -f - <sample.wav | tee speech.log
grep -Eiq 'country|americans' speech.log
gpu=("$bundle"/Contents/Resources/speech-darwin-*/whisper-gpu)
if [[ -x "$gpu" ]]; then
  "$gpu" --list | tee devices.log
  key=$(awk -F '\t' '$1 == "gpu" || $1 == "integrated" {print $2; exit}' devices.log)
  if [[ -n "$key" ]]; then
    # The pinned sample is PCM16 mono with a 78-byte header.
    perl -0777 -ne 'my @s=unpack("s<*",substr($_,78)); print pack("Vf<*",scalar(@s),map { $_ / 32768 } @s)' sample.wav |
      "$gpu" tiny.bin en 4 "$key" | tee metal.log
    grep -Eiq 'country|americans' metal.log
  fi
fi
echo "Mac launch, UI, bundled runtimes and prerecorded speech passed. Logs in $work"
