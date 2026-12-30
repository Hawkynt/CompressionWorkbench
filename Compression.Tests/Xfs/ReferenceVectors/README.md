# XFS images for the reader tests

Made by `mkfs.xfs` (xfsprogs 7.3.0), then `gzip -9n`. `xfs_repair -n` accepts all of them.
Each was made with `mkfs.xfs --unsupported -f -p <tree> -m uuid=00000000-0000-4000-8000-000000000001 <options> <image>`
in a file of the given size:

| File | Options and size | What it is for |
| --- | --- | --- |
| `v5.img.gz` | `-d agcount=2 -l size=8m`, 34M | the defaults: checksums, 64-bit extent counts, times past 2038 |
| `groups.img.gz` | `-m rmapbt=1 -d agcount=3 -l size=8m`, 60M | groups of 5,120 blocks, where a block number is not a count of blocks |
| `plain.img.gz` | `-m reflink=0,rmapbt=0,finobt=0,bigtime=0,inobtcount=0,metadir=0 -i sparse=0,nrext64=0,exchange=0,size=1024 -d agcount=2 -l size=8m`, 34M | version 5 without its later features |
| `bigfolders.img.gz` | `-d agcount=2 -l size=12m -n size=16384`, 48M | folder blocks of four blocks |
| `v4.img.gz` | `-m crc=0 -n ftype=0 -d agcount=2 -l size=8m -i size=256`, 33M | version 4: no checksums, no file types in folders |
| `v4types.img.gz` | `-m crc=0 -d agcount=2 -l size=8m -n ftype=1 -b size=512`, 33M | version 4 with file types, small blocks, deep extent trees |

The tree, all of it last changed at 1700000000:

| Path | Contents |
| --- | --- |
| `attr.txt` | `attr data` and a line feed; attribute `user.note` = `some-value` |
| `big.bin`, `block.bin` | 300,001 and 4,096 bytes |
| `empty` | an empty folder |
| `folder/plain.txt` | `plain` and a line feed |
| `folder/deep/five.bin`, `hard.bin` | 5,000 bytes, two names of one file |
| `hole-first.bin` | a hole of 65,536 bytes, then `end` |
| `hole-last.bin` | `start`, then a hole up to 70,000 bytes |
| `hole-only.bin` | a hole of 9,000 bytes |
| `link`, `link-60`, `link-200`, `link-1023` | symbolic links to `folder/plain.txt`, 60 times `t`, 200 times `u`, 1,023 times `v` |
| `many/a-rather-long-file-name-number-000.txt` to `-299.txt` | the number and a line feed |
| `runs.bin`, `scattered.bin` | every 8,192 bytes a number of four digits, 100 and 800 of them, holes between |
| `short.txt` | 100 times `s` |
| `zero.txt` | empty |

Byte `i` of a `.bin` file without holes is `i * 29 + i / 256`, modulo 256.
