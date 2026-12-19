#!/bin/bash
# Native build and GUI tests from a Mac checkout with Node 24, FFmpeg, CMake and Xcode tools.
set -euo pipefail
cd "$(dirname "$0")/.."
test "$(uname -s)" = Darwin
npm ci
npm test
npm run speech
npm run accelerators
npm run fixtures
npm run voices
npm run smoke
node_modules/.bin/electron test/interface.cjs
node_modules/.bin/electron test/devices.cjs
TOOLBOX_REPLAY=tiny node_modules/.bin/electron test/wattn.cjs
node_modules/.bin/electron test/practice.cjs
npm run live
npm run build
app="$PWD/dist/Haakony Toolbox-darwin-$(node -p process.arch)/Haakony Toolbox.app"
codesign --verify --deep --strict "$app"
"$app/Contents/MacOS/Haakony Toolbox" --smoke-test
