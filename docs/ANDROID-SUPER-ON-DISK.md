# Android logical partitions (super.img) on disk

Since Android 10 the `system`, `vendor`, `product`, ... partitions live inside one physical partition named
`super`. Our code is converted from AOSP `liblp` (Apache-2.0; attribution in
`Hawkynt.FileFormats.FileSystems/FileFormats/FileFormat.AndroidSuper/THIRD-PARTY-NOTICE.liblp.txt`), whose
`metadata_format.h` is the normative text. `lpmake`, `lpadd`, `lpunpack` (android-tools 37.0.1) and 7-Zip 26.06
are the oracles.

All integers are little-endian. A sector is 512 bytes, always.

## Layout

| Offset | Size | Content |
| --- | --- | --- |
| 0 | 4096 | zeros |
| 4096 | 4096 | geometry |
| 8192 | 4096 | geometry, copy |
| 12288 | *max* × *slots* | metadata of slot 0, 1, ... |
| 12288 + *max* × *slots* | *max* × *slots* | metadata of slot 0, 1, ..., copy |
| first logical sector | | partition contents |

`super_empty.img`, which carries partition definitions but no contents, is the geometry at offset 0 and one
metadata copy at offset 4096, and nothing else.

A copy is read only when the original fails its checks.

## Geometry (52 bytes)

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | magic `0x616C4467` (`gDla` in the file) |
| 4 | 4 | struct size, 52 |
| 8 | 32 | SHA-256 of these 52 bytes with this field zero |
| 40 | 4 | *max*: bytes reserved for one metadata copy, a multiple of 512 |
| 44 | 4 | *slots*: 2 on A/B devices |
| 48 | 4 | logical block size, a multiple of 512; partition sizes are multiples of it |

## Metadata header (128 bytes; 256 from version 10.2)

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | magic `0x414C5030` (`0PLA` in the file) |
| 4 | 2 + 2 | version, 10.0 to 10.2 |
| 8 | 4 | header size: 128, or 256 for 10.2 |
| 12 | 32 | SHA-256 of the header with this field zero |
| 44 | 4 | size of the tables, which follow the header |
| 48 | 32 | SHA-256 of the tables |
| 80 | 4 × 12 | descriptors of the partition, extent, group and block device tables: offset in the tables, entries, entry size |
| 128 | 4 | flags (10.2): bit 0 virtual A/B, bit 1 overlays active |

## Tables

| Table | Entry | Fields |
| --- | --- | --- |
| partitions | 52 | name (36), attributes (4), first extent (4), extents (4), group (4) |
| extents | 24 | sectors (8), type (4): 0 linear, 1 zeros; first sector on the device (8); block device (4) |
| groups | 48 | name (36), flags (4), maximum size in bytes (8), 0 for none |
| block devices | 64 | first logical sector (8), alignment (4), alignment offset (4), size in bytes (8), name (36), flags (4) |

- Names are NUL-padded ASCII.
- Partition attributes: bit 0 read-only, bit 1 slot-suffixed; from 10.1 also bit 2 updated, bit 3 disabled.
  Other bits make the metadata invalid.
- A slot-suffixed name (bit 1; bit 0 of the flags of groups and devices) is completed with `_a` in slot 0
  and `_b` in slot 1.
- A partition is its extents end to end. One without extents is empty, as the inactive slot's partitions are
  on a new A/B device.
- Block device 0 holds the metadata. Devices that were converted to logical partitions have several;
  `lpmake` writes each to `super_<name>.img`.

## Allocation

What `liblp` does, and what we do so that the images are equal:

- Space starts at the end of the metadata, rounded up to the alignment (1 MiB unless told otherwise).
- A partition takes the free regions in ascending order. A free region starts at the end of an extent,
  rounded up to the alignment.
- Adjacent extents of a partition are one extent.
- `lpadd --replace` drops the partition and appends the new one to the table.
- `lpmake --device-size auto` is metadata, rounded up (a full alignment unit more when it already fits),
  plus one alignment unit for each partition, plus the partition sizes.

## Ours

Each partition is listed as `<name>.img`, `metadata.ini` describes the rest. When a later slot describes a
partition differently from slot 0, that version is listed as `slot<N>/<name>.img`.

