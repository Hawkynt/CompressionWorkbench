# NILFS2 reference images

Volumes `mkfs.nilfs2` formatted and the Linux NILFS2 driver filled, checked in so the reader tests
run without Linux tools. `generate-in-vm.sh` documents how they were made; it is not a build input.

| File | What it is |
|------|------------|
| `tree.img.gz` | blocks of 4 KiB: a folder of 300 files with long names, some of them deleted again, an empty folder, hard, symbolic and long links; holes at the start, in the middle and at the end, a block far behind the others, a file in 301 pieces |
| `small.img.gz` | blocks of 1 KiB and 8,300 files, most of them deleted again: more inodes and blocks than one group counts, and higher trees |
| `snapshot.img.gz` | a snapshot of files that were changed and deleted afterwards |
| `cleaned.img.gz` | the cleaner moved what was live and freed the segments |
| `mounted.img.gz` | copied while mounted, after a checkpoint |
| `flushed.img.gz` | copied while mounted, after `fdatasync` wrote data that no checkpoint holds yet |
| `own.img.gz` | a volume `cwb create` made while its second superblock still lay in the last segment; Linux then deleted, changed and added files |
| `legacy.img.gz` | a volume this library made and edited before 2027, with its edits in a directory of its own; its manifest is what was stored |
| `*.manifest` | every entry as the kernel read it back: SHA-256 and length, `link` and target, or `dir`; then the path |

Made by `mkfs.nilfs2` from nilfs-utils 2.3.1 and filled by Linux 7.3.11 in a virtual machine.
Captured 2026-12-31. `small` expands to 33 554 432 bytes, `own` to 16 777 216, `legacy` to 16 777 539, the others to
25 165 824.
