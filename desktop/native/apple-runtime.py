"""Extract a matching slice of the official Whisper framework for Zig cross builds."""
from pathlib import Path
import hashlib
import struct
import sys
from zipfile import ZipFile

arch, archive, build, dest = sys.argv[1:]
if hashlib.sha256(Path(archive).read_bytes()).hexdigest() != '2482ad38f3c8f25a0521d284c9ad3e5838aaa812f57c936f32624b9b7b1bc36c':
    raise ValueError('Unexpected Whisper framework hash')
prefix = 'build-apple/whisper.xcframework/macos-arm64_x86_64/whisper.framework/Versions/A/'
with ZipFile(archive) as z:
    data = z.read(prefix + 'whisper')
    for name in z.namelist():
        if name.startswith(prefix + 'Headers/') and name.endswith('.h'):
            (Path(build) / Path(name).name).write_bytes(z.read(name))
magic, count = struct.unpack_from('>II', data)
assert magic == 0xcafebabe
for i in range(count):
    cpu, sub, start, size, align = struct.unpack_from('>IIIII', data, 8 + i * 20)
    if cpu == {'arm64': 0x0100000c, 'x64': 0x01000007}[arch]:
        lib = Path(dest) / 'libwhisper.dylib'
        lib.write_bytes(data[start:start+size])
        lib.chmod(0o755)
        break
else:
    raise ValueError('Missing architecture')
