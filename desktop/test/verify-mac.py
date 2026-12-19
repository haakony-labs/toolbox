"""Offline validation of both Linux-built Mac ZIPs. Use codesign on macOS for native checks."""
import hashlib
import json
import os
from pathlib import Path
import plistlib
import stat
import struct
from zipfile import ZipFile

VERSION = json.loads(Path('package.json').read_text())['version']
CONTENTS = 'Haakony Toolbox.app/Contents/'


def check_macho(blob, cpu, name, names):
    assert struct.unpack_from('<I', blob, 4)[0] == cpu, name
    pos, signature = 32, None
    for _ in range(struct.unpack_from('<I', blob, 16)[0]):
        cmd, size = struct.unpack_from('<II', blob, pos)
        if cmd == 0x1d:
            signature = struct.unpack_from('<I', blob, pos + 8)[0]
        if cmd == 12 and name.startswith(CONTENTS + 'Resources/'):
            dep = blob[pos + 24:pos + size].split(b'\0')[0].decode()
            if dep.startswith(('@loader_path/', '@rpath/')):
                assert os.path.join(os.path.dirname(name), dep.split('/', 1)[1]) in names, (name, dep)
            else:
                assert dep.startswith(('/usr/lib/', '/System/Library/')), dep
        pos += size
    assert signature, name
    cd = signature + struct.unpack_from('>I', blob, signature + 16)[0]
    magic, _, _, flags, offset, _, _, slots, limit, length, algorithm, _, pages = struct.unpack_from('>9I4B', blob, cd)
    assert magic == 0xfade0c02 and algorithm == 2 and limit == signature and flags & 2, name
    page = 1 << pages
    assert slots == (limit + page - 1) // page
    for k in range(slots):
        start = k * page
        digest = hashlib.sha256(blob[start:min(limit, start + page)]).digest()[:length]
        index = cd + offset + k * length
        assert digest == blob[index:index + length], name


for arch, cpu in [('arm64', 0x0100000c), ('x64', 0x01000007)]:
    with ZipFile(f'dist/haakony-toolbox-{VERSION}-darwin-{arch}.zip') as z:
        assert z.testzip() is None
        names = set(z.namelist())
        assert not any('Resources/assistant-' in name or name.endswith('/llama-completion') for name in names)
        info = plistlib.loads(z.read(CONTENTS + 'Info.plist'))
        assert info['CFBundleIdentifier'] == 'no.haakony.toolbox'
        assert info['CFBundleShortVersionString'] == VERSION
        assert all(info[key] for key in ('NSMicrophoneUsageDescription', 'NSAudioCaptureUsageDescription',
                                         'NSScreenCaptureUsageDescription', 'NSAppleEventsUsageDescription'))
        assert z.read(CONTENTS + 'Resources/app.asar') == (Path(os.environ.get('TOOLBOX_BUILD_DIR', 'dist')) / 'Haakony Toolbox-linux-x64/resources/app.asar').read_bytes()
        assert z.read('Test Toolbox.command') == Path('mac-check.command').read_bytes()
        for name in ('Test Toolbox.command', CONTENTS + 'MacOS/' + info['CFBundleExecutable'],
                     CONTENTS + 'Resources/speech-darwin-' + arch + '/whisper-cli',
                     CONTENTS + 'Resources/speech-darwin-' + arch + '/whisper-gpu'):
            assert z.getinfo(name).external_attr >> 16 & stat.S_IXUSR
        links = {e.filename: z.read(e).decode() for e in z.infolist() if stat.S_ISLNK(e.external_attr >> 16)}
        symlinks, binaries = 0, 0
        for entry in z.infolist():
            mode = entry.external_attr >> 16
            if stat.S_ISLNK(mode):
                dest = os.path.normpath(os.path.join(os.path.dirname(entry.filename), z.read(entry).decode()))
                # Apple frameworks often point to another symlink such as Versions/Current.
                for _ in range(len(links)):
                    link = next((link for link in links if dest == link or dest.startswith(link + '/')), None)
                    if not link:
                        break
                    dest = os.path.normpath(os.path.join(os.path.dirname(link), links[link]) + dest[len(link):])
                assert dest.startswith('Haakony Toolbox.app/') and (dest in names or dest + '/' in names), dest
                symlinks += 1
            elif mode & stat.S_IXUSR and not entry.is_dir():
                blob = z.read(entry)
                if blob[:4] == b'\xcf\xfa\xed\xfe':
                    check_macho(blob, cpu, entry.filename, names)
                    binaries += 1
        print(arch, binaries, 'Mach-O binaries and page hashes,', symlinks, 'symlinks, resource dependencies and ASAR passed')
