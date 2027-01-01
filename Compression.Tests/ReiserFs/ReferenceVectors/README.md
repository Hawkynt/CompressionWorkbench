# ReiserFS reference images

Volumes `mkreiserfs` formatted and the Linux ReiserFS driver filled, checked in so the reader tests
run without Linux tools. `generate-in-vm.sh` documents how they were made; it is not a build input.

| File | What it is |
|------|------------|
| `tree.img.gz` | format 3.6, 300 files in one folder, a file in 301 pieces, tails of many lengths |
| `old.img.gz` | format 3.5, the one of Linux 2.2: short keys and records, names without padding |
| `converted.img.gz` | format 3.5, later mounted with `conv`: objects of both formats side by side |
| `tea.img.gz`, `rupasov.img.gz` | names sorted by the other two hashes |
| `blocks.img.gz` | mounted with `notail`: every file has blocks of its own |
| `small-blocks.img.gz`, `blocks-2k.img.gz` | blocks of 1 KiB and 2 KiB |
| `attributes.img.gz` | extended attributes, which Linux keeps in the hidden folder `.reiserfs_priv` |
| `journal.img.gz` | the machine was reset while the volume was mounted: the newest changes are in the log only, and a deleted file was still open |
| `*.manifest` | every entry as the kernel read it back: SHA-256 and length, `link` and target, `dir` or `node` (device or pipe); then the path |

Each holds hard, symbolic and long links, an empty folder, a device and a pipe, names outside
ASCII, deleted files, and holes at the start, in the middle and at the end of a file.

Made by `mkreiserfs` from reiserfsprogs 3.6.27 and filled by Linux 5.4.80 in a virtual machine; later
kernels refuse folders of format 3.5, and since 6.13 Linux has no ReiserFS. Captured 2027-01-01. Each
expands to 50 331 648 bytes. `reiserfsck --check` finds no fault in any; it writes the log of
`journal.img` to its places first, so give it a copy.

`generate-in-vm.sh <folder> check <image>...` lets the kernel read changed copies, then write to them and
delete from them. `reiserfsck` alone is not enough: it accepts trees on which the kernel panics at the
next write, namely those whose last two leaves would fit into one.
