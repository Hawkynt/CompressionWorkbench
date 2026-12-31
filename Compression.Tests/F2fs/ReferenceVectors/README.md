# F2FS reference images

Volumes written by the Linux kernel's own F2FS driver, checked in so the reader tests run
without Linux tools. `generate-in-vm.sh` documents how they were made; it is not a build input.

| File | What it is |
|------|------------|
| `tree.img.gz` | `mkfs.f2fs` with its defaults, filled over several checkpoints: files small enough for their inode, a folder of 290 files with long names, an empty folder, hard, symbolic and long links; holes, blocks reached through one and two levels of nodes, reserved and punched space, a file rewritten in part, deleted files |
| `attributes.img.gz` | a smaller tree with `extra_attr`, `inode_checksum`, `sb_checksum`, `inode_crtime`, `flexible_inline_xattr` (mounted with room for 40 words), `quota`, `project_quota`, `lost_found` and `casefold`; extended attributes in an inode and in a node of their own; a folder that ignores case |
| `compressed.img.gz` | the same three files packed with LZ4, zstd (clusters of 64 KiB, with checksums) and LZO: one that packs, one that does not, one with holes; each partly rewritten |
| `synced.img.gz` | copied while mounted: `old.txt` is in the checkpoint, `synced.txt` was only synced after it |
| `*.manifest` | every entry as the kernel read it back: SHA-256 and length, `link` and target, or `dir`; then the path |

Made by `mkfs.f2fs` from f2fs-tools 1.17.0 and filled by Linux 7.3.11 in a virtual machine.
`fsck.f2fs` accepts every image. Captured 2026-12-31; each expands to 67 108 864 bytes.
