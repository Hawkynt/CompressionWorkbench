# QNX4 reference images

Checked in so the tests run without QNX. `generate-on-qnx.sh` documents how they were made; it is no build input.

| File | What it is |
|------|------------|
| `qnx65.img.gz` | made with `dinit -hqN` and filled by QNX 6.5.0: hard and symbolic links, names of 16, 17, 47 and 48 bytes, an empty folder, two files in 70 pieces each (extent blocks), deleted files |
| `qnx65-names.img.gz` | the same system: 200 files with names of more than 16 bytes, whose inodes lie in an `.inodes` that had to grow, and folders with deleted names |
| `earlier.img.gz` | written by version 392e546f of this library, in the layout that QNX refuses |
| `*.manifest` | every entry: SHA-256 and length, `link` and target, or `dir`; then the path |

The length and the `cksum` of every file are the same for QNX, which read them back. The boot block is cleared,
because `dinit` puts the boot program of QNX there. All content was made for these images.

Captured 2027-01-02 with the live CD of QNX 6.5.0 in a virtual machine.
