#!/usr/bin/env python3
"""Publishes a rust-v<version> release from the installer artifacts, and the updater's manifest.

    release.py <artifacts folder> <tag> [commit]

The installers and their signed update files go on the release <tag>. latest.json, which the
app's updater reads (tauri.conf.json > plugins > updater > endpoints), goes on the rolling
"rust-updates" release. Rust releases are never marked latest: the repository's other apps
publish releases too. Needs gh with a token that may write contents."""
import json
import pathlib
import subprocess
import sys
from datetime import datetime, timezone

REPO = "haakony-labs/toolbox"
UPDATES = "rust-updates"


def gh(*args, check=True):
    return subprocess.run(["gh", *args], check=check, capture_output=True, text=True)


def main(folder, tag, commit=None):
    version = tag.removeprefix("rust-v")
    files = []
    for path in sorted(pathlib.Path(folder).rglob("*")):
        if path.is_file():
            # GitHub turns spaces in asset names into dots; name them plainly instead.
            plain = path.with_name(path.name.replace(" ", "-"))
            path.rename(plain)
            files.append(plain)
    names = {f.name: f for f in files}

    def entry(suffix, required=True):
        # The macOS update bundle is named after the app only, the rest carry the version.
        found = [n for n in names if n.endswith(suffix) and (version in n or suffix == ".app.tar.gz")]
        if not found and not required:
            return None
        if len(found) != 1:
            sys.exit(f"expected one {suffix} for {version}, found {found}")
        name = found[0]
        signature = names.get(name + ".sig")
        if not signature:
            sys.exit(f"{name} has no update signature: is TAURI_SIGNING_PRIVATE_KEY set?")
        url = f"https://github.com/{REPO}/releases/download/{tag}/{name}"
        return {"url": url, "signature": signature.read_text().strip()}

    windows = entry("-setup.exe")
    appimage = entry(".AppImage")
    platforms = {
        "windows-x86_64": windows,
        "windows-x86_64-nsis": windows,
        "linux-x86_64": appimage,
        "linux-x86_64-appimage": appimage,
        "linux-x86_64-deb": entry(".deb"),
        "linux-x86_64-rpm": entry(".rpm"),
        # The Mac build can be switched off in the workflow; the manifest then leaves macOS out.
        "darwin-aarch64": entry(".app.tar.gz", required=False),
    }
    platforms = {key: value for key, value in platforms.items() if value}
    manifest = {
        "version": version,
        "notes": f"Haakony Toolbox {version}",
        "pub_date": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "platforms": platforms,
    }
    latest = pathlib.Path(folder) / "latest.json"
    latest.write_text(json.dumps(manifest, indent=2) + "\n")

    notes = (f"Haakony Toolbox {version}, the Rust app for Windows, macOS and Linux.\n\n"
             "- Windows: the -setup.exe installer (unsigned: choose More info, then Run anyway).\n"
             + ("- macOS: the .dmg (unsigned: right-click the app and choose Open the first time).\n"
                if any(n.endswith(".dmg") for n in names) else "")
             + "- Fedora: the .rpm; Debian and Ubuntu: the .deb; other Linux: the .AppImage.\n\n"
             "Installed copies update themselves from here.")
    if gh("release", "view", tag, "--repo", REPO, check=False).returncode == 0:
        # Made on GitHub's release page: add the files and the notes to it.
        gh("release", "upload", tag, "--repo", REPO, "--clobber", *[str(f) for f in files])
        gh("release", "edit", tag, "--repo", REPO, "--title", f"Haakony Toolbox {version}", "--notes", notes)
    else:
        gh("release", "create", tag, "--repo", REPO, "--title", f"Haakony Toolbox {version}", "--notes", notes,
           "--latest=false", *(["--target", commit] if commit else []), *[str(f) for f in files])
    if gh("release", "view", UPDATES, "--repo", REPO, check=False).returncode != 0:
        gh("release", "create", UPDATES, "--repo", REPO, "--title", "Haakony Toolbox updates",
           "--notes", "The update manifest the Rust app reads. Download installers from the rust-v releases.",
           "--latest=false", "--prerelease")
    gh("release", "upload", UPDATES, "--repo", REPO, "--clobber", str(latest))
    print(json.dumps(manifest, indent=2))


if __name__ == "__main__":
    main(*sys.argv[1:4])
