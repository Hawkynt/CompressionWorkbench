#!/usr/bin/env python3
# to-xenix.py <System V volume> <Xenix volume>: gives a volume of System V with blocks of 1024 bytes the superblock and the
# free list of Xenix. Inodes, folders and files have the same form in both and are not touched. The sysv driver cannot fill
# a Xenix volume itself: it writes the time and the totals over the free list (docs/SYSV-ON-DISK.md), but it reads them right.
import struct, sys
b = bytearray(open(sys.argv[1], 'rb').read())
u16 = lambda at: struct.unpack_from('<H', b, at)[0]; u32 = lambda at: struct.unpack_from('<I', b, at)[0]
first, size, time = u16(512), u32(512 + 4), u32(512 + 420)
inodes = (first - 2) * 16
free, count, at = [], u16(512 + 8), 512 + 12  # the chain, as in the aligned layout
while count:
    numbers = [u32(at + i * 4) for i in range(count)]; free += [n for n in numbers if n]
    if not numbers[0]: break
    count, at = u16(numbers[0] * 1024), numbers[0] * 1024 + 4
empty = [i for i in range(3, inodes + 1) if not any(b[2048 + (i - 1) * 64:][:4])]
for n in free: b[n * 1024:n * 1024 + 1024] = bytes(1024)
b[512:1024] = bytes(512)
held = [0]
for n in sorted(free, reverse=True):
    if len(held) == 100:
        struct.pack_into('<H100I', b, n * 1024, 100, *held); held = []
    held.append(n)
s = bytearray(1024)
struct.pack_into('<HIH', s, 0, first, size, len(held)); struct.pack_into(f'<{len(held)}I', s, 8, *held)
few = empty[:100][::-1]; struct.pack_into(f'<H{len(few)}H', s, 408, len(few), *few)
struct.pack_into('<IIH', s, 614, time, len(free), len(empty)); s[644] = 0x46
struct.pack_into('<II', s, 1016, 0x2B5544, 2)
b[1024:2048] = s; open(sys.argv[2], 'wb').write(b)
