# MINIX reference images

Volumes `mkfs.minix` formatted and the Linux MINIX driver filled, checked in so the reader tests
run without Linux tools. `generate-in-vm.sh` documents how they were made; it is not a build input.

| File | What it is |
|------|------------|
| `v1.img.gz` | version 1, names of 14 bytes; a file in 601 pieces, with pointers to pointers |
| `v1-30.img.gz` | version 1, names of 30 bytes |
| `v2.img.gz` | version 2, names of 14 bytes |
| `v2-30.img.gz` | version 2, names of 30 bytes; a block 100 MiB behind the start of its file, where the third kind of pointer block is used |
| `v3.img.gz` | version 3, 300 files in one folder, a name of 60 bytes; the same distant block |
| `v3-4k.img.gz` | version 3 with blocks of 4 KiB, as MINIX 3 makes them. `mkfs.minix` cannot, so the script writes the empty volume itself; Linux mounted and filled it |
| `mounted.img.gz` | version 2, copied while mounted |
| `*.manifest` | every entry as the kernel read it back: SHA-256 and length, `link` and target, `dir` or `node` (device or pipe); then the path |

Each holds hard, symbolic and long links, an empty folder, two devices and a pipe, names outside
ASCII, deleted files, and holes at the start, in the middle and at the end of a file.

Made by `mkfs.minix` from util-linux 2.42.4 and filled by Linux 7.3.11 in a virtual machine.
Captured 2027-01-01. Each expands to 6 291 456 bytes. `fsck.minix -f` finds no fault in any but
`v3-4k`, whose block size it does not know.
