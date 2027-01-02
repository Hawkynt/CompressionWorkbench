# QNX4 file system on disk

What a volume of QNX 4 (partition types 77 to 79) looks like, and what this library does with it. Implemented in
`Hawkynt.FileFormats.FileSystems/FileSystems/FileSystem.Qnx4`.

Sources: the structures in `linux/qnx4_fs.h` and the behaviour of the Linux `qnx4` driver (Linux 6.1, GPL: read for
this specification and run as an oracle, no code taken); volumes that the `dinit` and `fs-qnx4.so` of QNX 6.5.0 wrote
for this purpose, and the judgement of its `chkfsys`; the original volumes listed at the end. Everything the Linux
header does not say (`.inodes`, `.longfilenames`, `lost+found`, free records) was measured on those volumes.

## Volume

Blocks have 512 bytes, all numbers are little-endian. **Block numbers on disk count from 1**: number `n` is at
`(n - 1) * 512`. Number 1 is the boot block, number 2 the superblock. There is no magic number.

`dinit` lays a volume out without gaps:

| Number | Blocks | |
|---|---|---|
| 1 | 1 | boot block; may be empty |
| 2 | 1 | superblock |
| 3 | 1 for each 4,096 blocks | `.bitmap` |
| then | 8 | root folder |
| then | 16 | `.inodes` |
| then | 16 | folder `lost+found` |

## Inode record

64 bytes.

| At | Field |
|---|---|
| 0 | name, 16 bytes, filled with zeros; one of 16 bytes has no zero |
| 16 | length (32) |
| 20, 24 | first extent: block number, number of blocks (32 each) |
| 28 | block number of the first extent block, or 0 (32) |
| 32, 36, 40, 44 | times of creation, last change, last access, change of the inode (32 each) |
| 48 | number of extents (16); 0 for an empty file |
| 50, 52, 54, 56 | type and rights, owner, group, number of names (16 each) |
| 62 | type, 0 |
| 63 | status |

Status bits: `0x01` used, `0x02` changed (on files), `0x04` busy, `0x08` link record, `0x10` lies in `.inodes`, `0x20`
the volume was unmounted (root only). A record is live when `0x01` or `0x08` is set. Others keep the bytes they had.

A symbolic link is a file that holds its target.

## Extents

A file is the blocks of its extents, one after the other; there are no gaps. Further extents lie in a chain of
extent blocks:

| At | Field |
|---|---|
| 0, 4 | next and previous extent block, or 0 (32 each) |
| 8 | extents in this block, up to 60 (8 bit), then 3 zero bytes |
| 12 | sum of the blocks of these extents (32) |
| 16 | 60 extents of 8 bytes |
| 496 | `IamXblk`, 0 |
| 504 | copy of the first extent in the first extent block, zeros in the others |

## Superblock

Inode records: the root folder, named `/`, then `.inodes`, `.boot`, `.altboot` and `lost+found`, whose names are empty here.
The other three are free.

## Folders

A folder is a file of 64-byte records. QNX gives it 8 blocks at a time, 2 on small volumes, and its length counts whole blocks. A name of up
to 16 bytes has its inode right in the folder. Everything else is a link record:

| At | Field |
|---|---|
| 0 | name, 48 bytes |
| 48 | number of the block with the inode (32) |
| 52 | its record in that block, 0 to 7 |
| 53 | number of the block with the full name, or 0 (32) |
| 63 | status `0x08` |

Every folder starts with the link records `.` and `..`. Behind the name `.` stand `I`, 3, `QNX`, 0 and the number of blocks
the folder was made with. `..` names the inode of the folder above, or the record `.` in it. The root continues with
`.bitmap` (an inode) and link records for `.inodes`, `.boot`, `.altboot` and `lost+found` into the superblock. The one for
`lost+found` has the status `0x04` in place of `0x08`, so that no system shows it; a visible folder of that name may
exist beside it.

**QNX takes a record of 64 zeros for the end of the folder**: it neither lists nor finds what is behind it, and `chkfsys`
frees the blocks of those files. One byte that is not zero is enough to go on, wherever it is. So a removed record keeps its
name in QNX, `dinit` gives the free record 7 of the root the status `0x02`, and this library leaves the letter `x` in a
record it clears. Linux reads on behind such a record. Here a live record behind an empty one is damage.

The number of names of a folder is 2 and one for each folder in it; the root has one more for `lost+found`.

## .inodes

Holds inodes that have a name of more than 16 bytes, or had more than one name. Record 0 begins with
`IamTHE.inodeFILE` and the number of its first blocks, 16, at byte 18. Names are empty in the others. A second name moves an inode from its folder to
`.inodes`; it stays there when one name is left.

## Names over 48 bytes

Only on volumes that have a file `.longfilenames` in the root, as `dinit` of QNX 6 makes it. Each of its blocks holds one
name:

| At | Field |
|---|---|
| 0, 4 | block number and record of the folder entry (32, 8) |
| 5 | 1 when used |
| 6 | name, up to 505 bytes, and a zero |

The name in the folder is then the first 38 bytes, `~`, and the block number as 8 hexadecimal digits. Systems that
do not know `.longfilenames` show that one.

## .bitmap

One bit for each block, the lowest bit of the first byte for number 1; 1 is used. Its length times 8 is the number of blocks
of the volume; the bits behind that, up to the end of its last block, are 1. Blocks that are marked though nothing names
them are left alone here.

QNX 6.5 mounts a volume only when its partition is as large as the bitmap says, up to the rounding to 8 blocks, when the
bitmap starts at number 3 with just the blocks it needs, and the root folder follows it. Even the longer bitmap that
`dinit -S` writes is refused as corrupted. So a volume grows in place only up to the next multiple of 4,096 blocks.

## Judgement

There are no checksums. What is said twice is compared: blocks no two files may share, the number of names of a file, the
`.` of a folder, both directions of a long name, the sums and links of extent blocks. An inode in `.inodes` that is used needs a name. A file that does not agree is not
given out, and the volume not changed. A block that a file has and the bitmap calls free is marked by the next change.

## Volumes of earlier versions of this library

Until 2027 volumes were written with the root folder at block 2, without `.`, `..` and an inode file, and with a root
folder whose length was no multiple of 512. Linux read them, QNX refused them as corrupted. They are known by the
missing `.` in the root; the next change, defragmentation or wipe lays them out anew. They hold nothing but files in the root.

## Evidence

| Volume | Checked |
|---|---|
| i-Opener (Netpliance, about 2000), flash of 16 MB: three volumes with 9, 5 and 470 entries | every file has the length and the `cksum` that QNX 6.5 reads |
| live CD of QNX 6.5.0, `qnxbase.qfs`: 1,852 entries | against an independent reader |
| two volumes made and filled by QNX 6.5.0 (`Compression.Tests/Qnx4/ReferenceVectors`) | both |

Copies of them after random edits, and volumes created here, were mounted by QNX 6.5: same files, `chkfsys` finds the
bitmap equal, and what QNX then wrote to them left them sound. The Linux 6.1 driver agrees on the two volumes that
have short names only; on longer ones that kernel stops with a fault of its own (`detected buffer overflow`), on
volumes of QNX as well.
