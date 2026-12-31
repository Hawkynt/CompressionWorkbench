# JFS reference images

Volumes `mkfs.jfs` formatted and the Linux JFS driver filled, checked in so the reader tests run
without Linux tools. `generate-in-vm.sh` documents how they were made; it is not a build input.

| File | What it is |
|------|------------|
| `tree.img.gz` | `mkfs.jfs` with its defaults, mounted with `iocharset=utf8`: a folder of 290 files with long names, an empty folder, hard, symbolic and long links; holes at the start, in the middle and at the end; a file in more pieces than its inode has room for; attributes in an inode and in blocks of their own; deleted files |
| `os2.img.gz` | a smaller tree in the format of OS/2 (`mkfs.jfs -O`): names ignore case and folders have no index |
| `bytes.img.gz` | a smaller tree mounted without `iocharset`: each byte of a name in UTF-8 is stored as a character of its own |
| `inodes.img.gz` | 4,300 files were made before `late`, most of them deleted afterwards: two inode allocation groups |
| `dirty.img.gz` | copied while mounted: the log was not replayed |
| `*.manifest` | every entry as the kernel read it back: SHA-256 and length, `link` and target, or `dir`; then the path |

Made by `mkfs.jfs` from jfsutils 1.1.15 and filled by Linux 7.3.11 in a virtual machine.
`jfs_fsck -n -f` accepts every image except `dirty`. Captured 2026-12-31; each expands to
25 165 824 bytes.
