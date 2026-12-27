#!/bin/bash
# make.sh [directory holding img2simg, ext2simg, simg2img]: rebuilds the vectors with AOSP's own tools and prints the hashes the tests hold.
# Needs python3 and mkfs.ext4; the large raw image is a sparse file of 4 GiB, its simg about 65 MiB.
set -e
out=$(cd "$(dirname "$0")" && pwd); tools=${1:+$(cd "$1" && pwd)/}
work=$(mktemp -d -p "${TMPDIR:-$HOME}"); trap 'rm -rf "$work"' EXIT; cd "$work"

# The same recipes as AndroidSparseTests: runs of 4 KiB blocks, then a partial last block. A data block is
# its 64-bit number, then words j * 0x01000193; a fill block repeats one word; a zero run is a hole in the file.
python3 - <<'PY'
import struct
words = struct.pack('<1024I', *(j * 0x01000193 & 0xFFFFFFFF for j in range(1024)))
def data(b): return struct.pack('<Q', b) + words[8:]
def write(name, runs, tail=b''):
    b = 0
    with open(name, 'wb') as f:
        for kind, count in runs:
            f.seek(b * 4096)
            for i in range(count if kind != 0 else 0):
                f.write(data(b + i) if kind is None else struct.pack('<I', kind) * 1024)
            b += count
        f.truncate(b * 4096)
        f.seek(b * 4096)
        f.write(tail)
write('small.raw', [(None, 3), (0, 5), (None, 1), (0xA5A5A5A5, 2), (0x04030201, 3), (0, 1), (None, 2)], data(17)[:1000])
write('zerotail.raw', [(0, 2)], bytes(100))
write('large.raw', [(None, 1), (0, 1048581), (None, 16387), (0xFFFFFFFF, 2), (None, 1)])
PY
for i in small zerotail large; do "${tools}img2simg" $i.raw $i.simg; done
"${tools}img2simg" small.raw small1024.simg 1024

# ext4: ext2simg skips the free blocks (DONT_CARE) and, with -c, ends in a CRC32 chunk
truncate -s 1M ext4.img
mkdir tree; echo 'sparse' > tree/a.txt
mkfs.ext4 -q -b 4096 -O ^has_journal -U 11111111-2222-3333-4444-555555555555 -d tree ext4.img
"${tools}ext2simg" -c ext4.img ext4.simg
"${tools}simg2img" ext4.simg ext4.raw
gzip -9nc ext4.simg > "$out/ext4.simg.gz"
sha256sum *.simg ext4.raw
