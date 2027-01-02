# System V file system on disk

What a volume of UNIX V7 (Seventh Edition), Coherent, System V (`s5`) or Xenix looks like, and what this
library does with it. Implemented in `Hawkynt.FileFormats.FileSystems/FileSystems/FileSystem.SysV`, for all four.

Sources: the published layouts of the superblock, inode and folder entry; the behaviour of the Linux
`sysv` driver (Linux 6.1, GPL: read for this specification and run as an oracle, no code taken); the `mkfs`
and `fsck` of Coherent, whose sources were published under the three-clause BSD licence in 2015 (read for this
specification, `fsck` built and run as an oracle, no code taken); and the original volumes listed at the end,
which settled every point where descriptions differ.

## Volume

Blocks have 512, 1024 or 2048 bytes, always 512 on V7 and Coherent. Block 0 is for booting, the inode table
starts at block 2, and `s_isize` is the number of the first block behind it, not the size of the table.

Numbers of System V and Xenix are little-endian on PCs and big-endian on other machines; the magic number tells
which. Coherent and V7 write them as a PDP-11 does, Coherent on PCs too: 16 bits little-endian, 32 bits as two
such halves with the high one first, the 24 bits of a block number in an inode as high, low, middle byte. V7 was
also carried to PCs with everything little-endian. It has no magic number: a volume is little-endian when its
superblock makes no sense in the order of a PDP-11, but does so in the other.

The volume starts at the beginning of the image, or behind the boot track of a diskette, at 9, 15 or 18 KiB.
All block numbers count from the start of the volume.

## Superblock

| Field | packed, at 512 | aligned, at 512 | Xenix, at 1024 |
|---|---|---|---|
| `s_isize` (16 bit): first data block | 0 | 0 | 0 |
| `s_fsize` (32): blocks of the volume | 2 | 4 | 2 |
| `s_nfree` (16), `s_free` (32 each) | 6, 8 (50) | 8, 12 (50) | 6, 8 (100) |
| `s_ninode` (16), `s_inode` (16 each, 100) | 208, 210 | 212, 216 | 408, 410 |
| four lock and state bytes | 410 | 416 | 610 |
| `s_time` (32) | 414 | 420 | 614 |
| `s_dinfo` (8 bytes) | 418 | 424 | 624 |
| `s_tfree` (32): free blocks | 426 | 432 | 618 |
| `s_tinode` (16): free inodes | 430 | 436 | 622 |
| `s_fname`, `s_fpack` (6 bytes each) | 432, 438 | 440, 446 | 632, 638 |
| state | `s_state` 500: `0xcb096f43` | `s_state` 500: `0x7c269d38 - s_time` | `s_clean` 644: `0x46` |
| magic number (32) | 504: `0xfd187e20` | 504: `0xfd187e20` | 1016: `0x002b5544` |
| `s_type` (32): 1, 2, 3 for 512, 1024, 2048 | 508 | 508 | 1020 |

The state shown is that of a volume that was unmounted. Nothing says which of the two System V layouts a
volume has: it is the aligned one when the time at 420 lies in 1980 or later, which cannot be so in a packed
one. System V for the 386 is aligned, in Release 3.2 as in Release 4; PC/IX is packed.

| Field | V7, at 512 | Coherent, at 512 |
|---|---|---|
| `s_isize` (16), `s_fsize` (32) | 0, 2 | 0, 2 |
| `s_nfree` (16), `s_free` (32 each) | 6, 8 (50) | 6, 8 (64) |
| `s_ninode` (16), `s_inode` (16 each, 100) | 208, 210 | 264, 266 |
| four lock and state bytes | 410 | 466 |
| `s_time` (32) | 414 | 470 |
| `s_tfree` (32), `s_tinode` (16) | 418, 422 | 474, 478 |
| interleave, two numbers (16 each) | 424, 426 | 480, 482 |
| `s_fname`, `s_fpack` (6 bytes each) | 428, 434 | 484, 490 |
| `s_unique` (32) | | 496 |

Neither has a state or a magic number. Linux takes a volume for Coherent by the names `noname` and `nopack`, or
`xxxxx ` and `xxxxx\n`, which `mkfs` writes unless told otherwise; original diskettes have names of their own. So
these names serve to recognise a volume here, and a volume that is opened as Coherent needs none of them.

V7 does not keep `s_tfree` and `s_tinode` up to date, so they are not compared there.

