# EROFS images for the reader tests

Made by `mkfs.erofs` (erofs-utils 1.9.4), then `gzip -9n`. `fsck.erofs` accepts all of them.
Each was made with `mkfs.erofs -T1700000000 -U00000000-0000-4000-8000-000000000001 --all-root <options> <image> <tree>`:

| File | Options | What it is for |
| --- | --- | --- |
| `attributes.erofs.gz` | none | attributes between an inode and its inline data, a hard link |
| `small-blocks.erofs.gz` | `-b1024 -E48bit` | a folder over several blocks, the 48-bit superblock |
| `chunks.erofs.gz` | `--chunksize=4096` | chunk-based files with 4-byte block numbers |
| `chunk-indexes.erofs.gz` | `--chunksize=4096 -E48bit` | chunk-based files with 8-byte entries |
| `lz4.erofs.gz` | `-zlz4 -C4096` | some files compressed |
| `folders-compressed.erofs.gz` | `-zlz4 --zD` | folders compressed as well |
| `metabox.erofs.gz` | `-zlz4 -m4096 --MZ` | inodes in the compressed metadata box |

The tree:

| Path | Contents |
| --- | --- |
| `attr.txt` | `attr data` and a line feed; attribute `user.note` = `some-value` |
| `attr-big.bin` | 9,000 bytes; attribute `user.note` = `x` |
| `block.bin` | 4,096 bytes |
| `folder` | attribute `user.note` = `on a folder` |
| `folder/plain.txt` | `plain` and a line feed |
| `folder/deep/five.bin`, `hard.bin` | 5,000 bytes, two names of one file |
| `hole.bin` | a hole of 65,536 bytes, then `end` |
| `link` | a symbolic link to `folder/plain.txt` |
| `many/a-rather-long-file-name-number-000.txt` to `-079.txt` | the number and a line feed |
| `zero.txt` | empty |

240 changed copies (cut, or one byte changed, half of those with the checksum made right again) were given to
`fsck.erofs --extract` and to `cwb extract`. Whatever `fsck.erofs` rejects, `cwb` rejects; where both accept, the files are equal
(one copy has a name that is not UTF-8, whose bad byte `cwb` writes as U+FFFD).
`cwb` also rejects images that end before the last block the superblock counts. `fsck.erofs` accepts those when the lost
part belongs to chunk-based files, and writes zeros.

Byte `i` of a `.bin` file is `i * 29 + i / 256`, modulo 256, except in `hole.bin`.