- Edits write the contents first and the metadata after them, copies before originals. An image whose slots differ is not
  edited, because the edit would have to choose one.
- The devices of a split set are looked for beside the image, as `super_<name>.img` or `<name>.img`, with the
  size the metadata states. Such sets are read only.
- Slot-suffixed names are read from the definition; `lpmake` no longer writes them, so no image made by it proves that part.
- Android sparse images (`simg`) are a container of their own, described below; `lpmake -S` output opens through `AndroidSparse`.
- A partition image may be a sparse image, told by its content; the partition gets the image it expands to, holes as
  zeros, and its size. `lpmake -i` and `lpadd` do the same, and the results are equal. `name.simg` then names the
  partition `name`, like `name.img`.
- A damaged sparse image, or one of another major version, is refused before anything is written. `lpmake` refuses a cut
  one too; `lpadd` puts the cut sparse file itself into the partition. The CRC may follow either rule given below, so
  `ext2simg -c` images are taken, which `lpmake` refuses.

## Android sparse images

The form `fastboot` flashes and factory images ship large partitions in (`AndroidSparse`). Our code is converted from
AOSP `libsparse` (Apache-2.0; attribution in
`Hawkynt.FileFormats.FileSystems/FileFormats/FileFormat.AndroidSparse/THIRD-PARTY-NOTICE.libsparse.txt`), whose `sparse_format.h` is the
normative text. `img2simg`, `simg2img` and `ext2simg` (android-tools 37.0.1) are the oracles. All integers are
little-endian.

| Offset | Size | Header field |
| --- | --- | --- |
| 0 | 4 | magic `0xED26FF3A` |
| 4 | 2 + 2 | major version, 1; minor version, 0. Another major version is refused, another minor one is not |
| 8 | 2 + 2 | size of this header, 28 or more; size of a chunk header, 12 or more |
| 12 | 4 | block size, a multiple of 4 |
| 16 | 4 | blocks of the expanded image |
| 20 | 4 | number of chunks |
| 24 | 4 | CRC-32 of the image; libsparse writes 0 and does not read it |

Each chunk has a type (2 bytes), 2 reserved bytes, the blocks it expands to (4) and its size in the file with its
header (4). The blocks of all chunks add up to the header's.

| Type | Data | Expands to |
| --- | --- | --- |
| `0xCAC1` RAW | blocks × block size | the data |
| `0xCAC2` FILL | 4 bytes | the 4 bytes repeated |
| `0xCAC3` DONT_CARE | none | zeros in a file; flashing leaves what the partition held |
| `0xCAC4` CRC32 | 4 bytes | nothing; the CRC-32 (IEEE 802.3) of the image so far, see below |

- The size field allows a RAW chunk of almost 4 GiB. Current libsparse splits data and fills at 64 MiB; earlier
  versions did not.
- `img2simg` writes a block that repeats one 32-bit word as FILL, zeros too, and everything else as RAW. A partial last
  block is always RAW and padded with zeros, so the expanded image is a multiple of the block size.
- `simg2img` refuses an image that is cut short anywhere, has a damaged chunk, or whose chunks make fewer or more blocks
  than the header states. Ours extracts what lies before the damage with `parse_status=partial`, then reports the damage,
  and testing the archive fails. An unreadable header is damage too; another major version is a variant we cannot test.
- libsparse has two rules for the CRC. Its reader follows `sparse_format.h`: the CRC is that of the expanded image, holes
  as zeros. Its writer leaves holes out and counts one block of each FILL chunk, however many it covers. So `lpmake -i`,
  which checks, refuses undamaged images of `ext2simg -c`; `simg2img` does not check
  (`Compression.Tests/AndroidSparse/ReferenceVectors/README.md` has the measurements).
- Ours takes a CRC of either rule. Any other one is reported like the damage above, with the image extracted whole.
- Listing an image, or opening `image.raw` in place, reports no damage; `metadata.ini` still says `partial`, though it
  knows nothing of the CRCs.
- A CRC32 chunk whose data is not 4 bytes long is damage, as in libsparse.
