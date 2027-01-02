# make-empty.py <image> <variant> <block size> <blocks> <inodes> <le|be|pdp>: an empty volume, from docs/SYSV-ON-DISK.md
import struct, sys, time
out, variant, bs, blocks, inodes, order = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5]), sys.argv[6]
E = '>' if order == 'be' else '<'; now = 1000000000
def u32(v): return v >> 16 | (v & 0xffff) << 16 if order == 'pdp' else v   # the PDP-11 has the upper half first
first = 2 + -(-inodes * 64 // bs); inodes = (first - 2) * bs // 64
img = bytearray(blocks * bs)
def p24(v): return bytes((v >> 16, v & 255, v >> 8 & 255)) if order == 'pdp' else v.to_bytes(3, 'little' if order == 'le' else 'big')
def inode(n, mode, links, size, zones, t=now):
    struct.pack_into(E + 'HHHHI39sBIII', img, 2 * bs + (n - 1) * 64, mode, links, 0, 0, u32(size), b''.join(p24(z) for z in zones).ljust(39, b'\0'), 0, u32(t), u32(t), u32(t))
inode(1, 0o100000, 1, 0, []); inode(2, 0o40755, 2, 32, [first])
struct.pack_into(E + 'H14sH14s', img, first * bs, 2, b'.', 2, b'..')
nic = {'xenix': 100, 'coh': 64}.get(variant, 50); pad = 4 if variant == 'r4' else 2
chunk = [] if variant == 'coh' else [0]
for b in range(blocks - 1, first, -1):   # as the driver frees a block
    if len(chunk) in (nic, 0):
        struct.pack_into(E + 'H', img, b * bs, len(chunk)); struct.pack_into(E + '%dI' % len(chunk), img, b * bs + pad, *map(u32, chunk)); chunk = []
    chunk.append(b)
free = blocks - first - 1; cache = list(range(min(inodes, 102), 2, -1))
if variant == 'xenix':
    sb = struct.pack(E + 'HIH100IH100H4xIIH4H6s6sB', first, blocks, len(chunk), *chunk, *[0] * (100 - len(chunk)), len(cache), *cache, *[0] * (100 - len(cache)), now, free, inodes - 2, 0, 0, 0, 0, b'xenix', b'ref', 0x46).ljust(1016, b'\0') + struct.pack(E + 'II', 0x2b5544, {1024: 2}[bs]); at = 1024
elif variant in ('coh', 'v7'):
    sb = struct.pack(E + 'HIH%dIH100H4xIIHHH' % nic, first, u32(blocks), len(chunk), *map(u32, chunk), *[0] * (nic - len(chunk)), len(cache), *cache, *[0] * (100 - len(cache)), u32(now), u32(free), inodes - 2, 1, 1) + (b'nonamenopack' if variant == 'coh' else b''); at = 512
else:
    x = 'xx' if variant == 'r4' else ''
    state = (0x7c269d38 - now) & 0xffffffff if variant == 'r4' else 0xcb096f43
    sb = struct.pack(E + 'H' + x + 'IH' + x + '50IH' + x + '100H4xI4HIH' + x + '6s6s', first, blocks, len(chunk), *chunk, *[0] * (50 - len(chunk)), len(cache), *cache, *[0] * (100 - len(cache)), now, 0, 0, 0, 0, free, inodes - 2, b'sysv', b'ref').ljust(500, b'\0') + struct.pack(E + 'III', state, 0xfd187e20, {512: 1, 1024: 2, 2048: 3}[bs]); at = 512
img[at:at + len(sb)] = sb
open(out, 'wb').write(img)
