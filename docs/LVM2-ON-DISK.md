# LVM2 — on-disk notes

`Compression.Core/DiskImage/Lvm/` reads the logical volumes of a Linux LVM2 volume group from the
raw bytes of its physical volumes; `FileFormat.Lvm2` presents them as an archive, and
`PartitionedDiskLister` opens them inside partitioned disks. Read-only.

## Sources

- Label, PV header, metadata area and text grammar: lvm2 `lib/label/label.h`,
  `lib/format_text/layout.h`, `lib/format_text/format-text.c`, `lib/format_text/import_vsn1.c`,
  `lib/misc/crc.c`, `libdm/libdm-config.c` and the segment importers under `lib/striped`,
  `lib/mirror`, `lib/raid`, `lib/thin`, revision `0b58c33cdc51d26087a6e69c2f19ed660a43e989`
  (LGPL-2.1 without "or later", so read for the layout only: no code was taken from it).
- What device-mapper itself keeps on disk (RAID superblock, snapshot store, thin-pool metadata) is
  kernel format. Only field offsets and constants are recorded here; every one of them was
  measured on, and every layout below checked against, volumes Linux 7.3.11 wrote.

All integers are little-endian. A sector is 512 bytes.

## Oracle

lvm2 2.03.44 and Linux 7.3.11 in QEMU created three volume groups; each volume's content was
hashed through `/dev/mapper`, and the same hashes must come out of this reader without a kernel.
Script, images and hashes: `Compression.Tests/Lvm/ReferenceVectors/`.

## Label

In one of the first four sectors (lvm2 writes sector 1):

| Offset | Size | Field |
|---:|---:|---|
| 0 | 8 | `LABELONE` |
| 8 | 8 | number of this sector |
| 16 | 4 | CRC of bytes 20 to 511 |
| 20 | 4 | offset of the PV header from the start of the sector (32) |
| 24 | 8 | `LVM2 001` |

The CRC is the reflected CRC-32 polynomial `0xEDB88320` with initial value `0xF597A6CF` and no
final inversion. The metadata area header and the metadata text use the same one.

## PV header

| Offset | Size | Field |
|---:|---:|---|
| 0 | 32 | PV UUID, ASCII without the dashes the text prints |
| 32 | 8 | device size in bytes |
| 40 | 16 each | data areas (offset, size), ended by a zero pair |
| … | 16 each | metadata areas (offset, size), ended by a zero pair |

An extension (version, flags, boot loader areas) follows; nothing in it is needed for reading.

## Metadata area

A 512-byte header, then the text in a circular buffer:

| Offset | Size | Field |
|---:|---:|---|
| 0 | 4 | CRC of bytes 4 to 511 |
| 4 | 16 | ` LVM2 x[5A%r0N*>` (first byte is a space) |
| 20 | 4 | version, 1 |
| 24 | 8 | offset of this header on the device |
| 32 | 8 | size of the area, header included |
| 40 | 24 | committed text: offset from the header, size, CRC, flags |

Flag bit 0 marks the area as ignored. A text that runs past the end of the area continues at
offset 512. Every physical volume may carry up to two areas or none; the copy with the highest
`seqno` is current.

## Text

Sections `name { … }` and assignments `name = value`; values are integers, floats, strings
(`\"` and `\\` escaped) and arrays; `#` starts a comment. The volume group is the section that
holds `extent_size`.

- `physical_volumes`: `pv0 { id, pe_start, pe_count, … }`; `pe_start` in sectors.
- `logical_volumes`: `name { id, status, segment_count, segment1 { … } … }`.
- A segment maps `extent_count` extents from `start_extent`, by `type`:

