# RAR recovery records — on-disk notes

RARLAB does not publish the recovery record's layout, and unrar's source is licence-restricted
(it forbids recreating RAR compression and carries no licence for anything else). Nothing below
comes from it. Everything was **measured from rar's own output**. WinRAR 7.12 (`Rar.exe`, x64,
trial) wrote the RAR 5 records and WinRAR 6.24 (`Rar.exe -ma4`) wrote the RAR 4 ones. Python
probes then read those archives back:

- **Parameters by sweep.** Archives were written with stored random data at many sizes and
  percentages, then the headers were read.
- **Byte-to-unit mapping by differential runs.** One archive was copied, a single byte was
  flipped, `rar rr` was rerun, and the two records were compared. Bytes that move together share a
  unit. The size of the change gives a coefficient.
- **Field and coefficients by algebra.** The coefficients were solved over GF(2^16). The 16-bit
  field was found by checking Cauchy consistency of 195 measured coefficients, and the RS form by
  brute force over the 32 GF(2^8) polynomials.
- **Hypotheses checked against whole records.** Every word of every recovery shard of five rar
  archives was reproduced.
- **Checksums by their linear part.** Check values that are affine in the data were pinned to
  CRCs. Where only the constant was unknown, init and xorout were solved over GF(2) from four
  record lengths (128 equations, rank 64, no contradiction).

The result is proven both ways in `Compression.Tests/Rar/RarRecoveryTests.cs` and `RarRecoveryVolumeTests.cs`:

- rar 7.12 `r` rebuilds damaged RAR 5 archives that `RarWriter` protected, byte for byte, and
  rar 6.24 `r` does the same for RAR 4 archives from `Rar4Writer`. `rar t` reports the record
  "OK".
- `RarRecovery.Repair` rebuilds damaged archives that rar protected (`-rr5%`, `-rr20%`, `-ma4`),
  byte for byte.
- `rar rc` (7.12 for RAR 5, 6.24 for RAR 3/4, both naming schemes) rebuilds a deleted volume from
  the `.rev` files `RarRecoveryVolumes` writes, byte for byte. `RarRecoveryVolumes.Reconstruct`
  rebuilds deleted and damaged volumes from rar's `.rev` files.

## RAR 5 recovery record

