# ZAP (Amiga) on disk

ZAP 1.41 ("THE mega warper & compactor", GREMLIN of MAYHEM, 31 January 1990; Aminet
`util/arc/zap-1.41.lzh`, SHA-256 `edd9af7ad025968ea275f00b9192b5c707bc52f591faa1efc75d3273e64e703d`)
packs an 880 KiB AmigaDOS floppy into one file. `ZAP R name` reads DF0: into `name.ZAP`, asking for a
crunch depth (0–9, a search depth of 128 + 256 × depth bytes per its manual) and an optional text file
shown on unpacking; `ZAP W name` writes the archive back to DF0:.

Sources: libxad's ZAP client (Stuart Caie, `libxad/amiga/source/clients/ZAP.c`, LGPL-2.1-or-later,
sourcing rung 1) for the layout and the decruncher, and the measurements below, made by running
ZAP 1.41 on FS-UAE 3.1.66 (A1200, built-in AROS ROM) against floppies of our own, answering its
prompts by keyboard on a private X display.

## Layout

All numbers are big-endian.

| Field | Size |
| --- | --- |
| length of the identification text | 4 |
| identification: `ZAP V1.41 (C)1990 GREMLIN of MAYHEM` and a NUL (36 bytes) | n |
| length of the banner block (0 = no banner) | 4 |
| banner block: the text and its NUL, crunched (no run-length stage) | m |
| ten times: length of the block, then the block | 4 + k |

Each block holds eight cylinders (90,112 bytes). The file ends after the tenth block.

## Blocks

A block is first run-length encoded, then crunched.

Run-length stage: u32 length of the payload after this 9-byte header, u32 unpacked length (90,112),
one escape byte, then the payload. An escape byte followed by `n ≠ 0` and a byte `b` stands for
`n + 3` copies of `b`; escape followed by 0 is the escape byte itself; any other byte is itself. ZAP
picks an escape byte that is rare in the block (0xFF for an almost empty block).

Crunch stage, read from the end of the block backwards: the last long word is the unpacked length,
the one before it a checksum, and the long words before that, taken from the end towards the start,
carry the bits, least-significant bit first; a field of several bits is read most-significant bit
first. The checksum XORed with every bit-carrying long word is zero. The output is filled from its
end towards its start.

After skipping bits up to the first 1, the decoder alternates a literal run and a match until the
output is full:

| Literal run code | Literals |
| --- | --- |
| `00`, `01`, `10` | 1, 2, 3 |
| `11 0` + 4 bits `v` | `v + 4` (4–19) |
| `11 10` + 8 bits `v` | `v + 20` (20–275) |
| `11 11` | none |

| Match code | Length | Distance |
| --- | --- | --- |
| `00` + 8 bits `v` | 2 | `v + 2` |
| `01` / `10` | 3 / 4 | see below |
| `11 0` + 4 bits `v` | `v + 5` (5–20) | see below |
| `11 10` + 8 bits `v` | `v + 21` (21–276) | see below |
| `11 11` | no match | — |

Distance: `0` + 8 bits `v` is `v + 2` (2–257); `1` + 13 bits `v` is `v + 258` (258–8,449). A match of
distance `d` copies, byte by byte towards the start, from `d` bytes further towards the end.

The banner block is the same crunch stage without a run-length stage; its unpacked length is the text
with its NUL.

## Measured

| Archive | Floppy | Depth | Banner | Size |
| --- | --- | --- | --- | ---: |
| `depth2.zap` | `cwbtest.adf` (X-Mash test floppy, mostly empty) | 2 | none | 5,340 |
| `dense-banner.zap` | `DenseFloppy()` (text, runs, noise, repeats) | 0 | `CWB test banner\nsecond line\n` | 176,644 |

- Both rebuild their floppy byte for byte; `ZAP W` of `dense-banner.zap` onto an empty floppy also
  gives the floppy back byte for byte and first shows the banner.
- Every block of both archives is crunched; none is stored. libxad also accepts a block of exactly
  90,112 bytes as stored, but ZAP 1.41 does not unpack one: `ZAP W` of an archive whose blocks are all
  stored reports success and leaves the floppy empty.
- `ZAP W` refuses ("File error") an archive with a crunched block longer than 90,112 bytes.
- ZAP appends `.ZAP` to the name it is given, including a trailing space left by a redirection
  (`ZAP R name >log` writes `name .ZAP`).

## Writer

Ours run-length encodes each block with its least frequent byte as escape and crunches it with a
greedy match search over the reversed block (hash chains, the code tables above). `ZAP W` unpacks
its archive of `DenseFloppy()` with the banner (108,112 bytes, SHA-256
`7ad7693362d86a6af3a766efe93ba42a4c76b71004760991b3ed0cc1aacf16e4`, pinned in `ZapTests`) back to
the floppy byte for byte. A floppy with a block that does not shrink is refused, since ZAP could not
unpack it.
