# btrfs reference images

Volumes whose files the Linux kernel's own btrfs driver wrote, checked in so the reader
tests run without Linux tools. `generate.sh` and `generate-in-vm.sh` document how they were
made; they are not build inputs.

## Compressed extents (`generate.sh`)

| File | What it is |
|------|------------|
| `btrfs-zlib.img.gz` | 128 MiB volume, files written with `compress-force=zlib` |
| `btrfs-lzo.img.gz` | the same tree written with `compress-force=lzo` |
| `btrfs-zstd.img.gz` | the same tree written with `compress-force=zstd` |
| `manifest.txt` | SHA-256, length and path of every file, as the kernel read them back from each image (the three agree) |
| `extents.txt` | `btrfs inspect-internal dump-tree -t fs` counts of file extents per compression type, per image |

The tree: `d/text.txt` (compressible text, 20 bytes of it rewritten in place at offset 5000
after a sync, so the copy-on-write path ran over an existing compressed extent), `small.txt`
(1 980 compressible bytes, small enough for an inline extent), `mixed.bin` (alternating compressible and incompressible 16 KiB runs),
`sparse.bin` (1 MiB: a hole with no extent item, 62 KiB of data at 512 KiB, a trailing
hole) and `prealloc.bin` (a 64 KiB preallocated extent).

Made by `mkfs.btrfs` from btrfs-progs 6.6.3 (defaults: NO_HOLES, 16 KiB nodes, 4 KiB
sectors) and filled through guestfish (libguestfs) on Ubuntu under WSL2, whose appliance
ran the distribution kernel's btrfs driver. Every image passed `btrfs check --readonly`.
Captured 2026-10-19; compressed with `gzip -9 -n`, each expands to 134 217 728 bytes.

## Subvolumes, checksums, several devices (`generate-in-vm.sh`)

| File | What it is |
|------|------------|
| `snapshots.img.gz` | written with `compress=zstd`: subvolumes inside each other, a writable and a read-only snapshot, a subvolume that was moved and one that was deleted; hard, symbolic and long links, an empty folder, a folder of 400 files; a file sharing extents with another, then partly rewritten and punched; preallocated space partly written; holes |
| `raid1.img.gz` | the first of two devices, data and trees on both |
| `raid0.img.gz` | the first of two devices, data striped, trees on both |
| `log.img.gz` | copied while mounted: `old.txt` is committed, `logged.txt` is only in the log |
| `xxhash.img.gz`, `sha256.img.gz`, `blake2.img.gz` | `mkfs.btrfs --csum` |
| `snapshots.manifest` | every entry of `snapshots`, as the kernel read it back: SHA-256 and length, `link` and target, or `dir`; then the path |
| `small.manifest` | the same for the tree on `raid1`, `raid0`, `xxhash`, `sha256` and `blake2` |

Made by `mkfs.btrfs` from btrfs-progs 7.3 and filled by Linux 7.3.9 in a virtual machine.
`btrfs check --readonly` accepts every image. Captured 2026-12-30; each expands to 134 217 728 bytes.
