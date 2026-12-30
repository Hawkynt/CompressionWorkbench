# ext2/3/4 images for the reader tests

Made by `mke2fs` (e2fsprogs 1.47.4), then `gzip -9n`. `e2fsck -fn` accepts all of them.
Each was made with `E2FSPROGS_FAKE_TIME=1700000000 mke2fs -F -d <tree> -U 00000000-0000-4000-8000-000000000001
-E root_owner=0:0,hash_seed=00000000-0000-4000-8000-000000000002 -b 1024 <options> <image> <size>`:

| File | Options and size | What it is for |
| --- | --- | --- |
| `ext2.img.gz` | `-t ext2 -N 400`, 2M | block maps, no checksums |
| `ext3.img.gz` | `-t ext3 -J size=1`, 4M | the same with a journal |
| `ext4.img.gz` | `-t ext4 -J size=1`, 4M | extent trees with an index block, metadata checksums |
| `indexed.img.gz` | `ext4.img` after `e2fsck -fyD` | a folder with a hash index |
| `inline.img.gz` | `-t ext4 -N 400 -O inline_data,^has_journal`, 2M | files, folders and links kept in inodes |
| `clusters.img.gz` | `-t ext4 -O bigalloc,^has_journal -C 2048`, 16M | group descriptors one block further on |
| `metagroups.img.gz` | `-t ext4 -g 256 -N 1024 -O meta_bg,^resize_inode,^has_journal`, 16M | group descriptors spread over the volume |
| `groupsums.img.gz` | `-t ext4 -N 400 -O ^metadata_csum,uninit_bg,^has_journal`, 2M | group descriptors with a crc16 |

The tree:

| Path | Contents |
| --- | --- |
| `attr.txt` | `attr data` and a line feed; attribute `user.note` = `some-value` |
| `big.bin`, `block.bin` | 300,001 and 4,096 bytes |
| `empty` | an empty folder |
| `folder/plain.txt` | `plain` and a line feed |
| `folder/deep/five.bin`, `hard.bin` | 5,000 bytes, two names of one file |
| `hole-first.bin` | a hole of 65,536 bytes, then `end` |
| `hole-last.bin` | `start`, then a hole up to 70,000 bytes (`mke2fs` records 1,024 in `inline.img`) |
| `hole-only.bin` | a hole of 9,000 bytes |
| `link`, `link-60`, `link-200` | symbolic links to `folder/plain.txt`, 60 times `t`, 200 times `u` |
| `many/a-rather-long-file-name-number-000.txt` to `-299.txt` | the number and a line feed |
| `runs.bin` | every 8,192 bytes a number of four digits, 100 of them, holes between |
| `short.txt` | 100 times `s` |
| `zero.txt` | empty |

Byte `i` of a `.bin` file without holes is `i * 29 + i / 256`, modulo 256.
