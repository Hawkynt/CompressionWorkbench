# make-empty.py <image> <variant> <block size> <blocks> <inodes> <le|be>: an empty System V volume, from docs/SYSV-ON-DISK.md
import struct, sys, time
out, variant, bs, blocks, inodes, order = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5]), sys.argv[6]
E = '<' if order == 'le' else '>'; now = 1000000000
first = 2 + -(-inodes * 64 // bs); inodes = (first - 2) * bs // 64
img = bytearray(blocks * bs)
def p24(v): return v.to_bytes(3, 'little' if order == 'le' else 'big')
def inode(n, mode, links, size, zones, t=now):
    struct.pack_into(E + 'HHHHI39sBIII', img, 2 * bs + (n - 1) * 64, mode, links, 0, 0, size, b''.join(p24(z) for z in zones).ljust(39, b'\0'), 0, t, t, t)
inode(1, 0o100000, 1, 0, []); inode(2, 0o40755, 2, 32, [first])
struct.pack_into(E + 'H14sH14s', img, first * bs, 2, b'.', 2, b'..')
nic = 100 if variant == 'xenix' else 50; pad = 4 if variant == 'r4' else 2
chunk = [0]
for b in range(blocks - 1, first, -1):   # as the driver frees a block
    if len(chunk) == nic:
        struct.pack_into(E + 'H', img, b * bs, nic); struct.pack_into(E + '%dI' % nic, img, b * bs + pad, *chunk); chunk = []
    chunk.append(b)
free = blocks - first - 1; cache = list(range(min(inodes, 102), 2, -1))
if variant == 'xenix':
    sb = struct.pack(E + 'HIH100IH100H4xIIH4H6s6sB', first, blocks, len(chunk), *chunk, *[0] * (100 - len(chunk)), len(cache), *cache, *[0] * (100 - len(cache)), now, free, inodes - 2, 0, 0, 0, 0, b'xenix', b'ref', 0x46).ljust(1016, b'\0') + struct.pack(E + 'II', 0x2b5544, {1024: 2}[bs]); at = 1024
else:
    x = 'xx' if variant == 'r4' else ''
    state = (0x7c269d38 - now) & 0xffffffff if variant == 'r4' else 0xcb096f43
    sb = struct.pack(E + 'H' + x + 'IH' + x + '50IH' + x + '100H4xI4HIH' + x + '6s6s', first, blocks, len(chunk), *chunk, *[0] * (50 - len(chunk)), len(cache), *cache, *[0] * (100 - len(cache)), now, 0, 0, 0, 0, free, inodes - 2, b'sysv', b'ref').ljust(500, b'\0') + struct.pack(E + 'III', state, 0xfd187e20, {512: 1, 1024: 2, 2048: 3}[bs]); at = 512
img[at:at + len(sb)] = sb
open(out, 'wb').write(img)
