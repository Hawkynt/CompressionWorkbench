# LhF (Amiga) on disk

LhF 1.03 (Stefan Pampin, 1993, freeware; `Lhf.lha` on amiga-stuff.com, SHA-256
`1cb061100845c1738f5f0c127c33adf1f4526021545495fd56da40abd5547e51`) is an Amiga file archiver with its
own LZ/Huffman coder. Its archives default to the extension `.f` and start with `LhF\0`.

Sources: libxad's LhF client (XADMaster `libxad/clients/LhF.c`, LGPL-2.1-or-later, sourcing rung 1)
for the layout and coder, and the measurements below, made by running LhF 1.03 on FS-UAE 3.1.66
(A1200, built-in AROS ROM) on files of our own (`Compression.Tests/Lhf/ReferenceVectors`).

## Layout

All numbers are big-endian.

| Offset | Size | Field |
| ---: | ---: | --- |
| 0 | 4 | `LhF\0` |
| 4 | 4 | end offset of the entry list; LhF 1.03 writes `0x7FFFFFFF` |
| 8 | … | entries, until the end offset or the end of the file |

Entry:

| Offset | Size | Field |
| ---: | ---: | --- |
| 0 | 1 | comment flag: non-zero when a file note follows the name |
| 1 | 1 | AmigaDOS protection bits (low byte: `hsparwed` with `rwed` inverted, as on disk) |
| 2 | 2 | length `n` of the name field |
| 4 | 4 | bytes of data that follow the name field |
| 8 | 4 | unpacked size; `0` = the data is stored; `0xFFFFFFFF` = directory |
| 12 | 4 | date |
| 16 | n | `/`-separated path, NUL; then the file note, NUL, when the flag is set; padded with NULs to an even length |
| 16+n | … | data |

Sub-directories that hold files are not entries of their own: the path names them. An empty
directory is an entry with unpacked size `0xFFFFFFFF` and no data. An empty file is a stored entry
with no data.

Date, from the least-significant bit: seconds (6 bits), minutes (6), hours (5), day of the month
minus one (5), month (4, 1-based), years since 1976.

## Coder

The packed data is read as big-endian 16-bit words, most-significant bit first. It is a sequence of
blocks; after each block one bit says whether another follows.

A block: the number of symbols (16 bits, never 0); a 9-bit count `j`. If `j` is not zero, a pre-code
follows (5-bit count `m`, then `m + 1` lengths of 3 bits, a length of 7 extended by one for every
following 1 bit; `m = 0` means a 5-bit single symbol instead), and then `j + 1` pre-code symbols that
give the literal/length code lengths: symbol 0 repeats the previous length 3–10 times (3 bits),
symbol 1 gives 4–7 zero lengths (2 bits), symbol 2 gives 8–135 zero lengths (7 bits), symbol `s ≥ 3`
is length `s − 3`. Trailing zero lengths are dropped. If `j` is zero, a 9-bit single symbol is the
whole literal/length code. When the code has a symbol above 255, a distance-slot code follows the same
way as the pre-code with 4-bit counts.

All codes are canonical: shorter codes first, symbols ascending within a length. A literal/length
symbol below 256 is a byte; symbol `s ≥ 256` copies `s − 253` bytes from distance `d + 1`, where slot
`d ≤ 1` is the distance itself and a larger slot is `2^(d−1)` plus `d − 1` further bits. The window is
32 KiB.

## Measured

- `Lhf r` packs every file, keeping the packed form even when it is larger (3,044 bytes for the
  3,000 random bytes of `noise.bin`), except files it cannot shrink at all: an empty file and the
  28-byte `banner.txt` were stored. `-s` stores every file.
- Protection bits and file notes are kept and restored by `Lhf x`; `Lhf x` does not restore dates.
- Dates up to 31 December 1999 are stored exactly. From 1 March 2000 on, every date measured
  (2004-03-01, 2010-10-10, 2021-01-31 and the day of the run) was stored, and listed by `Lhf l`, one
  day late, as if 2000 were not a leap year. Readers here report the date as stored.
- `Lhf x` extracted every file of both vectors byte-identical to its source; the reader here does
  the same.
