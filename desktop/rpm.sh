#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
version=$(node -p 'require("./package.json").version')
arch=$(node -p 'process.arch')
npm run build -- linux "$arch"
cp haakony-toolbox.desktop app/generated/icon.png dist/
rpmbuild -bb --define "_topdir $PWD/dist/rpmbuild" --define "_sourcedir $PWD/dist" \
  --define "_rpmdir $PWD/dist" --define "_rpmfilename %%{NAME}-%%{VERSION}-%%{RELEASE}.%%{ARCH}.rpm" \
  --define "toolbox_version $version" --define "electron_arch $arch" haakony-toolbox.spec
