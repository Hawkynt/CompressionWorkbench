# to-coherent.py <v7 image> <coherent image>: gives a volume of the Seventh Edition the superblock and the free list of Coherent;
# all else is the same in both. From docs/SYSV-ON-DISK.md.
import struct, sys
img = bytearray(open(sys.argv[1], 'rb').read())
def g16(at): return struct.unpack_from('<H', img, at)[0]
def g32(at): return g16(at) << 16 | g16(at + 2)
def p32(v): return v >> 16 | (v & 0xffff) << 16
first, blocks, count, at, free = g16(512), g32(514), g16(518), 520, []
inodes = img[512 + 208:512 + 410]; time, totals = img[512 + 414:512 + 418], img[512 + 418:512 + 424]
while count:   # every chunk from its end; the first entry holds the next one
    numbers = [g32(at + i * 4) for i in range(count)]; free += [n for n in reversed(numbers) if n]
    if not numbers[0]: break
    count, at = g16(numbers[0] * 512), numbers[0] * 512 + 2
chunk = []
for block in reversed(free):   # what the system takes first has to be given back last
    if len(chunk) in (0, 64):
        img[block * 512:block * 512 + 512] = struct.pack('<H%dI' % len(chunk), len(chunk), *map(p32, chunk)).ljust(512, b'\0'); chunk = []
    chunk.append(block)
img[512:1024] = (struct.pack('<HIH64I', first, p32(blocks), len(chunk), *map(p32, chunk), *[0] * (64 - len(chunk))) + inodes + bytes(4) + time + totals
                 + struct.pack('<HH', 1, 1) + b'nonamenopack').ljust(512, b'\0')
links = 1024 + 64 + 2; struct.pack_into('<H', img, links, g16(links) + 1)   # mkfs of Coherent counts one more for the root, and fsck wants it
open(sys.argv[2], 'wb').write(img)
