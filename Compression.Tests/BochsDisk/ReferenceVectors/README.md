# Bochs redolog images

Made by `bximage` from Bochs (commit `8bd1283f`, 2026-12-27, built for x86-64) from the raw disk
`BochsReferenceTests.GuestDisk` builds; the test compares with it.

| File | Made with | What it shows |
| --- | --- | --- |
| `bximage-growing.img.gz` | `bximage -func=convert -imgmode=growing -q guest.raw grow.img`, then `gzip -9n` | "Growing", version 2: 512 catalog entries, 3 extents in use, one of them with only two of its eight sectors marked |

`bximage` writes no version 1 any more; the tests turn the image into one. That header has no
field in front of the 64-bit disk size, so its place depends on the compiler: offset 84 from a
32-bit Bochs (and in QEMU), offset 88 from a 64-bit one. `bximage` built for x86-64 reads the
second and refuses the first; `qemu-img` does the opposite.

What `qemu-img convert -f bochs` 11.2.0 and `bximage -func=convert` made of changed copies, and what `test` says:

| Change | `qemu-img` | `bximage` | `test` |
| --- | --- | --- | --- |
| rubbish in a sector its bitmap does not mark | right disk | right disk | sound |
| cut inside the last extent, behind its last marked sector | right disk | right disk | damaged, `disk.raw` is right |
| cut behind the first extent, or inside the catalog or header | wrong disk, no error | error | damaged |
| an extent far past the end of the file | wrong disk, no error | error | damaged |
| two extents at the same place | wrong disk, no error | wrong disk, no error | damaged |
| catalog too small for the disk | refused | error | damaged |
| header size 1024 | wrong disk, no error | wrong disk, no error | damaged |
| bitmap size 0 | refused | wrong disk, no error | damaged |
| bitmap size 4294967295 | wrong disk, no error | error | damaged |
| bitmap too small for its extent | wrong disk, no error | wrong disk, no error | damaged |
| extent size 0 or 4097 | refused | crash or wrong disk | damaged |
| disk size over 63 bits | refused | error | damaged |
| disk size of 1000 bytes | cut to 512 bytes | error | damaged |
| another type or subtype | refused | read as a flat disk | damaged |
| version 3, subtype "Undoable" or "Volatile" | refused | read as a flat disk | not supported |