| Type | Content |
|---|---|
| `striped` (and `linear`) | `stripes` = pairs of (PV or LV name, first extent); one stripe is a linear mapping; `stripe_size` in sectors |
| `mirror` | `mirrors`, pairs like `stripes`; the first is always current |
| `raid0`, `raid0_meta` | `raid0_lvs` or `raids`; striping |
| `raid1` | `raids`: metadata and data volume of each image |
| `raid4`, `raid5*`, `raid6*`, `raid10` | `raids`, `stripe_size` |
| `snapshot` | `origin`, `cow_store`, `chunk_size` |
| `thin-pool` | `metadata`, `pool`, `chunk_size` |
| `thin` | `thin_pool`, `device_id`, `external_origin` |
| `zero`, `error` | nothing |

Volumes without the `VISIBLE` status are parts of others. A snapshot is stored as a visible volume
`snapshotN` whose segment names the `cow_store`; users know it by the name of that store.

## RAID layouts

With *n* images, *d* data chunks per row, row *r* and data chunk *k* in the row:

| Type | Parity P | Q | Image of data chunk *k* |
|---|---|---|---|
| `raid4` | 0 | — | k+1 |
| `raid5_n` | n−1 | — | k |
| `raid5_la` | n−1 − r mod n | — | k, skipping P |
| `raid5_ra` | r mod n | — | k, skipping P |
| `raid5_ls`, `raid5` | n−1 − r mod n | — | (P+1+k) mod n |
| `raid5_rs` | r mod n | — | (P+1+k) mod n |
| `raid6_zr`, `raid6` | r mod n | (P+1) mod n | k, skipping P and Q |
| `raid6_nr` | n−1 − (r+1) mod n | (P+1) mod n | k, skipping P and Q |
| `raid6_nc` | n−1 − r mod n | (P−1) mod n | (P+1+k) mod n |
| `raid6_n_6` | n−2 | n−1 | k |
| `raid6_{la,ra,ls,rs}_6` | as `raid5_*` over n−1 images | n−1 | as `raid5_*` over n−1 images |

`raid10` is the md "near" layout: copy *j* of chunk *c* is position *c·copies + j*, on image
position mod n, row position / n.

The metadata volume of an image begins with a superblock:

| Offset | Size | Field |
|---:|---:|---|
| 0 | 4 | `DmRd` |
| 8 | 4 | number of images |
| 12 | 4 | position of this image |
| 16 | 8 | event counter |
| 24 | 8 | bit per failed image |
| 32 | 8 | sectors of this image already rebuilt, all ones when complete |
| 40 | 8 | sectors of the array already synchronised, all ones when complete |

The superblock with the highest event counter says which images failed. A failed image keeps old
sectors, so it is not read: `raid1` and `raid10` use another copy, `raid4/5/6` rebuild one missing
data chunk per row as the XOR of the others and P. An image on an absent disk is treated alike.
An image does not know that it failed itself: with every other image absent, its old content is
what there is, and what the kernel would show too.
P is not trusted while the array itself is not synchronised.

## Snapshot store

Chunk 0: `SnAp`, valid flag (4 bytes), version 1, chunk size in sectors. From chunk 1 on, metadata
chunks of 16-byte pairs (origin chunk, store chunk) alternate with the data chunks they describe:
metadata chunk *i* is chunk `1 + i·(pairs + 1)`. The list ends at the first pair whose store chunk
is 0. A chunk listed is read from the store, any other from the origin.

## Thin-pool metadata

4096-byte blocks. Superblock (block 0): magic 27022010 at 32, root of the data mapping tree at 320,
data block size in sectors at 336.

A tree node has flags at 4 (1 internal, 2 leaf), the entry count at 16, the slot count at 20 and the
value size at 24; keys (8 bytes per slot) start at 32 and the values follow the last slot. The first tree
maps device ids to the roots of a second one, which maps virtual blocks to `data block << 24 | time`.
A block without a mapping reads as zeros, or from the external origin where there is one.

## Not read

- `cache`, `writecache`, `integrity`, `vdo` and merging snapshots are refused with their type: their
  current content is spread over structures this reader does not interpret.
- `raid10_far`, `raid10_offset` and arrays in the middle of a reshape (`data_offset`).
- A volume that needs a disk which is not there. A group is completed with the other physical
  volumes in the same directory, or on other partitions of the same disk.