`s_nfree = 0xffff` marks the SCO variant with a bitmap instead of a free list, and a type of 16, 32 or 48 one
with long names. Both are read, and not changed.

Xenix volumes with 512-byte blocks are refused: the superblock would lie where the inode table starts, and no
such volume is known to us.

## Inode

64 bytes, counted from 1. Inode 1 belongs to bad blocks and has no name, inode 2 is the root folder.

| At | Field |
|---|---|
| 0, 2, 4, 6 | type and rights, number of names, owner, group (16 bit each) |
| 8 | length (32) |
| 12 | 13 block numbers of 3 bytes: ten of data, then one, two and three levels of pointer blocks |
| 51 | generation |
| 52, 56, 60 | times of access, change of content, change of inode (32 each) |

Pointer blocks hold 32-bit numbers. A number of 0 is a gap. An inode is free when type and number of names are
both 0. A device keeps its number in the first pointer; the other pointers of a device are not always cleared.

A folder holds entries of 16 bytes: inode (16 bit, 0 when unused) and a name of up to 14 bytes, filled with
zeros, without an encoding. It starts with `.` and `..`.

## Free blocks

`s_free` names free blocks, the last one first to be used. Entry 0 is a free block too, but one that holds the
next part of the list: the count at 0, and the numbers at 4 in the aligned layout, at 2 in the others. The list
ends where entry 0 is 0; on Coherent it ends with a part whose count is 0. Taking entry 0
first loads the part it holds; giving a block back while the list in the superblock is full first writes that
list into the block.

So free blocks are not all without content: clearing them cuts the list, and the rest of the free space is lost
until `fsck -s`.

`s_inode` names some free inodes. When it is used up, the table is searched. Original diskettes have inodes in
there that are in use, so that it is not trusted here.

## Judgement

There are no checksums. What is said twice is compared: blocks no two files may share, the free list, the number
of names, `.` and `..`. A file that does not agree is not given out. The free list alone may be wrong without
harm to any file, as on two of the original diskettes; it is then built anew by the next change.

A gap is doubtful when a block belongs to nothing at all, unless `s_tfree` counts that block as free.

The `mkfs` of Coherent gives the root folder one name more than it has, and its `fsck` expects that. Both counts
are accepted there.

## Volumes of earlier versions of this library

Until 2026 System V volumes were written with `s_isize`, `s_fsize`, `s_nfree` and `s_free` as in the packed
layout and everything behind 8 bytes too far back; Linux took most of them for aligned. They are known by the
pack name `v1` at 446 with no state at 500, Xenix volumes by having neither time nor totals. Their free list is
not trusted. The next change or wipe gives them a right superblock, the aligned one for System V.

Coherent volumes were written with a second superblock in the boot block, without time, totals and free list, and
with pointer blocks of 170 numbers of 3 bytes, so that no other system could read files over 5,120 bytes. They are
known by the names in the boot block and a time of 0. The next change or wipe lays them out anew; they hold
nothing but files, as folders were never written.

## Evidence

| Volume | Layout |
|---|---|
| Intel UNIX System V/386 Release 3.2, diskettes | aligned, 1024 |
| INTERACTIVE UNIX System V/386 Release 3.2 Version 4.1.1, diskettes | aligned, 1024 |
| AT&T UNIX System V Release 4.0 Version 2.1 and 3.0, diskettes | aligned, 512 and 1024 |
| IBM PC/IX 1.0, diskette | packed, 512 |
| SCO Xenix 86 2.1.0 and IBM PC Xenix 2.00, diskettes | Xenix, 1024 |
| SCO Xenix 386 2.3.4, hard disk of 100 MB | Xenix, 1024 |

| Coherent 4.0.1 and 4.2.10, installation diskettes; two driver diskettes | Coherent |
| UNIX Seventh Edition of 1979, RL02 disk of the SIMH kit | V7, order of a PDP-11 |

They are not redistributed. `Compression.Tests/SysV/ReferenceVectors` holds volumes made for the tests.

The Linux driver writes three kinds wrongly, so that it is an oracle for reading them only: on Xenix volumes with
1024-byte blocks it keeps time and totals 512 bytes too early, inside the free list, and on System V volumes
with 512-byte blocks it writes the numbers of free inodes over the end of the superblock. On Coherent volumes it
finds the superblock in block 1, and then reads the one in block 0, which is a boot block: no original diskette
mounts unless block 1 is copied there for the time. It also keeps the free inodes at the place of Xenix.
