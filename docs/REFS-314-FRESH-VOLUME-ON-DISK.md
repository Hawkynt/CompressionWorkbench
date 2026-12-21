# ReFS 3.14: a freshly formatted volume, on disk (measured, not yet made)

What Windows Server 2025 writes when it formats an empty 2 GiB disk with ReFS (4 KiB clusters,
`Format-Volume -FileSystem ReFS`), measured on the empty volume the `Foreign-OS oracles`
workflow captured (`refs-windows-edits.ps1`, variant `empty`) by reading it with this
repository's reader and comparing it with the ReFS 3.7 volume Windows Server 2022 formats
(`docs/REFS-FRESH-VOLUME-ON-DISK.md`). `RefsVolumeFormatter` does not make ReFS 3.14 volumes yet;
this page records what such a volume holds so it can be made from it.

## Geometry

| | ReFS 3.7, 1 GiB disk | ReFS 3.14, 2 GiB disk |
| --- | --- | --- |
| Clusters | 0x3C000 (15 containers of 0x4000) | 0x7C000 (31 containers) |
| Superblocks | 0x1E, last − 3, last − 2 | same |
| Checkpoints | 0x9BC, 0x7350 | 0x13F8, 0xEE34 |
| Log control blocks | 0x1C000, 0x1C001 | 0x8000, 0x8001 |
| Log data | 0xC000..0x1C000 | 0x10000..0x20000 |
| Page reference size | 0x68 | 0x30 |

The 2 GiB 3.14 volume orders its containers 2, 5, 0xA, 3, 6–9, 0xB, 0xC, 0xD, data, 4, as the
2 GiB 3.7 volume does.

## Boot sector

As on 3.7 but for the version bytes at 0x28 (03 0E 02 00), 0x66 at 0x2C (0x26 on 3.7), and eight
more bytes at 0x48 (an identifier).

## Superblock

As on 3.7, with the self-checksum descriptor 0x30 bytes long (0x7C), CRC32C (type 1).

## Checkpoint

The 3.7 header moved 4 bytes down, with more fields:

| Offset | 3.7 | 3.14 |
| --- | --- | --- |
| version | 0x54: 3, 7 | 0x50: 3, 0xE; again at 0x54 |
| self-checksum descriptor offset, length | 0x58: 0xD0, 0x68 | 0x58: 0xE8, 0x30 |
| clock, generation | 0x60, 0x68 | 0x60 (0x1C), 0x68 (0x17) |
| change number | 0x70 | 0x70 (0x100000011) |
| flags | 0x78: 2 | 0x78: 0x2682 (0x200: root offsets elsewhere) |
| used length | 0x88: 0x680 | 0x88: 0x388 |
| root count, offsets | 0x90: 13, 0x94: offsets | 0x90: 13, 0x94: 0xB0 (where the offsets are); 0x98: 0x38; 0xA4: 0x3A8, 0xA8: 0x48 (a 0x48-byte area holding its own length) |
| root references | 0x138, 0x68 apart | 0x118, 0x30 apart (four virtual addresses, checksum descriptor type 2 length 8, CRC64) |

## Log control block

The 3.7 block's fields from 0xA0 on moved: 0xA0: 0x40 (0x38), 0xA8/0xAC: 1/1, 0xB8: block
generation (0x17, 0x16), 0xC0/0xC8: the log area in 4 KiB blocks (0x10000, 0x20000), 0xD0/0xD8:
change number, 0xE0: the log GUID, 0xF0..0xFC: 2, 1, 1, generation (0x1B, 0x1A).

## Tables

- Object table rows are 0x50 bytes: [2, 0x18, 0x30, trailer offset 0x50, trailer length, change
  number at 0x18, the page reference (0x30 bytes) at 0x20, the directory counter at 0x50]. Two
  more objects than on 3.7: 0x30 (an empty table, page header count 2) and 0x40 (empty, count 6).
- The schema table's root holds its 30 rows (node end 0x3EC0 in a 16 KiB page); the rows differ
  from 3.7's.
- The container table has 31 rows; its header carries more words (0x88: 0x14000, 0x98: 4,
  0xD0: 1, 0xF0: 0x69780, 0xF4: 0x14, 0xF8: 0x258); a row's word at 0x28 is 0xFFFFFFFF.
- Allocator pages are 3.14 allocator pages (node flags 0x0E00, each row's upper index word its
  first cluster). The Small and Container Allocators are one page each; the Medium Allocator is a
  root (node flags 0x0F01) over two leaves (node flags 0x0400, seven rows each). A root node's word
  at +0x18 is its first key less one (0x23 for the Small Allocator's rows from 0x24, 0x1FFFF for the
  Container Allocator's from 0x20000; 0x27FFE for the Medium Allocator's root, whose first
  separator is 0x27FFF).
- In the Medium Allocator container 0xD is a bitmap row with flags 5 (as on 3.7), the next four
  data containers are bitmap rows with flags 9, and one free compact row (0x3C000 clusters)
  covers the rest; the header's 0xA8 is 0x1000 (0x500 on 3.7).
- The metadata directory (0x520) holds only its header row; the root directory and System Volume
  Information hold 3.14 directory records (0x1E8, 0x1C8 and 0x1F8 bytes). System Volume
  Information holds one file Windows wrote (WPSettings.dat).

## Not yet measured

The 64 KiB and integrity variants of the 3.14 volume (captured: `empty64k`, `emptyintegrity`),
the Medium Allocator's rule on other sizes, and what Windows Server 2025 needs of a 3.14 volume
it did not format itself.
