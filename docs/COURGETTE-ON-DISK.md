# Courgette patches on disk

Courgette is Chromium's binary-update format. `FileFormat.Courgette` applies its patches;
most of it is converted from Chromium's `courgette/` (BSD-3-Clause, see
`THIRD-PARTY-NOTICE.Courgette.txt`). The GBSDIF42 delta below is the exception: Chromium's
copy of that code is under the BSD Protection License, so it is implemented from this
description, which was checked against what the courgette tool writes and applies.

All integers are unsigned LEB128-style varints (7 bits per byte, low group first, at most
five bytes). Signed values are folded: `v >= 0` is stored as `2v`, `v < 0` as `2(~v) + 1`.

## Stream sets

A stream set is a header and the concatenated streams:

| Field | Content |
|---|---|
| version | 20090218 |
| count | number of streams, at most 10 |
| length × count | byte length of each stream |
| bytes | the streams, in order |

The bytes after the header must add up exactly to the lengths. A nested set is carried inside
a parent set: the parent's stream 0 receives the child's stream count and lengths (up to the
last non-empty stream), and each parent stream `i` receives the child's stream `i` appended.

## The ensemble patch

| Field | Content |
|---|---|
| magic | `'C' \| 'o' << 8 \| 'u' << 16` (bytes `C3 DE D5 03`) |
| version | 20110216 (bytes `88 B7 CB 09`) |
| source checksum | checksum of the old file |
| target checksum | checksum of the new file |
| final input size | size of the input to the last delta (a reservation hint) |
| body | a stream set of four streams |

The checksum is the bitwise complement of the standard CRC-32 (`~crc32(data)`).

Body streams:

0. **Transformations**: a count, the kinds (1 = PE32 x86, 2 = 32-bit x86 ELF, 4 = PE32+
   x64), then for each the offset and length of the element in the old file.
1. **Parameter correction**: a GBSDIF42 delta from the predicted parameters (one empty
   nested set per element, serialised as a stream set) to the real ones (also empty).
2. **Element correction**: a GBSDIF42 delta from the old elements' encoded programs (one
   nested set per element, serialised as a stream set) to the new elements' programs.
3. **Ensemble correction**: a GBSDIF42 delta from the old file followed by every
   reassembled new element to the new file.

An element's encoded program is Courgette's own disassembly: image base, the abs32 and
rel32 target address tables (delta-coded), section origins, an op list (`ORIGIN`, `COPY`,
`COPY1`, `REL32`, `ABS32`, `ABS64`, and "emit the relocation table here"), copy counts, copied
bytes and the label indexes of every reference, in nine streams. Reassembly writes the
copied bytes, resolves every reference through the address tables and regenerates the PE
base relocation table or the ELF `R_386_RELATIVE` table from the abs32 sites. The
disassemblers that produce the old elements' programs are converted from Chromium.

## GBSDIF42

| Field | Content |
|---|---|
| tag | the 8 bytes `GBSDIF42` |
| old length | varint |
| old checksum | varint, `~crc32(old)` |
| new length | varint |
| body | a stream set of six streams |

Body streams:

0. how many bytes each step takes from the old file;
1. how many literal bytes each step appends;
2. how far the old-file cursor moves after each step (signed);
3. zero-run lengths of the differences;
4. the non-zero differences, one byte each;
5. the literal bytes.

Reconstruction keeps a cursor into the old file, starting at 0. The differences form one
sequence: stream 3 opens with a zero-run length; after that many zero differences comes one
byte from stream 4 together with the next run length from stream 3, and so on. Each step
reads one value from streams 0, 1 and 2, then:

1. for each of the `take` bytes, writes `old[cursor] + nextDifference` (mod 256) and
   advances the cursor;
2. copies `literalCount` bytes from stream 5;
3. moves the cursor by the signed value; it must stay within the old file.

Steps run until stream 0 is used up. Streams 1 to 4 must then be used up as well. The old
length and checksum are verified before anything is written.

Applying a delta to the wrong old file is refused by the checksum; the target checksum of
the ensemble patch catches every other mismatch.

## What `CourgettePatch.Create` writes

A patch with no element transformations: stream 0 holds the count 0, streams 1 and 2 are
identity deltas over the empty stream set (version, count 10, ten zero lengths), and stream
3 is a GBSDIF42 delta from the old to the new file built from exact matches of 8-byte
windows (all differences zero). `courgette -apply` reproduces the new file from it.
