# System V and Xenix reference images

Checked in so the tests run without Linux tools. `generate-in-vm.sh`, `make-empty.py` and
`to-xenix.py` document how they were made; they are no build inputs.

| File | What it is |
|------|------------|
| `sysv-r4.img.gz` | System V for the 386, blocks of 1024 bytes; a block 70 MB behind the start of its file, where the third kind of pointer block is used |
| `sysv-r4-2k.img.gz` | the same with blocks of 2048 bytes |
| `sysv-r4-be.img.gz` | the same, big-endian, blocks of 1024 bytes |
| `sysv-r2.img.gz` | the superblock whose fields are packed, as on PC/IX |
| `xenix.img.gz` | `sysv-r4` with the superblock and the free list of Xenix: the Linux driver reads Xenix volumes, but damages them when it writes |
| `sysv-r4-512.img.gz` | blocks of 512 bytes; the driver damages these as well, so this library filled it and Linux read it |
| `sysv-earlier.img.gz`, `xenix-earlier.img.gz` | created, edited and defragmented by version 96041ae4 of this library, whose superblocks no other system understands |
| `*.manifest` | every entry as Linux read it: SHA-256 and length, `link` and target, `dir` or `node` (device or pipe); then the path |

The first five hold hard, symbolic and long links, an empty folder, two devices and a pipe, names
outside ASCII, deleted files, and holes at the start, in the middle and at the end of a file.

Filled and read by the `sysv` driver of Linux 6.1.176 (Debian `6.1.0-50-amd64`) in a virtual
machine. Captured 2027-01-02.