A service header named `RR` sits after the last entry (header flags 7: extra area, data area,
skip if unknown). Its extra area holds one record of type 7 (service data) whose value is the
percentage. Its data area is the record. The main header sets archive flag 8 ("recovery record
present"). rar also adds a locator record (type 1, flag 2) with the record's offset counted from
the main header. The locator is optional. `RarWriter` omits it, and rar finds the record without
it.

**Protected data.** The protected data is file bytes `[0, P)`, where `P` is the offset of the
`RR` service header. Those bytes are cut into `ND` data shards of `S` bytes, and the last shard is
zero-padded.

| Parameter | rar 7.12 chooses (measured over 10 sizes × 3 percentages) |
|---|---|
| `ND` | `min(200, ceil(P / 1024))` |
| `S` | `ceil(P / ND)`, rounded up to even |
| `NR` (recovery shards) | `max(1, floor(ND × percent / 100))` |

**Code.** The code is Reed-Solomon over GF(2^16), polynomial `x^16 + x^12 + x^3 + x + 1`
(`0x1100B`). Shards are read as little-endian 16-bit words. Recovery shard `I`, word `w`, is
`Σ_J D_J[w] / ((ND + I) xor J)`, a Cauchy matrix with rows `ND..ND+NR-1` and columns `0..ND-1`.

**Data area.** The data area is `NR` blocks of `64 + 8 × (ND + 1) + S` bytes, one per recovery
shard:

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `{RB}` |
| 4 | 8 | CRC-64/XZ (ECMA-182, reflected, init and xorout all ones) of bytes 12 to the end of the block |
| 12 | 4 | block size |
| 16 | 4 | `64 + 8 × (ND + 1)`: header plus table |
| 20 | 2 | `01 01` (constant in every archive measured) |
| 22 | 8 | zero (constant in every archive measured) |
| 30 | 4 | length of the last data shard, `P - (ND - 1) × S` |
| 34 | 8 | `P` |
| 42 | 8 | `S` |
| 50 | 8 | block size again |
| 58 | 2 | `ND` |
| 60 | 2 | `NR` |
| 62 | 2 | this block's recovery shard index |
| 64 | 8 × ND | CRC-64 of each data shard: the ECMA-182 register from 0, no final xor, over the shard's real bytes (not the padding) |
| 64 + 8 × ND | 8 | random: two runs over the same archive give different values; every block of one record carries the same one |
| 64 + 8 × (ND + 1) | S | recovery shard |

**Repair.** `RarRecovery` finds blocks by `{RB}` and their CRC-64. Damaged blocks are skipped,
and their positions follow from the good ones. Damaged data shards are those whose CRC-64
mismatches. For `E` damaged shards and at least `E` good blocks, it solves the `E×E` Cauchy
sub-system and checks the rebuilt shards against the table. It then recomputes any damaged
recovery block. When fixing, rar rewrites the end-of-archive header with header flags 4.
`RarWriter` writes it that way, so a repaired archive matches the original byte for byte.

## RAR 2.x-4.x recovery record

A `NEWSUB` block (type `0x7A`) named `RR` sits after the last entry. The main header sets
`MHD_PROTECT` (`0x40`).

| Offset | Size | Field |
|---|---|---|
| 0 | 2 | low 16 bits of the CRC-32 of header bytes 2..53 |
| 2 | 1 | `0x7A` |
| 3 | 2 | flags `0xC000` |
| 5 | 2 | header size, 54 |
| 7 | 4 | data size (`PACK_SIZE`) |
| 11 | 4 | data size again (`UNP_SIZE`) |
| 15 | 1 | host OS (2) |
| 16 | 4 | CRC-32 of the data area with the register **starting at `0x0FFFFFFF`** (final value inverted). Solved over GF(2) from four data lengths; it equals `zlib.crc32(data, 0xF0000000)`. |
| 20 | 4 | DOS time |
| 24 | 1 | 29 |
| 25 | 1 | `0x30` (stored) |
| 26 | 2 | name size, 2 |
| 28 | 4 | attributes, 0 |
| 32 | 2 | `RR` |
| 34 | 8 | `Protect+` |
| 42 | 4 | `R`, parity sectors |
| 46 | 8 | `N`, data sectors: `ceil(P / 512)` for `P` the block's offset |

**Data area.** The data area is `N` 16-bit sector checks, then `R` parity sectors of 512 bytes.
A sector check is the low half of the CRC-32 register after the zero-padded sector, *not*
inverted. Parity sector `k` is the XOR of every data sector `i` with `i mod R = k`. A contiguous
run of up to `R` damaged sectors therefore hits each parity sector at most once and rebuilds;
two damaged sectors in one parity group do not.

rar's choice of `R` from a percentage could not be pinned: 129 sectors gave 7 at 5% and 14 at
10%, and 391 sectors gave 12 at 3%. `Rar4Writer` uses `ceil(N × percent / 100)`. rar repairs
from any `R`, as the round trip above shows.

## Recovery records in volume sets

With `-v` and `-rr`, rar puts a record in **every** volume. Each record protects only its own
volume, bytes `[0, P)` with `P` the offset of that volume's record header, and follows the
single-archive rules above. Measured on 250 000 stored bytes, `-v100k -rr5%`. rar 7.12 (`-ma5`)
wrote volumes of 102 400, 102 400 and 65 132 bytes. rar 6.24 (`-ma4`) wrote 102 400, 102 400 and
60 453 bytes.

- **Order in a volume.** File parts come first, then (RAR 5 only) a `QO` quick-open block, then
  the record, then the end-of-archive header. The main header has the "recovery record" flag in
  every volume: RAR 5 archive flags `9`/`0xB`, RAR 4 `MHD_PROTECT` beside the volume flags.
- **Sizing.** The record counts against the volume size, so rar cuts the file part short enough
  for record and end header to fit. Volumes that are not last are zero-padded to exactly the
  volume size (15 bytes after the RAR 5 end header here, 18 after the RAR 4 end block). The
  parameters match the single-archive formulas for each volume's own `P`. For example, part 1 has
  `P` = 95 002, so `ND` = 93, `S` = 1022, `NR` = 4 and the data is 7 352 bytes.
- **RAR 4 end block.** The end block's CRC-32 covers the record as well, since the record sits
  before it.
- **Repair.** `rar r name.part2.rar` repairs one volume into `fixed.name.part2.rar`. rar 6.24
  rebuilds the volume byte for byte. rar 7.12 rebuilds every protected byte and the record, but
  writes the end header with end flags 0 and drops the padding. `rar t` accepts the set with that
  volume in place all the same.

`RarWriter` and `Rar4Writer` write the same layout. They reserve room for the record when they
cut a file part, and leave out rar's `QO` block and padding. Proof in
`Compression.Tests/Rar/RarVolumeRecoveryRecordTests.cs`:

- `rar t` (7.12, 6.24) passes our sets, and rar 7.12 reports the recovery record.
- `rar r` rebuilds a damaged middle volume of ours: rar 6.24 byte for byte, rar 7.12 every
  protected byte. `rar t` passes the set with the rebuilt volume in place.
- `RarRecovery.Repair` rebuilds a damaged middle volume of rar's (`-rr5%`, `-rr20%`, `-ma4`)
  byte for byte.

## RAR 5 recovery volumes (`.rev`)

rar names them `name.partN.rev`, numbered from 1, with the volumes' digit width.

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | `Rar!\x1ARev` |
| 8 | 4 | CRC-32 of bytes 12 .. `16 + H` |
| 12 | 4 | `H`, the header length after this field: `11 + 12 × D` |
| 16 | 1 | 1 |
| 17 | 2 | `D`, data volumes |
| 19 | 2 | `R`, recovery volumes |
| 21 | 2 | this file's row, `D + i` for the i-th `.rev` |
| 23 | 4 | CRC-32 of the recovery data that follows the header |
| 27 | 12 × D | per volume: size (8) and CRC-32 (4) |
| 16 + H | L | recovery data |

**Recovery data.** `L` is the largest volume size, rounded up to even. A 30001-byte volume gives
a 30002-byte data area. The data is the same code as the RAR 5 record: GF(2^16)/`0x1100B`,
little-endian words, coefficient `1 / (row xor J)`, over the volumes zero-padded to `L`. All
30720 words of both `.rev` files of a 4-volume, 2-`.rev` set were reproduced.

**Rebuild.** A volume is damaged when it is missing or its size or CRC-32 disagrees with the
table, and it is rebuilt to its recorded size. rar 7.12 `rc` rebuilds a volume from the `.rev`
files `RarRecoveryVolumes` writes, byte-exact, and `RarRecoveryVolumes.Reconstruct` rebuilds from
rar's.

## RAR 3/4 recovery volumes (`.rev`)

rar 6.24 names them `name.partN.rev` beside new-style volumes and `nameN.rev` beside
`name.rar`/`.r00`.

A `.rev` file is `L` bytes of recovery data followed by a 7-byte trailer:

- `D - 1`
- `R - 1`
- the file's index, from 0
- the CRC-32 of everything before the CRC itself

Measured with 4/2 and 5/3 data/recovery counts.

**Recovery data.** The data is classic systematic Reed-Solomon over GF(2^8)/`0x11D` with
generator roots α¹..αᴿ. For each byte position, the message is that byte of volume 0, 1, …, D-1
(volume 0 highest degree), and `.rev` i holds parity coefficient i (highest degree first). This
held for all 30713 positions of a 4-volume set. The other 31 polynomials and root offset 0 do
not fit.

**Volumes and `L`.** rar ends every RAR 3/4 volume with a 20-byte end-of-archive block, flags
`0x400F` or `0x400E` for the last volume. The block holds:

- the CRC-32 of every byte of the volume before the block (measured on 4 volumes)
- the volume number
- 7 zero bytes reserved (`EARC_REVSPACE`)

`L` is the largest volume size minus those 7 bytes. `rar rc` rebuilds a volume as `L` bytes plus
7 zeros. `Rar4Writer` therefore ends its RAR 2.9 volumes the same way, so that rar's rebuild
matches the original. A volume counts as damaged when it is missing, a header CRC fails, or the
end block's data CRC fails. A rebuilt last volume is cut at its end block.

## Shifting damage (bytes inserted or lost)

rar's `r` also repairs archives that gained or lost bytes inside the protected part. It reports
the units it found again at another offset as "relocated" and rebuilds the rest from the record.
This was measured on a 250 000-byte stored file with `-rr5%`, edited three ways: 100 bytes
inserted at offset 30 000, 100 bytes removed there, and 3 inserted there plus 50 removed at
120 003. rar 7.12 (RAR 5, for example "2 blocks are recovered, 175 blocks are relocated") and
rar 6.24 (RAR 4) both gave back the original archive byte for byte, at its original length.

`RarRecovery` does the same:

- **Where the record is.** A RAR 5 record is found by its intact `{RB}` blocks wherever they are.
  Its service header is the CRC-valid header frame that ends where the first block starts. The
  protected bytes of the damaged file end at that header, and `P` in the block header gives their
  original length. A RAR 4 record is found by its `Protect+` header and its data CRC-32, without
  tying the sector count to its position. When several records are present, the last one in the
  file is used: a record of an archive stored inside this one always comes earlier.
- **Units.** Each unit (a RAR 5 shard, a RAR 4 sector) is first checked where it belongs, shifted
  by the drift of the last unit found. Otherwise it is searched for within the overall shift plus
  1 MiB with a rolling CRC: CRC-64 for RAR 5, and for RAR 4 the 16-bit sector check (the CRC-32
  register is affine in the data, so it rolls too). A RAR 4 check is only 16 bits, so a sector
  found away from its place counts only when at least 2 of the next 4 whole sectors check out
  after it. Units not found become erasures. The record then rebuilds them as for damage in place.
- **The RAR 4 last sector.** The record does not give the length of the last sector. When its
  parity group is otherwise complete, the sector is rebuilt exactly. Its length is then chosen to
  line its end up with the bytes just before the record header, and never inside its zero
  padding. Otherwise the drift of the sector before it decides. If bytes moved inside that last
  sector and its group cannot rebuild it, the length is not knowable and the repair is refused.
- **Tail.** The record's header and blocks are copied to their original places. The end header
  that follows them is kept when its CRC holds; RAR 5 otherwise gets a plain one (header flags 4,
  end flags 0), as rar writes when it repairs.

Proof in `Compression.Tests/Rar/RarRecoveryShiftTests.cs`. On the three edits above, rar 7.12 and
6.24 `r` rebuild our archives byte for byte. We rebuild rar's (fresh `-rr5%` archives and the
`r5-rr`/`r4-rr` fixtures) byte for byte, and `rar t` passes the result.

## Not covered

- **Damage outside the protected range.** This covers the record's own header and the
  end-of-archive header. For RAR 4 it also covers the record's data, whose CRC-32 must hold
  before it is trusted.
