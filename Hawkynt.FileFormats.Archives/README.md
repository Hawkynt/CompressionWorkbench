# Hawkynt.FileFormats.Archives

[![NuGet](https://img.shields.io/nuget/v/Hawkynt.FileFormats.Archives.svg)](https://www.nuget.org/packages/Hawkynt.FileFormats.Archives/)
[![NuGet downloads](https://img.shields.io/nuget/dt/Hawkynt.FileFormats.Archives.svg)](https://www.nuget.org/packages/Hawkynt.FileFormats.Archives/)
[![License](https://img.shields.io/github/license/Hawkynt/CompressionWorkbench)](https://github.com/Hawkynt/CompressionWorkbench/blob/main/LICENSE)
[![CI](https://github.com/Hawkynt/CompressionWorkbench/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Hawkynt/CompressionWorkbench/actions/workflows/ci.yml)
![Target](https://img.shields.io/badge/target-net10.0-blue)

> Pure-managed archive handling for .NET on top of `Hawkynt.Compression.Core`. The package claims the
> WHOLE domain — every compression stream, archive container, software package, document bundle,
> installer payload, game archive, backup image, executable packer and media container — not a
> selection of it. The support matrix below is the one ledger for that claim: every row is read from
> the format descriptor the package ships, and anything a row does not cover is a tracked gap.

## 📦 Installation

```bash
dotnet add package Hawkynt.FileFormats.Archives
```

The package bundles the archive-domain `FileFormat.*` assemblies and takes `Hawkynt.Compression.Core` and `Hawkynt.FileFormats.Images` as NuGet dependencies. No native `zlib`, `liblzma`, `libarchive` or `libbz2` is loaded at runtime.

## ✨ Features

- Compression-stream readers and writers for modern and historical formats, including the encodings (BinHex, MacBinary, uuencode/base64, yEnc).
- Archive enumeration, extraction, test, fresh creation and — for most containers — add/replace/remove on an existing archive.
- Maintenance operations split by effect, each lossless or refused: compress (lossless re-encode), canonicalize, repack, defragment, shrink, wipe unused space.
- Software-package and installer inspection without executing the package or installer.
- Office, OpenDocument, e-book, mail and web bundles exposed through the same archive surface.
- Game, engine, console, Amiga and vintage archives beside the mainstream ZIP / TAR / 7z / RAR / CAB families.
- Backup and disk-image containers, executable images and resources, scientific data containers and media containers as pseudo-archives: one entry per addressable payload, track or stream.
- One `IArchiveFormatOperations` model for every container; `IStreamFormatOperations` for every single-stream codec.
- LittleBit / LittleBit-2 compression of neural-network weights (safetensors) to well under one bit per weight. It is **lossy**, like JPEG or MP3; it is the package's only lossy stream.

## 🧩 Support matrix

| State | Meaning |
| --- | --- |
| **R** | List / extract / test only. |
| **WORM** | Read plus create a fresh archive; no edit of an existing one. |
| **R/W** | Read plus add / replace / remove on an existing archive. The edit may be byte-preserving in place or a verified extract → edit → re-create rebuild; both keep the result valid. |

Column legend: **Id** is the registry identifier (`FormatRegistry.GetById`, `cwb formats`). **Test** — the descriptor verifies checksums/structure (`CanTest`). **Maintenance** — the operations the descriptor offers (`MaintenanceCapabilities`): `compress` (`ICompressionOptimizable`: re-encode with the best compression, names, times, attributes and headers kept), `canonicalize` (`IArchiveCanonicalizable`: canonical form without re-encoding, e.g. MP4 `moov` first), `repack` (`IArchiveRepackable`: entries copied verbatim, dead space dropped), `defrag` (`IArchiveDefragmentable`), `shrink` (`IArchiveShrinkable`), `wipe` (`IWipeEmpty` / `IArchiveLayoutMap`). The **Optimize** column is the creation-time `method+` parameter search (`SupportsOptimize`), not a maintenance operation. For media containers **Demux** is per-track extraction, **Mux** is building a container from elementary streams, **Remux / edit** is in-place relayout or editing. **Notes** name the deliberate subset or the naming quirk worth knowing; formats that do not preserve arbitrary entry names say so there.

Every State, Test, Maintenance, Compress/Decompress and Demux/Mux/Remux cell is derived from the descriptor's `Capabilities` and the interfaces its operations object implements; `Compression.Tests.Operations.ArchivesReadmeStateTests` fails when a cell disagrees with the built registry, so the table cannot drift from the code.

### 🧵 Compression streams and encodings

| Format | Id | Extensions | Compress | Decompress | Optimize | Notes | Reference |
| --- | --- | --- | :---: | :---: | :---: | --- | --- |
| aPLib | `ApLib` | `.aplib` | ✅ | ✅ | ✅ | AP32 (`aPsafe_pack`) files as aPLib 1.1.1's `appack` writes and reads them; empty input is refused, as aPLib does | [ibsensoftware.com](https://ibsensoftware.com/products_aPLib.html) |
| BALZ | `Balz` | `.balz` | ✅ | ✅ | ✅ | BALZ 1.20 files, byte-identical to the reference's `c` and `cx`; optimize keeps the smaller of the two | [sourceforge.net](https://sourceforge.net/projects/balz/) |
| Base64 (uuencode wrapper) | `B64Encoding` | `.b64` `.base64` | ✅ | ✅ | — | libarchive-compatible `begin-base64` / `====` wrapper; not bare RFC 4648 Base64 | [GitHub](https://github.com/libarchive/libarchive/blob/master/libarchive/archive_write_add_filter_b64encode.c) |
| BCM | `Bcm` | `.bcm` | ✅ | ✅ | ✅ | BCM 1.x files, byte-identical to bcm 1.65 (and 1.10–1.60); BCM 2.x files are refused (unpublished format); block-size search 1–64 MiB | [GitHub](https://github.com/encode84/bcm) |
| [BinHex](https://en.wikipedia.org/wiki/BinHex) | `BinHex` | `.hqx` | ✅ | ✅ | — | BinHex 4.0; Convert::BinHex reads ours and we read its files, every CRC checked | [RFC](https://www.rfc-editor.org/rfc/rfc1741) |
| BriefLZ | `BriefLz` | `.blz` | ✅ | ✅ | ✅ | Reference-compatible blzpack stream; optimizer compares managed effort levels 1–10 | [GitHub](https://github.com/jibsen/brieflz) |
| [Brotli](https://en.wikipedia.org/wiki/Brotli) | `Brotli` | `.br` | ✅ | ✅ | ✅ |  | [RFC](https://www.rfc-editor.org/rfc/rfc7932) |
| BSC | `Bsc` | `.bsc` | ✅ | ✅ | ✅ | libbsc 3.3 files: LZP, BWT and Sort Transform blocks, all three QLFC coders, preceding contexts, record reordering; writes BWT blocks byte-identical to bsc 3.3.12, which reads them | [GitHub](https://github.com/IlyaGrebnov/libbsc) |
| [btoa](https://en.wikipedia.org/wiki/Ascii85) | `Btoa` | `.btoa` | ✅ | ✅ | — | btoa 4.0: byte-identical to btoa 4.0 output, atob 4.0 restores ours; count and all three checksums checked. btoa 5.x is not read | [TUHS](https://www.tuhs.org/cgi-bin/utree.pl?file=V9/cmd/compress/btoa.c) |
| bzip 0.21 | `Bzip021` | `.bz` | ✅ | ✅ | — | The 1996 arithmetic-coded predecessor of bzip2 (`BZ0`); bzip 0.21 itself decompresses ours and we read its output at every block size | [docs](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/BZIP021-ON-DISK.md) |
| [bzip2](https://en.wikipedia.org/wiki/Bzip2) | `Bzip2` | `.bz2` `.bzip2` | ✅ | ✅ | ✅ |  | [sourceware.org](https://sourceware.org/bzip2/manual/manual.html) |
| [Unix compress (.Z)](https://en.wikipedia.org/wiki/Compress_(software)) | `Compress` | `.z` | ✅ | ✅ | ✅ |  | [pubs.opengroup.org](https://pubs.opengroup.org/onlinepubs/9699919799/utilities/compress.html) |
| CP/M Crunch | `Crunch` | `.cru` | ✅ | ✅ | — | Reads CRUNCH 1.x and 2.x, writes 2.x | [Archive Team](http://fileformats.archiveteam.org/wiki/Crunch) |
| CTW 0.1 | `Ctw` | `.ctw` | ✅ | ✅ | — | Context Tree Weighting files of the CTW 0.1 utility (TU Eindhoven); written byte-identical to the reference and read by it. Depth 12 is refused (the reference overruns a buffer there); see [`docs/CTW-ON-DISK.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/CTW-ON-DISK.md) | [Wikipedia](https://en.wikipedia.org/wiki/Context_tree_weighting) |
| CSC | `Csc` | `.csc` | ✅ | ✅ | ✅ | libcsc stream; the reference `csc` tool decodes ours and we decode its output, at every level (1–5), window and filter switch; optimizer searches the five levels | [GitHub](https://github.com/fusiyuan2010/CSC) |
| Density | `Density` | `.density` | ✅ | ✅ | ✅ | density-rs 0.16 Chameleon/Cheetah/Lion streams (byte-identical) in our own `DENS` container, since density defines no file format | [GitHub](https://github.com/g1mv/density) |
| DIET data file | `DietData` |  | ✅ | ✅ | — | DIET 1.00-1.45f data files (not executables), CRC-16 and length checked; written as 1.45f. DIET 1.45f's own data files decode, and `DIET -R` restores ours (DOSBox-X) | [Archive Team](http://fileformats.archiveteam.org/wiki/DIET) |
| Freeze | `Freeze` | `.f` `.freeze` | ✅ | ✅ | ✅ | Optimizer searches the parse strategy, the match-search depth and the position Huffman table | [Archive Team](http://fileformats.archiveteam.org/wiki/Freeze) |
| GRZipII | `Grzip` | `.grz` | ✅ | ✅ | — | Reads every grzip 0.3.0 mode (BWT/ST4, MTF/WFC, LZP, delta filter); writes LZP + BWT + MTF, which grzip decompresses | [Fossies](https://fossies.org/linux/grzip/GRZipII.c) |
| [gzip](https://en.wikipedia.org/wiki/Gzip) | `Gzip` | `.gz` `.gzip` | ✅ | ✅ | ✅ |  | [RFC](https://www.rfc-editor.org/rfc/rfc1952) |
| ICE Packer | `IcePacker` | `.ice` | ✅ | ✅ | ✅ | Reads Pack-Ice 1.1 to 2.4 (`Ice!`, `ICE!`, `TMM!`, `TSM!`, `SHE!`, picture mode); writes 2.31+ `ICE!` | [Archive Team](http://fileformats.archiveteam.org/wiki/ICE) |
| [IBM TERSE](https://en.wikipedia.org/wiki/IBM_TERSE) | `Terse` | `.tersed` `.trs` | ✅ | ✅ | — | Reads PACK and SPACK from z/OS AMATERSE and TERSE/PC (binary content; variable records keep their RDWs); writes host PACK (one FB record), which TerseDecompress reads | [GitHub](https://github.com/openmainframeproject/tersedecompress) |
| KWAJ | `Kwaj` |  | ✅ | ✅ | ✅ |  | [Archive Team](http://fileformats.archiveteam.org/wiki/KWAJ) |
| LittleBit / LittleBit-2 | `LittleBit` | `.lbit` | ✅ | ✅ | — | **Lossy**, like JPEG or MP3: compresses the 2-D weight matrices of a safetensors checkpoint to binary low-rank factors with FP16 scales (0.1 to about 1 bit per weight, default 0.55), and decompresses to a safetensors file with approximated weights. Other tensors, embeddings and the output head are kept byte for byte. Residual compensation, Dual-SVID or LittleBit-2 Joint-ITQ initialisation, then layer-wise optimisation (weight error, or output error on calibration activations). The papers' whole-model QAT over a training corpus is not done. Our own container ([layout](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/LITTLEBIT-ON-DISK.md)) | [arXiv](https://arxiv.org/abs/2506.13771) · [arXiv (v2)](https://arxiv.org/abs/2603.00042) |
| Lizard (LZ5) | `Lizard` | `.liz` | ✅ | ✅ | ✅ |  | [GitHub](https://github.com/inikep/lizard) |
| [LZ4 frame](https://en.wikipedia.org/wiki/LZ4_(compression_algorithm)) | `Lz4` | `.lz4` | ✅ | ✅ | ✅ |  | [GitHub](https://github.com/lz4/lz4/blob/dev/doc/lz4_Frame_format.md) |
| [LZFSE](https://en.wikipedia.org/wiki/LZFSE) | `Lzfse` | `.lzfse` | ✅ | ✅ | — | Reads `bvx1`, `bvx2` (FSE/tANS), `bvxn` (LZVN) and `bvx-` (stored) blocks; writes `bvx2`, `bvxn` or `bvx-` per block, whichever is smallest (`bvx1` is read only, as Apple's own encoder never emits it) | [GitHub](https://github.com/lzfse/lzfse) |
| LZG | `Lzg` | `.lzg` | ✅ | ✅ | ✅ |  | [GitHub](https://github.com/mbitsnbites/liblzg) |
| LZHAM | `Lzham` | `.lzham` | ✅ | ✅ | ✅ | The `LZH0` layout of LZHAM's lzhamtest; at the same dictionary size, level (`-m0`..`-m4`) and `-x` we write the bytes `lzhamtest -t0` writes, and we read every level it writes. The layout does not record the Huffman table update rate, so the default (8) is assumed | [GitHub](https://github.com/richgel999/lzham_codec) |
| [Lzip](https://en.wikipedia.org/wiki/Lzip) | `Lzip` | `.lz` `.lzip` | ✅ | ✅ | ✅ |  | [nongnu.org](https://www.nongnu.org/lzip/manual/lzip_manual.html#File-format) |
| [LZMA (.lzma)](https://en.wikipedia.org/wiki/Lempel%E2%80%93Ziv%E2%80%93Markov_chain_algorithm) | `Lzma` | `.lzma` | ✅ | ✅ | ✅ |  | [7-zip.org](https://www.7-zip.org/sdk.html) |
| [lzop](https://en.wikipedia.org/wiki/Lzop) | `Lzop` | `.lzo` | ✅ | ✅ | ✅ |  | [lzop.org](https://www.lzop.org/) |
| [MacBinary](https://en.wikipedia.org/wiki/MacBinary) | `MacBinary` | `.bin` `.macbin` | ✅ | ✅ | ✅ |  | [RFC](https://www.rfc-editor.org/rfc/rfc1740) |
| [pack (.z)](https://en.wikipedia.org/wiki/Pack_(compression)) | `UnixPack` |  | ✅ | ✅ | — | System V static-Huffman `pack`; detected by its `1F 1E` magic (`.z` belongs to `compress`); GNU gzip decodes our output | [Wikipedia](https://en.wikipedia.org/wiki/Pack_(compression)) |
| PowerPacker | `PowerPacker` | `.pp` `.pp20` | ✅ | ✅ | ✅ | PP20 at all five efficiencies; encrypted PX20 and game-renamed headers are refused, and so is an empty file, which PP20 cannot hold | [Archive Team](http://fileformats.archiveteam.org/wiki/PowerPacker) |
| [PPMd](https://en.wikipedia.org/wiki/Prediction_by_partial_matching) | `Ppmd` | `.pmd` | ✅ | ✅ | ✅ | Dmitry Shkarin's file format: reads var.H and var.I members (all of them, one after another); writes one var.I member named `data`; var.I's "freeze" method (`-r2`) is refused | [compression.ru/ds](https://www.compression.ru/ds/) |
| QuickLZ | `QuickLz` | `.quicklz` | ✅ | ✅ | ✅ | Level 1 and level 3; the optimizer searches the level and the level-3 search depth | [quicklz.com](http://www.quicklz.com/) |
| RefPack / QFS | `RefPack` | `.qfs` `.refpack` | ✅ | ✅ | ✅ | Optimizer searches the history window, the match-search depth and quick match indexing | [wiki.niotso.org](http://wiki.niotso.org/RefPack) |
| RNC ProPack | `Rnc` | `.rnc` | ✅ | ✅ | ✅ |  | [segaretro.org](https://segaretro.org/Rob_Northen_compression) |
| [rzip](https://en.wikipedia.org/wiki/Rzip) | `Rzip` | `.rz` `.rzip` | ✅ | ✅ | ✅ | rzip 2.x files (matches + bzip2 streams) that rzip 2.1 reads and writes; layout: [RZIP-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/RZIP-ON-DISK.md) | [rzip.samba.org](https://rzip.samba.org/) |
| sfArk | `SfArk` | `.sfark` | ✅ | ✅ | — | SoundFont 2 packer, V2 (V1 refused). Reads Turbo/Fast/Standard/Max and writes Fast and Turbo (method `turbo`). sfarkxtc decodes our files of both methods, and published files decode the way sfarkxtc decodes them | [docs](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/SFARK-ON-DISK.md) |
| [Snappy](https://en.wikipedia.org/wiki/Snappy) | `Snappy` | `.sz` `.snappy` | ✅ | ✅ | ✅ |  | [GitHub](https://github.com/google/snappy/blob/main/framing_format.txt) |
| Softdisk Text Compressor | `SoftdiskCtx` | `.ctx` | ✅ | ✅ | — | Softdisk PC diskmagazine text (1993); Softdisk's own files decode exactly as ctxer decodes them, and the encoder writes Softdisk's own tables | [Archive Team](http://fileformats.archiveteam.org/wiki/Softdisk_Text_Compressor) |
| Squeeze (SQ) | `Squeeze` | `.sqz` | ✅ | ✅ | ✅ |  | [Archive Team](http://fileformats.archiveteam.org/wiki/SQ) |
| [SWF](https://en.wikipedia.org/wiki/SWF) | `Swf` | `.swf` | ✅ | ✅ | ✅ | FWS/CWS/ZWS envelope optimizer; no tag-level parsing | [open-flash.github.io](https://open-flash.github.io/mirrors/swf-spec-19.pdf) |
| SZ (MS COMPRESS, KWAJ-less) | `SzCompress` |  | ✅ | ✅ | ✅ | libmspack reads ours (its QBasic SZDD variant); no real `SZ ` file was found to test reading against | [Archive Team](http://fileformats.archiveteam.org/wiki/SZDD) |
| SZDD | `Szdd` |  | ✅ | ✅ | ✅ |  | [Archive Team](http://fileformats.archiveteam.org/wiki/SZDD) |
| Bruns engine UM3 | `Um3` | `.um3` | ✅ | ✅ | — | Ogg Vorbis with its first 2048 bytes inverted; decodes to the Ogg file, encodes only Ogg input | [GitHub](https://github.com/morkt/GARbro) |
| UTAGE encrypted asset | `Utage` | `.utage` | ✅ | ✅ | — | Zero- and key-preserving XOR (self-inverse); decodes with the engine default key `InputOriginalKey`, encodes with option `key` | [GitHub](https://github.com/Bioruebe/utagedec) |
| [uuencode](https://en.wikipedia.org/wiki/Uuencoding) | `UuEncoding` | `.uue` `.uu` | ✅ | ✅ | — |  | [pubs.opengroup.org](https://pubs.opengroup.org/onlinepubs/9699919799/utilities/uuencode.html) |
| [XPK](https://en.wikipedia.org/wiki/XPK_(compression)) | `Xpk` | `.xpk` | ✅ | ✅ | — | Reads the NONE, RLEN, SQSH, NUKE and DUKE sub-libraries (other sub-libraries are refused); writes NONE and RLEN, which ancient decodes | [GitHub](https://github.com/temisu/ancient) |
| [XXencode](https://en.wikipedia.org/wiki/Xxencoding) | `XxEncoding` | `.xxe` `.xx` | ✅ | ✅ | — | Detected by extension only (the `begin` header is uuencode's); uudeview cross-decodes both directions | [Archive Team](http://fileformats.archiveteam.org/wiki/XXencode) |
| [XZ](https://en.wikipedia.org/wiki/XZ_Utils) | `Xz` | `.xz` | ✅ | ✅ | ✅ |  | [tukaani.org](https://tukaani.org/xz/xz-file-format.txt) |
| [yEnc](https://en.wikipedia.org/wiki/YEnc) | `YEnc` | `.yenc` `.uu` | ✅ | ✅ | — | `=yend` size and CRC-32 checked; read as a file, so NNTP dot-doubling is not undone | [yenc.org](http://www.yenc.org/yenc-draft.1.3.txt) |
| Yaz0 | `Yaz0` | `.yaz0` `.szs` | ✅ | ✅ | ✅ |  | [wiki.tockdom.com](https://wiki.tockdom.com/wiki/YAZ0) |
| [zlib](https://en.wikipedia.org/wiki/Zlib) | `Zlib` | `.zlib` | ✅ | ✅ | ✅ |  | [RFC](https://www.rfc-editor.org/rfc/rfc1950) |
| Zling | `Zling` | `.zling` | ✅ | ✅ | ✅ | libzling streams, byte-identical to its demo at levels 0-4 | [GitHub](https://github.com/richox/libzling) |
| [Zstandard](https://en.wikipedia.org/wiki/Zstd) | `Zstd` | `.zst` `.zstd` | ✅ | ✅ | ✅ |  | [RFC](https://www.rfc-editor.org/rfc/rfc8878) |

### 🗜️ Archive containers

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| [ACE](https://en.wikipedia.org/wiki/ACE_(compressed_file_format)) | `Ace` | `.ace` | R/W | ✅ | defrag · wipe | Reads ACE 1.0/2.0 (all modes, solid, encrypted, SFX; converted from acefile); reads multi-volume sets from the volumes after the one opened (`.c00`, `.c01`, …); writes ACE 1.0 stored/LZ77 or (method `ace2`) ACE 2.0 LZ77 behind the EXE or DELTA filter or in the SOUND (WAVE) and PIC (BMP) modes, chosen per member by size, solid and encrypted, which unace 2.5 tests and extracts | [GitHub](https://github.com/droe/acefile) |
| [afio](https://en.wikipedia.org/wiki/Afio) | `Afio` | `.afio` | WORM | ✅ | — | Writes stored members only; the per-file gzip extension is read but not written | [GitHub](https://github.com/kholtman/afio) |
| [ALZip](https://en.wikipedia.org/wiki/ALZip) | `AlZip` | `.alz` | R/W | ✅ | wipe | Reads stored, deflate, obfuscated-deflate (method 3) and ALZ-bzip2 members, ZipCrypto, CP949 names; writes stored and deflate archives (optionally encrypted) that unalz extracts, and ALZ-bzip2 members that ALZip 12.38 extracts. ALZ-bzip2 is not written into split sets, because ALZipCon cut those short; split sets (`.alz`, `.a00`, …) are read whole, from whichever volume is opened, and written with the `VolumeSize` option. Both directions are checked against ALZip 12.38: we read its sets, and its `ALZipCon` extracts ours, encrypted ones included. Obfuscated deflate (method 3, the `obfuscated-deflate` method) is written too: unar, ALZip 5.52 and Bandizip 7.38 extract ours byte-exact; no ALZip release we could run writes it, so there is no ALZip-made sample | [GitHub](https://github.com/alkegi/unalz) |
| AMPK (Amiga Pack) | `Ampk` | `.ampk` | R/W | ✅ | defrag · wipe |  | [Archive Team](http://fileformats.archiveteam.org/wiki/AmiPack) |
| [Apple Archive](https://en.wikipedia.org/wiki/Apple_Archive) | `AppleArchive` | `.aar` `.yaa` | R/W | ✅ | — | Reads raw, LZFSE, zlib, xz, LZ4 and LZBITMAP archives macOS `aa` wrote; writes raw/LZFSE/zlib that `aa` extracts | [developer.apple.com](https://developer.apple.com/documentation/applearchive) |
| [AR](https://en.wikipedia.org/wiki/Ar_(Unix)) | `Ar` | `.a` `.ar` `.deb` | R/W | ✅ | defrag · wipe |  | [freebsd.org](https://www.freebsd.org/cgi/man.cgi?query=ar&sektion=5) |
| [ARC](https://en.wikipedia.org/wiki/ARC_(file_format)) | `Arc` | `.arc` | R/W | ✅ | defrag · wipe | Also reads NoGate PAK's Crushed (10) and Distilled (11) members | [GitHub](https://github.com/hyc/arc) |
| [ARJ](https://en.wikipedia.org/wiki/ARJ) | `Arj` | `.arj` | R/W | ✅ | defrag · wipe |  | [arj.sourceforge.net](https://arj.sourceforge.net) |
| [B1](https://en.wikipedia.org/wiki/B1_(file_format)) | `B1` | `.b1` | R/W | ✅ | — | Plain, LZMA and AES-256-GCM archives b1-pack wrote, and ours that it reads; single volume only | [GitHub](https://github.com/b1-pack/b1-pack) |
| [BagIt](https://en.wikipedia.org/wiki/BagIt) | `BagIt` |  | R/W | ✅ | — | RFC 8493 bag serialized as ZIP; listing and extraction validate the manifests; bagit-python validates ours | [rfc-editor.org](https://www.rfc-editor.org/rfc/rfc8493) |
| BZA (BGA) | `Bza` | `.bza` | R/W | ✅ | — | BGA32.DLL archive of per-file bzip2 streams; BGA32.DLL 0.37 reads ours | [madobe.net](https://www.madobe.net/archiver/lib/bga32.html) |
| [Binary II](https://en.wikipedia.org/wiki/Binary_II) | `BinaryII` | `.bny` `.bqy` | R/W | ✅ | defrag · wipe |  | [mirrors.apple2.org.za](https://mirrors.apple2.org.za/ground.icaen.uiowa.edu/MiscInfo/Binary2/bin2.specs) |
| BlakHole | `BlakHole` | `.bh` | R | ✅ | — | Read-only, Deflate members; layout measured on a real sample (every CRC-32 holds): [BLAKHOLE-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/BLAKHOLE-ON-DISK.md) | [Archive Team](http://fileformats.archiveteam.org/wiki/BlakHole) |
| C64/C128 SFX | `C64Sfx` | `.sfx` | R | ✅ | — | Chris Smeets' self-extracting LHA (-lh1-); unar extracts the same bytes; read-only because the extractor stub is not ours to ship | [unusedino.de](http://unusedino.de/ec64/technical/formats/sfx.html) |
| [CAB](https://en.wikipedia.org/wiki/Cabinet_(file_format)) | `Cab` | `.cab` | R/W | ✅ | defrag · wipe |  | [cabextract.org.uk](https://www.cabextract.org.uk/libmspack/) |
| [CB7](https://en.wikipedia.org/wiki/Comic_book_archive) | `Cb7` | `.cb7` | R/W | ✅ | defrag · wipe | 7z-backed comic book archive | [7-zip.org](https://www.7-zip.org/7z.html) |
| [CBA](https://en.wikipedia.org/wiki/Comic_book_archive) | `Cba` | `.cba` | R/W | ✅ | — | ACE-backed comic book archive; acefile reads ours | [GitHub](https://github.com/droe/acefile) |
| [CBR](https://en.wikipedia.org/wiki/Comic_book_archive) | `Cbr` | `.cbr` | R/W | ✅ | defrag · wipe | RAR-backed comic book archive | [rarlab.com](https://www.rarlab.com/technote.htm) |
| [CBT](https://en.wikipedia.org/wiki/Comic_book_archive) | `Cbt` | `.cbt` | R/W | ✅ | — | tar-backed comic book archive; 7-Zip reads ours and we read 7-Zip's | [pubs.opengroup.org](https://pubs.opengroup.org/onlinepubs/9799919799/utilities/pax.html) |
| [CBZ](https://en.wikipedia.org/wiki/Comic_book_archive) | `Cbz` | `.cbz` | R/W | ✅ | defrag · wipe | ZIP-backed comic book archive | [pkware.cachefly.net](https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT) |
| [CHM](https://en.wikipedia.org/wiki/Microsoft_Compiled_HTML_Help) | `Chm` | `.chm` | R/W | ✅ | defrag · wipe | Reads HTML Help Workshop files as 7-Zip does (LZX window and reset interval from the control data); writes stored or LZX files 7-Zip extracts | [cabextract.org.uk](https://www.cabextract.org.uk/libmspack/) |
| [Compact Pro](https://en.wikipedia.org/wiki/Compact_Pro) | `CompactPro` | `.cpt` | R/W | ✅ | wipe | Reads RLE and LZH+RLE forks (converted from XADMaster), resource forks as name.rsrc, and encrypted entries with their password (cipher converted from MacExtract; a wrong password is refused; decryption verified against MacExtract (rev 4b507c2…) only; no real Compact Pro-encrypted sample); writes RLE-only, unencrypted archives unar extracts | [GitHub](https://github.com/MacPaw/XADMaster) · [MacExtract](https://github.com/uzTools/MacExtract) |
| [CPIO](https://en.wikipedia.org/wiki/Cpio) | `Cpio` | `.cpio` | R/W | ✅ | defrag · wipe | Reads and writes all four header variants — binary (both byte orders), `odc`, `newc` and `crc`, the last with its payload checksum verified; the `Format` option picks one and edits keep the archive's own | [pubs.opengroup.org](https://pubs.opengroup.org/onlinepubs/9699919799/utilities/pax.html) |
| [DAR (Disk ARchive)](https://en.wikipedia.org/wiki/Dar_(disk_archiver)) | `Dar` | `.dar` | R/W | ✅ | — | Reads formats 8.1–11.3, each verified on archives the dar release that writes it produced (2.4.24 to 2.8.6): single and multi-slice, tape marks, gzip / bzip2 / xz / zstd / lz4 / lzo in streaming or block mode, sparse files, hard links, members of any size streamed to disk; password encryption (scrambling, Blowfish, AES-256, Twofish-256, Serpent-256, Camellia-256 under argon2 or PBKDF2) read and written; archives for GnuPG recipients (RSA or cv25519) read with an exported secret key and written to exported public keys (`GnuPgRecipients`), dar restoring ours; signed archives (`--sign`) verified and written (`GnuPgSigner`). Writes 11.3 archives (stored, gzip, bzip2, xz, zstd, lz4), one slice or sliced at `SliceSize` / `FirstSliceSize`, with or without `TapeMarks`, streaming file data in bounded memory, with symlinks, uid/gid, permissions and times; dar 2.7.13 and 2.8.6 accept them (`dar -t`, `--sequential-read`) and restore them byte for byte. Edits in place (add, replace, remove) under the archive's own settings, kept entries carried over byte for byte with their extended attributes, Linux FSAs and hard links (dar restores all of them from edited archives it made of an ext4 tree). Layout: [DAR-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/DAR-ON-DISK.md) | [dar.linux.free.fr](http://dar.linux.free.fr) |
| DCS (Amiga) | `Dcs` | `.dcs` | R | ✅ | — | Read-only floppy archives (Device Compression System): one XPK stream per cylinder; byte-exact on archives DCS 0.10 wrote with NUKE, RLEN, several methods at once and a partial cylinder range. Encrypted archives and other XPK sub-libraries are refused | [DCS-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/DCS-ON-DISK.md) |
| [DiskDoubler](https://en.wikipedia.org/wiki/DiskDoubler) | `DiskDoubler` | `.dd` `.sea` | WORM | — | wipe | Per-file compressor and its DDAR/DDA2 archives (folders included). Reads methods 0, 1, 2, 5, 6, 7, 8 (Compact Pro) and 9 and delta type 1, refuses 3, 4 and 10; writes a stored single file | [GitHub](https://github.com/MacPaw/XADMaster) |
| [DMS](https://en.wikipedia.org/wiki/Disk_Masher_System) | `Dms` | `.dms` | WORM | ✅ | defrag | Reads every mode (stored, Simple, Quick, Medium, Deep, Heavy 1/2) with the decompressor state carried from track to track, plus password decryption, banner and FILE_ID.DIZ texts; Medium and Heavy 2 match xdms on real Aminet archives. Writes stored and RLE tracks that `xdms t` accepts | [GitHub](https://github.com/MacPaw/XADMaster/blob/master/libxad/clients/DMS.c) |
| [EGG (ALZip)](https://en.wikipedia.org/wiki/EGG_(file_format)) | `Egg` | `.egg` | WORM | ✅ | defrag | Split sets (`name.vol1.egg`, …) are read whole, from whichever volume is opened, at every method, and written with the `VolumeSize` option. Writes store, deflate, bzip2 and LZMA, optionally encrypted with ZIP 2.0, AES-128/256 or LEA-128/256. Both directions are checked against ALZip 12.38: we read its sets, and its `ALZipCon` extracts every method and cipher we write. AZO and solid are read only | [GitHub](https://github.com/alkegi/docs/blob/master/egg.md) |
| [ESD](https://en.wikipedia.org/wiki/Windows_Imaging_Format) | `Esd` | `.esd` | WORM | ✅ | wipe | Solid LZMS WIM; created images carry a metadata resource but entries re-list as resources | [Microsoft Learn](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/wim-and-esd-windows-image-files-overview) |
| [FreeArc](https://en.wikipedia.org/wiki/FreeArc) | `FreeArc` | `.arc` | R/W | ✅ | defrag · wipe | Reads FreeArc 0.67 archives; decodes storing, lzma, Tornado, PPMd and GRZip blocks, also behind the rep, delta, exe, LZP and dict filters and inside 4x4, so every default mode extracts, and decrypts AES, Blowfish, Serpent and Twofish stages (data and `-hp` headers) given the password; `mm` and external compressors are refused. Writes storing/lzma archives that FreeArc 0.67 extracts byte-identically. Layout: [FREEARC-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/FREEARC-ON-DISK.md) | [GitHub](https://github.com/Bulat-Ziganshin/FA) |
| HA | `Ha` | `.ha` | R/W | ✅ | defrag · wipe | CPY, ASC and HSC; writes HSC byte-identical to ha.exe 0.999b; Unix special files (devices, FIFOs, sockets, symbolic links) list with their kind and link text, `HaReader.ReadSpecial` decodes device numbers, and edits keep them byte for byte; spec in docs/HA-ON-DISK.md | [Archive Team](http://fileformats.archiveteam.org/wiki/HA) |
| GZA (BGA) | `Gza` | `.gza` | R/W | ✅ | — | BGA32.DLL archive of per-file gzip members; BGA32.DLL 0.37 reads ours | [madobe.net](https://www.madobe.net/archiver/lib/bga32.html) |
| [IFF CDAF](https://en.wikipedia.org/wiki/Interchange_File_Format) | `IffCdaf` | `.cdaf` | R/W | ✅ | defrag · wipe |  | [Aminet](https://aminet.net) |
| [KGB Archiver](https://en.wikipedia.org/wiki/KGB_Archiver) | `Kgb` | `.kgb` | R/W | — | — | KGB Archiver 1.0: PAQ6 context mixing at memory levels 0-9; Debian's kgb extracts what we write and our encoder reproduces its archives byte for byte. The format stores no checksum | [KGB-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/KGB-ON-DISK.md) |
| [LBR](https://en.wikipedia.org/wiki/LBR_(file_format)) | `Lbr` | `.lbr` | R/W | ✅ | defrag · wipe |  | [gaby.de](http://www.gaby.de/cpm/manuals/archive/lbr.txt) |
| LBR (Commodore) | `CommodoreLbr` |  | R/W | ✅ | — | C64 Library containers (DWB signature); found by signature, as `.lbr` is the CP/M library's | [unusedino.de](http://unusedino.de/ec64/technical/formats/lbr.html) |
| [lrzip](https://en.wikipedia.org/wiki/Rzip#lrzip) | `Lrzip` | `.lrz` | WORM | ✅ | defrag | LZMA-wrapped subtype only; other lrzip subtypes are rejected; single data member | [GitHub](https://github.com/ckolivas/lrzip) |
| Lynx (Commodore) | `Lynx` | `.lnx` | R/W | ✅ | defrag · shrink · wipe | Stored entries only | [Archive Team](http://fileformats.archiveteam.org/wiki/Lynx_(Commodore_64)) |
| [LHA / LZH](https://en.wikipedia.org/wiki/LHA_(file_format)) | `Lzh` | `.lzh` `.lha` | R/W | ✅ | defrag · wipe | -lh2-, -lh3-, -lhx-, LHARK's -lk7-, -pm1- and -pm2- are read-only; self-extractors (DOS `.exe`) open behind their stub and are not edited | [GitHub](https://github.com/jca02266/lha) |
| LhF (Amiga) | `Lhf` | — | R | — | — | Read-only LhF 1.03 archives (magic `LhF\0`; LhF's `.f` is shared with Freeze): packed and stored files, empty directories, protection bits, file notes and dates; byte-identical to the sources and to LhF's own extraction. Dates are reported as LhF stores them, one day late from March 2000 on | [LHF-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/LHF-ON-DISK.md) |
| [LZX (Amiga)](https://en.wikipedia.org/wiki/LZX) | `LzxAmiga` | `.lzx` | R/W | ✅ | defrag · wipe |  | [Aminet](https://aminet.net) |
| MCM | `Mcm` | `.mcm` | WORM | ✅ | — | mcm 0.84 (Mathieu Chartier): reads every archive it writes — turbo, fast, mid, high, simple and store, text blocks with the word dictionary, binary blocks with the x86 filter, Wav16 blocks — including two kinds mcm restores wrongly itself; writes mcm's own bytes, except that blocks mcm could not read back (Wav16, long unmatched binary) are coded so it can. `-x` (mcm crashes writing it) and memory levels 10–11 are refused. Layout: [MCM-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/MCM-ON-DISK.md) | [GitHub](https://github.com/mathieuchartier/mcm) |
| [mtree](https://man.freebsd.org/cgi/man.cgi?query=mtree&sektion=5) | `Mtree` | `.mtree` | WORM | ✅ | — | Filesystem metadata manifest; does not embed file bodies, so CWB does not dereference `contents=` host paths | [FreeBSD mtree(5)](https://man.freebsd.org/cgi/man.cgi?query=mtree&sektion=5) |
| [NuFX / ShrinkIt](https://en.wikipedia.org/wiki/ShrinkIt) | `NuFx` | `.shk` `.sdk` `.bxy` | R/W | ✅ | defrag · shrink · wipe |  | [nulib.com](https://nulib.com/library/FTN.e08002.htm) |
| Now Compress | `NowCompress` | `.now` | WORM | ✅ | — | Folders, resource forks as `.rsrc`; reads all four block codings; writes stored and LZSS blocks that unar 1.10.7 extracts fork for fork; empty files only after every file with content; MacRoman file names; other Macintosh name encodings are not guessed ([notes](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/NOW-COMPRESS-ON-DISK.md)) | [GitHub](https://github.com/MacPaw/XADMaster) |
| PackDev (Amiga) | `PackDev` | `.pkd` `.dsq` | R | ✅ | — | Read-only device images, both header versions, stored or XPK-packed (buffer checksums verified): free blocks from the block map come back as zeros, sector labels are skipped. Proven on 7 real images whose AmigaDOS volumes come out intact and on NUKE, SQSH, RLEN and stored images PackDev 1.9 wrote, which rebuild their floppy. Other XPK sub-libraries are refused | [GitHub](https://github.com/MacPaw/XADMaster/blob/master/libxad/clients/PackDev.c) |
| PackDisk (Amiga) | `PackDisk` | — | R | ✅ | — | Read-only floppy archives (magic `DISKPACK`; PackDisk writes no extension): stored or XPK-packed cylinders; byte-exact on archives PackDisk 1.1 wrote in modes 1 and 2. Cylinders that modes 3–6 pack with BLZW, HUFF, IMPL or SHRI are refused | [GitHub](https://github.com/MacPaw/XADMaster/blob/master/libxad/clients/PackDisk.c) |
| [paq8l](https://en.wikipedia.org/wiki/PAQ) | `Paq8l` | `.paq8l` | WORM | ✅ | — | Matt Mahoney's paq8l (2007) at levels 0-9: every model (orders, match, words, records, sparse, indirect, DMC, x86, fax, BMP/TIFF, baseline JPEG), the EXE and JPEG block segmentation and the E8/E9 transform. Archives are byte-identical to paq8l's own in both directions; memory 35 MB at level 1 to 1.6 GB at level 8 | [mattmahoney.net](https://mattmahoney.net/dc/paq.html) |
| PackIt | `PackIt` | `.pit` | R/W | ✅ | defrag · wipe | Reads stored and Huffman entries, writes stored; encrypted entries are refused | [GitHub](https://github.com/MacPaw/XADMaster) |
| [PEA](https://peazip.github.io/pea-file-format.html) | `Pea` | `.pea` | R/W | ✅ | — | Single files and volume sets (`name.000001.pea`, …); every compression level and check algorithm; AES, Twofish and Serpent EAX (128/256-bit), AES-HMAC and the TRI/SRI/HRI triple cascades (strength 0-7), read and written; single files and volume sets edited in place (add, replace, remove) with their settings, encryption, volume size and kept objects unchanged | [peazip.github.io](https://peazip.github.io/pea-file-format.html) |
| Quadruple D | `QuadrupleD` | `.qda` | R | ✅ | — | Read-only QDA0 game archives: stored or byte-pair-encoded (Gage BPE, 32-bit block lengths) files | [Wikipedia (byte pair encoding)](https://en.wikipedia.org/wiki/Byte_pair_encoding) |
| [RAR](https://en.wikipedia.org/wiki/RAR_(file_format)) | `Rar` | `.rar` `.partN.rar` `.r00` | R/W | ✅ | wipe | Reads RAR 1.3/1.4 (`RE~^`), 1.5-4.x and RAR 5 incl. volume sets, SFX, all four ciphers (RAR 1.3/1.5, 2.0, AES-128, AES-256 with `-hp`), BLAKE2sp, links and NTFS streams, checked against archives from DOS RAR 1.40 to rar 7.12; writes RAR 5, RAR 4 (2.9 format), RAR 2.0 and RAR 1.5 (stored) archives, volumes and AES encryption that unrar, rar and 7-Zip extract. Recovery records and recovery volumes (`.rev`) are written, checked and used for repair (`RarRecovery`, `RarRecoveryVolumes`; rar repairs ours and we repair rar's). RAR 7 large-dictionary streams are not written; algorithm v1 is refused on read | [rarlab.com](https://www.rarlab.com/technote.htm) |
| Self Dissolving ARChive (C64) | `Sda` | `.sda` | R | ✅ | — | Read-only C64/C128 ARC behind its 6502 extractor: stored, packed, squeezed, crunched, squashed; checksum-verified. Layout: [C64-ARC-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/C64-ARC-ON-DISK.md) | [cbmconvert](https://github.com/dr-m/cbmconvert) |
| [SeqBox](https://github.com/MarcoPon/SeqBox) | `SeqBox` | `.sbx` | WORM | ✅ | — | Single-file recoverable container; versions 1-4, metadata block optional | [GitHub](https://github.com/MarcoPon/SeqBox) |
| [7z](https://en.wikipedia.org/wiki/7z) | `SevenZip` | `.7z` | R/W | ✅ | compress · wipe | Reads and writes 7-Zip's coder graphs (BCJ2, branch filters, Delta, Swap, AES content and header encryption); also reads Deflate64 and ARM64 / RISC-V; 7-Zip-zstd's Zstandard / Brotli / LZ4 / LZ5 / Lizard coders and PPMd (03 04 01) both ways | [7-zip.org](https://www.7-zip.org/7z.html) |
| [SHAR](https://en.wikipedia.org/wiki/Shar) | `Shar` | `.shar` `.sh` | R/W | ✅ | defrag | Add appends in place; Remove re-emits the script from the survivors | [gnu.org](https://www.gnu.org/software/sharutils/) |
| [Spark (RISC OS)](https://en.wikipedia.org/wiki/ARC_(file_format)) | `Spark` | `.spk` `.spark` | R/W | ✅ | defrag · wipe |  | [Archive Team](http://fileformats.archiveteam.org/wiki/Spark) |
| [Split File (.001)](https://en.wikipedia.org/wiki/File_spanning) | `SplitFile` | `.001` | WORM | ✅ | — |  | [Wikipedia](https://en.wikipedia.org/wiki/File_spanning) |
| [SQX](https://en.wikipedia.org/wiki/SQX) | `Sqx` | `.sqx` | R/W | ✅ | defrag · wipe | Formats 1.1 and 2.0, stored and LZ77 + Huffman (methods 1-4, solid, multimedia blocks, delta and x86 filters, distance codes per dictionary size), self-extracting archives; Squeez CommandLine 5.2 reads ours and we read its, files of several hundred KB included; read-only audio (method 5, 8/16-bit mono and stereo WAV, formats 1.1 and 2.0), text (method 6, PPMd var. I) and ultra (method 7, LZ77 + range coder); with the password, AES-encrypted files and Blowfish-encrypted headers ([notes](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/SQX-ENCRYPTION-ON-DISK.md)); multi-volume sets opened at their first volume ([notes](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/SQX-VOLUMES-ON-DISK.md)); `SqxRecovery` writes external recovery records (`.sqr`) and, through the writer's `recoveryLevel` (or `FormatSpecific["recovery"]`), internal ones, both byte for byte as Squeez does and repairs archives from internal or external ones ([notes](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/SQX-RECOVERY-ON-DISK.md)) | [encode.su](https://encode.su/threads/1290-SQX-(by-SpeedProject)) |
| [StuffIt](https://en.wikipedia.org/wiki/StuffIt) | `StuffIt` | `.sit` | R/W | ✅ | defrag · wipe | Classic SIT! and StuffIt 5 read (methods 0/1/2/3/5/6/8/13/14/15, folders, resource forks as `.rsrc`); writes classic and StuffIt 5 archives with store, RLE, method 13 (LZ+Huffman) or method 15 (Arsenic), checked by unar; StuffIt 5 (RC4) and classic password encryption read and written; an encrypted classic archive is a MacBinary file, since its key check lives in the resource fork; segmented sets (`name.sit`, `name.sit.2`, …, 100-byte part headers) read from any part and written with the `VolumeSize` option, verified with unar on our own sets (no real sample) | [GitHub](https://github.com/MacPaw/XADMaster) |
| [StuffIt X](https://en.wikipedia.org/wiki/StuffIt) | `StuffItX` | `.sitx` | WORM | ✅ | — | Reads Brimstone, Cyanide, Darkhorse, Deflate, Blend, Iron and stored streams behind the English or x86 preprocessor, folders, resource forks as `.rsrc`, every stream CRC-checked; writes stored, Deflate, Brimstone (PPMd), Darkhorse, Cyanide, Blend, Obscured (RC4) or Iron streams, optionally behind the English or x86 preprocessor, that The Unarchiver extracts (StuffIt Expander 2011 expands them too; Cyanide streams equal StuffIt's own byte for byte); reads AES, Blowfish, DES and RC4 encrypted streams and catalogs given the password and writes encrypted streams under any of the four (StuffIt Expander 2011 expands them), and restores method-7 (JPEG recompression) files byte for byte | [GitHub](https://github.com/MacPaw/XADMaster), [KaitoKit](https://github.com/shunnag/KaitoKit) |
| [Split WIM (.swm)](https://en.wikipedia.org/wiki/Windows_Imaging_Format) | `Swm` | `.swm` `.swm2` `.swm3` `.swm4` … | WORM | ✅ | wipe | Reads wimlib-written sets from part 1 with its siblings beside it; `SwmFormatDescriptor.CreateSplit` writes multi-part sets that wimlib-imagex verifies and applies (XPRESS, LZX, LZMS, none); the generic single-stream Create writes a one-part set | [Microsoft Learn](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/wim-and-esd-windows-image-files-overview) |
| [T64 (Commodore tape image)](https://en.wikipedia.org/wiki/T64_(file_format)) | `T64` | `.t64` | R/W | ✅ | defrag · wipe |  | [vice-emu.sourceforge.net](https://vice-emu.sourceforge.io/) |
| [TAR](https://en.wikipedia.org/wiki/Tar_(computing)) | `Tar` | `.tar` | R/W | ✅ | shrink · wipe |  | [pubs.opengroup.org](https://pubs.opengroup.org/onlinepubs/9699919799/utilities/pax.html) |
| [UltraCompressor II](http://fileformats.archiveteam.org/wiki/UltraCompressor_II) | `Uc2` | `.uc2` `.pu2` | WORM | ✅ | — | Reads every UC2 release (masters, delta, turbo, long names); writes UC2 r2-readable archives with one custom master | [GitHub](https://github.com/klauspost/uc2/blob/main/docs/format.md) |
| [UHARC](https://en.wikipedia.org/wiki/UHarc) | `Uharc` | `.uha` | R/W | ✅ | — | UHARC 0.6: store, RLE, LZ78, LZP, PPM and ALZ with its multimedia predictors, executable/multimedia filters, passwords and SFX, checked against uharc.exe; UHARC 0.4 store, RLE, LZW, LZP, PPM and ALZ archives (with the multimedia predictors and passwords), checked against the 0.4 tool; UHARC 0.3 store, RLE, LZW, LZP, PPM and ALZ archives, checked against the 0.3 tool and unuharc_recon; UHARC 0.2 archives (all modes the 0.2 tool writes). Writes 0.6 archives in every method (store, RLE, LZ78, LZP, PPM, ALZ), 0.4 and 0.3 archives in store, RLE, LZW, LZP, PPM and ALZ, and 0.2 archives (store, RLE, LZW, main coder), with passwords, the fax-page, multimedia and executable filters, the multimedia predictors for BMP and WAV in ALZ and PPM, text files as PPM text streams with UHARC's word transform, and behind UHARC's SFX stub, that uharc.exe extracts byte for byte; adds, replaces and removes files of archives of every version by rebuilding them with their own method, password and stub, which each version's tool extracts | [Archive Team](http://fileformats.archiveteam.org/wiki/UHARC) |
| [WIM](https://en.wikipedia.org/wiki/Windows_Imaging_Format) | `Wim` | `.wim` `.swm` `.esd` | WORM | ✅ | wipe | LZX / XPRESS / LZMS paths; kept create-only because an append edit would break the checksum chain | [wimlib.net](https://wimlib.net/) |
| Wrapster | `Wrapster` |  | WORM | ✅ | defrag · wipe | MP3-wrapper archive carrying one member; stays WORM by design | [Archive Team](http://fileformats.archiveteam.org/wiki/Wrapster) |
| X-Mash (Amiga) | `XMash` | `.xms` | R | ✅ | — | Read-only floppy archives: XPK-packed track blocks, banner and FILE_ID.DIZ texts; byte-exact on archives X-Mash 1.2 wrote with NUKE, SQSH and RLEN. Detected by magic only (`.xms` is shared). Other XPK sub-libraries are refused | [GitHub](https://github.com/MacPaw/XADMaster/blob/master/libxad/clients/xMash.c) |
| [XAR](https://en.wikipedia.org/wiki/Xar_(archiver)) | `Xar` | `.xar` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/mackyle/xar) |
| [ZIP](https://en.wikipedia.org/wiki/ZIP_(file_format)) | `Zip` | `.zip` `.zipx` | R/W | ✅ | compress · repack · shrink · wipe | Store, Deflate, Deflate64, Shrink, Reduce, Implode, BZip2, LZMA, XZ, PPMd, Zstd; ZipCrypto, WinZip AES and PKWARE strong encryption (password AES or 3DES-168) | [pkware.cachefly.net](https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT) |
| [ZOO](https://en.wikipedia.org/wiki/Zoo_(file_format)) | `Zoo` | `.zoo` | R/W | ✅ | defrag · wipe | Store, LZW, LZH | [Archive Team](http://fileformats.archiveteam.org/wiki/ZOO) |
| ZAP (Amiga) | `Zap` | `.zap` | WORM | ✅ | — | ZAP 1.41 floppy archives: ten LZ77 + run-length blocks of eight cylinders and an optional banner; byte-exact on archives ZAP 1.41 wrote, and ZAP 1.41 unpacks ours to the source floppy byte for byte. A floppy whose blocks do not shrink is refused (ZAP cannot unpack stored blocks) | [ZAP-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/ZAP-ON-DISK.md) |
| Zoom (Amiga) | `Zoom` | `.zom` | R | ✅ | — | Read-only floppy archives, ZOM5 and the older ZOOM: LZHUF and run-length cylinders, sector labels, attached text; every header, record and payload check verified on 30 real archives. Encrypted archives are refused | [GitHub](https://github.com/MacPaw/XADMaster/blob/master/libxad/clients/Zoom.c) |
| [ZPAQ](https://en.wikipedia.org/wiki/ZPAQ) | `Zpaq` | `.zpaq` | R/W | ✅ | defrag | Journaling (versions, deduplicated fragments) and streaming layouts, methods 0-5 and explicit `x` methods, full ZPAQL; zpaq 7.15 extracts what we write. Encrypted (`-key`), multi-part (`arc???`) and indexed (`-index`) archives are read and written: Create with a password encrypts; adding and removing append a version (earlier versions stay byte for byte), in place, as the next part of a set, or as the next part written from an index alone with the index updated; `ZpaqIndex.Write` writes the index zpaq writes | [ZPAQ Level 2 spec](https://mattmahoney.net/dc/zpaq206.pdf) |

### 🧬 Structured data and registry

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| JSON | `Json` | `.json` | WORM | ✅ | — | RFC 8259 object/array projection; CWB-created binary leaves use a versioned base64 envelope. Writer pinned byte-for-byte against CPython `json.dumps(obj, indent=2)`; reader against a document CPython wrote | [RFC 8259](https://www.rfc-editor.org/rfc/rfc8259) |
| XML | `Xml` | `.xml` | WORM | ✅ | — | XML 1.0 projection with DTD/external-entity resolution disabled; CWB creation uses a namespaced archive envelope. Reader pinned against a document Python's ElementTree wrote; the writer has no byte-parity gate, because no two XML writers agree on declaration quoting and namespace placement, and is instead checked live against a real parser in the advisory tier | [W3C XML 1.0](https://www.w3.org/TR/xml/) |
| MessagePack | `MessagePack` | `.msgpack` `.mpk` | WORM | ✅ | — | Maps, arrays, scalars and extension payloads; managed reader/writer. Writer pinned byte-for-byte against python-msgpack `packb`; reader against a vector covering nil/bool, the whole integer width ladder, float32 and float64, the str-vs-bin split, nesting, and ext types including timestamp | [MessagePack specification](https://github.com/msgpack/msgpack/blob/master/spec.md) |
| Python pickle | `Pickle` | `.pkl` `.pickle` | WORM | ✅ | — | Non-executing opcode VM; never imports modules or invokes `GLOBAL` / `REDUCE` / `BUILD` callables. Reads protocols 0-5, each pinned against output CPython wrote; writes protocol 4, pinned byte-for-byte against `pickle.dumps(obj, protocol=4)` | [Python](https://docs.python.org/3/library/pickle.html) |
| Perl Storable | `Storable` | `.storable` `.sto` | WORM | ✅ | — | Safe portable/network-order subset; executable, blessed and tied forms are rejected. Both directions pinned against real Perl `nstore` output | [Perl Storable](https://perldoc.perl.org/Storable) |
| MS-NRBF / BinaryFormatter | `Nrbf` | `.nrbf` | WORM | ✅ | — | Non-instantiating MS-NRBF reader; no assembly loading, constructors or callbacks, pinned against streams .NET `BinaryFormatter` wrote. Creation serializes one `object[]` of paths and `byte[]`s (directories as `null`), byte-identical to `BinaryFormatter.Serialize` for that array; any other graph is listed record by record | [MS-NRBF](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-nrbf/) |
| Windows Registry export | `Reg` | `.reg` | WORM | ✅ | — | Offline `REGEDIT4` / Registry Editor text interchange; never touches the live registry. Writer pinned byte-for-byte against `reg.exe export`, BOM, CRLF and 80-column hex continuation included; reader against an export covering `REG_SZ`, `REG_EXPAND_SZ`, `REG_MULTI_SZ`, `REG_DWORD`, `REG_QWORD` and wrapped `REG_BINARY` | [Microsoft](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/reg-export) |
| Windows 9x Registry hive (CREG) | `Creg` | `.dat` `.dao` `.pol` | WORM | ✅ | — | Writes canonical hives from nested directories and binary values (all values become `REG_BINARY`); only Latin-1 names and 16-bit value payloads are accepted. CREG carries no timestamps; reserved fields are emitted as zero. Reader gated on a real `USER.DAT`: all 2305 entries, names resolved by RGDB record identifier, 0xffff read as "no key-name entry". Writer checked by libyal libcreg (`pycreg`), which opens our hives uncorrupted and finds exactly the keys, types and bytes we wrote; root-level values are refused, the root key having no key-name record. No Windows 9x acceptance is claimed | [libcreg format notes](https://github.com/libyal/libcreg/blob/main/documentation/Windows%209x%20Registry%20File%20(CREG)%20format.asciidoc) |
| Windows NT-family Registry hive (REGF) | `Regf` | `.hiv` `.hive` `.hve` | R | ✅ | — | REGF 1.1–1.6, including legacy NT and modern standard/latest layouts; read-only, because `reg.exe save` needs `SeBackupPrivilege` and no gateable writer oracle exists. Reader gated on a real `NTUSER.DAT`: all 3906 entries | [Microsoft Registry files](https://learn.microsoft.com/en-us/windows/win32/sysinfo/registry-hive) |

### 📦 Software packages and installers

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| [AAR (Android library)](https://developer.android.com/studio/projects/android-library#aar-contents) | `Aar` | `.aar` | R/W | ✅ | defrag · wipe |  | [developer.android.com](https://developer.android.com/studio/projects/android-library#aar-contents) |
| [Android App Bundle / split APK](https://en.wikipedia.org/wiki/Android_App_Bundle) | `AndroidBundle` | `.aab` `.apks` | R/W | ✅ | defrag · wipe |  | [developer.android.com](https://developer.android.com/guide/app-bundle) |
| Android OTA payload | `AndroidOta` |  | WORM | ✅ | — | Create emits a whole-image payload; it re-lists as payload blobs, not files | [source.android.com](https://source.android.com/docs/core/ota) |
| [APK](https://en.wikipedia.org/wiki/Apk_(file_format)) | `Apk` | `.apk` | R/W | ✅ | defrag · wipe |  | [developer.android.com](https://developer.android.com/guide/components/fundamentals) |
| [APK native libraries](https://en.wikipedia.org/wiki/Apk_(file_format)) | `ApkNativeLibs` |  | WORM | ✅ | wipe | Pseudo-archive over lib/<abi>/*.so | [developer.android.com](https://developer.android.com/ndk/guides/abis) |
| [AppImage](https://en.wikipedia.org/wiki/AppImage) | `AppImage` | `.AppImage` `.appimage` | WORM | ✅ | — | ELF stub plus appended SquashFS; creation delegates to the SquashFS writer | [GitHub](https://github.com/AppImage/AppImageSpec) |
| [APPX](https://en.wikipedia.org/wiki/Appx) | `Appx` | `.appx` `.msix` | R/W | ✅ | defrag · wipe |  | [Microsoft Learn](https://learn.microsoft.com/en-us/windows/msix/) |
| [Android resources.arsc](https://en.wikipedia.org/wiki/Apk_(file_format)) | `Arsc` | `.arsc` | R | ✅ | — |  | [android.googlesource.com](https://android.googlesource.com/platform/frameworks/base/+/master/libs/androidfw/include/androidfw/ResourceTypes.h) |
| Electron asar | `Asar` | `.asar` | WORM | ✅ | — | JSON header plus concatenated payload | [GitHub](https://github.com/electron/asar) |
| BitRock InstallBuilder | `BitRock` |  | R | ✅ | — | Metakit VFS with LZMA payloads | [installbuilder.com](https://installbuilder.com) |
| [Rust crate](https://en.wikipedia.org/wiki/Cargo_(software)) | `Crate` | `.crate` | WORM | ✅ | — | tar.gz with the crate directory layout | [doc.rust-lang.org](https://doc.rust-lang.org/cargo/reference/registries.html#publish) |
| [CRX](https://en.wikipedia.org/wiki/Google_Chrome#Extensions) | `Crx` | `.crx` | WORM | ✅ | defrag · wipe | CRX3 envelope creation is unsigned and not browser-trusted | [chromium.googlesource.com](https://chromium.googlesource.com/chromium/src/+/main/components/crx_file/) |
| Clickteam Install Creator | `ClickteamInstaller` |  | R | — | — | Installed files of setup executables (file list layouts 2.0 to 4.0; stored, zlib or bzip2), zlib members checked against their Adler-32; converted from cicdec and checked against it on real installers. Encrypted and multi-product installers and external `.Dnn` data files are refused | [GitHub](https://github.com/Bioruebe/cicdec) |
| [Debian .deb](https://en.wikipedia.org/wiki/Deb_(file_format)) | `Deb` | `.deb` | R/W | ✅ | defrag · wipe |  | [debian.org](https://www.debian.org/doc/debian-policy/) |
| [EAR](https://en.wikipedia.org/wiki/EAR_(file_format)) | `Ear` | `.ear` | R/W | ✅ | defrag · wipe |  | [jakarta.ee](https://jakarta.ee/specifications/platform/) |
| Enigma Virtual Box | `EnigmaVirtualBox` |  | R | ✅ | — | Files and folders boxed into an executable, stored or aPLib-chunked, current and legacy (EVB 7.80) table layouts; checked against evbunpack. No virtual registry, no external `.dat` packages | [enigmaprotector.com](https://enigmaprotector.com/en/aboutvb.html) |
| [Ruby gem](https://en.wikipedia.org/wiki/RubyGems) | `Gem` | `.gem` | WORM | ✅ | — | TAR with gzip-compressed metadata and data members | [docs.ruby-lang.org](https://docs.ruby-lang.org/en/3.0/Gem/Format.html) |
| [IExpress](https://en.wikipedia.org/wiki/IExpress) | `IExpress` |  | R | ✅ | — | Files of the cabinet in the `CABINET` resource, plus the package text resources; checked against expand.exe | [Microsoft Learn](https://learn.microsoft.com/windows/win32/msi/cabinet-files) |
| [Inno Setup](https://en.wikipedia.org/wiki/Inno_Setup) | `InnoSetup` |  | WORM | ✅ | — | [Files] of setup data 1.2.10 (the 16-bit installers of Inno Setup 1.2.x, checked against innoextract on an installer COMPIL16 1.2.16 built) and 1.3 – 7.1.1, stored/zlib/bzip2/LZMA/LZMA2, embedded or setup-N.bin slices, every file checksum-verified; checked against innoextract up to 6.0 and by the stored SHA-256 of every file of the official 6.4.3, 7.1.0 and 7.1.1 installers. Encrypted files open with the installer's password (ARC4 with MD5 or SHA-1 before 6.4, XChaCha20 with PBKDF2-SHA256 from 6.4, `Encryption=full` headers from 6.5), checked against innoextract up to 6.0 and against the compiled payload for 6.4.3, 6.5.4 and 7.1.1; a missing or wrong password is refused before anything is decrypted. Writes installers, stored or LZMA2, on the loader and setup program of an installed Inno Setup 6.0 to 7.1.1, in each release's own setup data layout (the headers byte for byte what that release's ISCC writes for the same script); run with `/VERYSILENT /DIR=` under wine they install exactly the given files, and innoextract extracts the 6.0 ones | [jrsoftware.org](https://jrsoftware.org/isinfo.php) |
| [Installer VISE](https://en.wikipedia.org/wiki/Installer_VISE) | `InstallerVise` |  | R | — | — | Classic Mac OS installers, VISE 3.0 to 8.5, from MacBinary or BinHex or a data fork with its `._name`/`.rsrc` sidecar; data forks under their catalog paths, resource forks as `name.rsrc`, each checked against its catalog CRC-32; converted from unvise and checked against it on 36 real installers | [GitHub](https://github.com/timdoug/unvise/blob/main/FORMAT.md) |
| [InstallShield](https://en.wikipedia.org/wiki/InstallShield) cabinet | `InstallShieldCab` | `.hdr` | R | ✅ | — | data1.hdr + dataN.cab sets, InstallShield 5 and later: split volumes, obfuscation, both chunk layouts, loose files beside the cabinet; checked against unshield | [GitHub](https://github.com/twogood/unshield) |
| [install4j](https://en.wikipedia.org/wiki/Install4j) | `Install4j` |  | R | — | — | Installers built with install4j 5.1 to 11: the data archives (ZIP, stored or LZMA, the installed files inside) and the launcher block; converted from Observer, checked against liblzma and zipfile on ej-technologies' own installers. The launcher block is not taken apart | [GitHub](https://github.com/lazyhamster/Observer) |
| Gentee installer (CreateInstall) | `GenteeInstaller` |  | R | — | — | Setups built on Gentee's launcher (CreateInstall 6.0 to 8.5): runtime, script, the setup's own files and the installed files of its GEA archives (stored, LZGE or PPMd), each checked against its recorded CRC-32. Multi-volume archives and password-protected files are not read | [GitHub](https://github.com/lazyhamster/Observer) |
| [IPA](https://en.wikipedia.org/wiki/.ipa) | `Ipa` | `.ipa` | R/W | ✅ | defrag · wipe |  | [pkware.cachefly.net](https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT) |
| [JAR](https://en.wikipedia.org/wiki/JAR_(file_format)) | `Jar` | `.jar` | R/W | ✅ | defrag · wipe |  | [docs.oracle.com](https://docs.oracle.com/en-us/javase/8/docs/technotes/guides/jar/jar.html) |
| [MSI](https://en.wikipedia.org/wiki/Windows_Installer) | `Msi` | `.msi` `.msp` `.mst` | R/W | ✅ | wipe | CFB envelope; a functional Installer database is not synthesised | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-cfb/) |
| MoleBox | `Molebox` |  | R | ✅ | — | MoleBox 2.x file box: the files boxed into a packed executable (64 KiB zlib or stored blocks, IDEA-encrypted, MD5-checked directory) and the program copy the box keeps; byte-identical to an independent extractor on real programs. Builds whose loader chain does not yield the key are refused; layout in [docs/MOLEBOX-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/MOLEBOX-ON-DISK.md) | [GitHub](https://github.com/sudachen/Molebox) |
| [MSIX](https://en.wikipedia.org/wiki/MSIX) | `Msix` | `.msix` `.msixbundle` | R/W | ✅ | defrag · wipe | Unsigned fresh package output | [Microsoft Learn](https://learn.microsoft.com/en-us/windows/msix/) |
| Windows Update package | `Msu` | `.msu` | R | ✅ | — | The package cabinet (or WIM) and its parts; checked against 7-Zip | [Microsoft Learn](https://learn.microsoft.com/troubleshoot/windows-client/installing-updates-features-roles/description-of-windows-update-standalone-installer) |
| [NSIS](https://en.wikipedia.org/wiki/Nullsoft_Scriptable_Install_System) | `Nsis` |  | WORM | ✅ | — | Files of the install script, zlib/bzip2/LZMA, solid or not, NSIS 2 and 3; LZMA behind the x86 branch filter (7-Zip's own installers); the uninstaller `WriteUninstaller` writes, rebuilt byte for byte as the installer writes it; checked against 7-Zip. Creates NSIS 3 Unicode installers (zlib, bzip2, LZMA, solid or not) on the exehead stub of an installed NSIS 3, which is native code and not shipped; they install with `/S /D=` and 7-Zip extracts them | [nsis.sourceforge.io](https://nsis.sourceforge.io/Docs/) |
| [NuGet .nupkg](https://en.wikipedia.org/wiki/NuGet) | `NuPkg` | `.nupkg` | R/W | ✅ | defrag · wipe |  | [Microsoft Learn](https://learn.microsoft.com/nuget/reference/nuspec) |
| [OVA](https://en.wikipedia.org/wiki/Open_Virtualization_Format) | `Ova` | `.ova` | WORM | ✅ | — | Stays WORM: the manifest must cover every member | [dmtf.org](https://www.dmtf.org/standards/ovf) |
| [Pack200](https://en.wikipedia.org/wiki/Pack200) | `Pack200` | `.pack` `.pack.gz` | R | ✅ | — | Archive versions 150 to 171, multi-segment archives, custom attribute layouts: class files are rebuilt byte-identical to `unpack200` of JDK 11 (13,410 classes of real jars checked); resources and folders with their times; creation is not implemented | [docs.oracle.com](https://docs.oracle.com/javase/8/docs/technotes/guides/pack200/pack-spec.html) |
| [PHAR](https://en.wikipedia.org/wiki/PHAR_(file_format)) | `Phar` | `.phar` | R/W | ✅ | — | Native phar layout: stored, gzip and bzip2 members; MD5/SHA-1/SHA-256/SHA-512 signatures verified and written, PHP reads what we write and edits keep the stub, alias, metadata and untouched members; OpenSSL-signed archives refuse edits; tar/zip-based phars are refused | [php.net](https://www.php.net/manual/en/phar.fileformat.php) |
| [PyInstaller onefile](https://en.wikipedia.org/wiki/PyInstaller) | `PyInstaller` | `.pkg` | WORM | ✅ | — | Reads onefile CArchive overlays and creates bare CArchive (PKG) payloads. PyInstaller's own `CArchiveReader` extracts every entry we write, and a stored PKG is byte-identical to its `CArchiveWriter` output; no bootloader is synthesized, so the result is not a runnable executable | [PyInstaller docs](https://pyinstaller.org/en/stable/advanced-topics.html#carchive) |
| [Qt translation catalog (QM)](https://doc.qt.io/qt-6/qtranslator.html) | `Qm` | `.qm` | WORM | ✅ | — | Lists as one decompiled `translations.ts`; create compiles one TS file byte-identical to `lrelease` (default mode); `-compress` catalogs read with unstored source texts marked | [doc.qt.io](https://doc.qt.io/qt-6/linguist-ts-file-format.html) |
| [RPM](https://en.wikipedia.org/wiki/RPM_Package_Manager) | `Rpm` | `.rpm` | WORM | ✅ | defrag · wipe |  | [GitHub](https://github.com/rpm-software-management/rpm) |
| [Snap](https://en.wikipedia.org/wiki/Snap_(software)) | `Snap` | `.snap` | WORM | ✅ | — | SquashFS package | [snapcraft.io](https://snapcraft.io/docs) |
| [Symbian SIS](https://en.wikipedia.org/wiki/SIS_(file_format)) | `SymbianSis` | `.sis` `.sisx` | WORM | ✅ | — | Symbian OS 9 packages, signed or not: the files of every install block, conditional branch and embedded package, checked against the controller's CRC-16s and SHA-1s and against the inputs of packages the SDK's makesis built. Creates unsigned packages the way makesis does: makesis's own packages come back field for field, differing only in the controller's deflate bitstream. Pre-9 EPOC SIS is not read | [Symbian OS v9.x SIS spec](https://www.cryer.co.uk/file-types/s/sis/softwareinstallsis.pdf) |
| [WAR](https://en.wikipedia.org/wiki/WAR_(file_format)) | `War` | `.war` | R/W | ✅ | defrag · wipe |  | [jakarta.ee](https://jakarta.ee/specifications/servlet/) |
| Setup Factory | `SetupFactory` |  | R | — | — | Installers of Setup Factory 5 to 9: the runtime, the installer's own files and the installed files (stored, PKWARE DCL, LZMA or LZMA2), each checked against its recorded CRC-32; converted from Observer and checked against sfextract on real setups. Versions before 5 are not read | [GitHub](https://github.com/lazyhamster/Observer) |
| [Wise Installer](https://en.wikipedia.org/wiki/Wise_Solutions) | `WiseInstaller` |  | R | — | — | Setup executables of the Wise Installation System 5.0 to 9.02: installed files under their script destinations, the installer's support files, script and dialogs; every stream checked against its CRC-32, and against WiseUnpacker on real setups. Multi-volume data and PKZIP-wrapped streams are not read | [WISE-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/WISE-ON-DISK.md) |
| [Python wheel](https://en.wikipedia.org/wiki/Wheel_(software)) | `Wheel` | `.whl` | WORM | ✅ | wipe | ZIP plus dist-info | [peps.python.org](https://peps.python.org/pep-0427/) |
| [WiX Burn](https://en.wikipedia.org/wiki/WiX) bundle | `WixBurn` |  | R | ✅ | — | Bootstrapper application, Burn manifest and attached packages, every payload checked against the manifest hash; checked against WiX dark.exe. Layout in docs/WIX-BURN-ON-DISK.md | [wixtoolset.org](https://wixtoolset.org/docs/tools/burn/) |
| [XPI](https://en.wikipedia.org/wiki/XPInstall) | `Xpi` | `.xpi` | R/W | ✅ | defrag · wipe |  | [extensionworkshop.com](https://extensionworkshop.com/) |

### 📄 Documents, e-books, mail and web bundles

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| [Adobe Illustrator](https://en.wikipedia.org/wiki/Adobe_Illustrator_Artwork) | `Ai` |  | R | ✅ | — |  | [Archive Team](http://fileformats.archiveteam.org/wiki/Adobe_Illustrator) |
| [DOC](https://en.wikipedia.org/wiki/Doc_(computing)) | `Doc` | `.doc` | R/W | ✅ | wipe | CFB envelope; Word document streams are not synthesised | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-doc/) |
| [Outlook Express DBX](http://fileformats.archiveteam.org/wiki/Outlook_Express_Database) | `Dbx` | `.dbx` | R | ✅ | — | Messages as message_NNNN.eml, byte-identical to undbx; Folders.dbx as folders.ini | [Archive Team](http://fileformats.archiveteam.org/wiki/Outlook_Express_Database) |
| [DOCX](https://en.wikipedia.org/wiki/Office_Open_XML) | `Docx` | `.docx` | R/W | ✅ | defrag · wipe |  | [ecma-international.org](https://ecma-international.org/publications-and-standards/standards/ecma-376/) |
| [EML](https://en.wikipedia.org/wiki/Email#Message_format) | `Eml` | `.eml` | R/W | ✅ | — |  | [RFC](https://www.rfc-editor.org/rfc/rfc5322) |
| [EPUB](https://en.wikipedia.org/wiki/EPUB) | `Epub` | `.epub` | R/W | ✅ | defrag · wipe |  | [w3.org](https://www.w3.org/TR/epub-33/) |
| [FB2](https://en.wikipedia.org/wiki/FictionBook) | `Fb2` | `.fb2` | R | ✅ | — |  | [GitHub](https://github.com/gribuser/fb2) |
| [FLA](https://helpx.adobe.com/animate/desktop/introduction-to-animate/documents.html) | `Fla` |  | WORM | ✅ | wipe | Packs an XFL project folder (root `DOMDocument.xml` required) in the layout Flash CS6 saves: folder entries kept, DEFLATE or stored members, stored `mimetype` last. Reads Flash CS6 files and writes files that [xfl2svg](https://github.com/PluieElectrique/xfl2svg) reads as the same document (symbols, timelines, rendered frames, media); not verified in Adobe Animate, project XML not validated; legacy OLE2 FLA is read-only | [Adobe Animate](https://helpx.adobe.com/animate/desktop/introduction-to-animate/documents.html) · [MS-CFB](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-cfb/) |
| [Windows Help (HLP)](https://en.wikipedia.org/wiki/WinHelp) | `Hlp` | `.hlp` | R | ✅ | — | Internal files of the help file system as stored (WinHelp's pipe-marked files listed with `#`, e.g. `#SYSTEM`), directory as helpdeco lists it; topic text is not decompiled | [Archive Team](http://fileformats.archiveteam.org/wiki/HLP) |
| [KMZ](https://en.wikipedia.org/wiki/Keyhole_Markup_Language) | `Kmz` | `.kmz` | R/W | ✅ | defrag · wipe |  | [developers.google.com](https://developers.google.com/kml/documentation) |
| [LIT (Microsoft Reader)](https://en.wikipedia.org/wiki/Microsoft_Reader) | `Lit` | `.lit` | R | ✅ | — |  | [Archive Team](http://fileformats.archiveteam.org/wiki/Microsoft_Reader) |
| [MAFF](https://en.wikipedia.org/wiki/Mozilla_Archive_Format) | `Maff` | `.maff` | R/W | ✅ | defrag · wipe |  | [maf.mozdev.org](http://maf.mozdev.org/maff-specification.html) |
| [MAR](https://wiki.mozilla.org/Software_Update:MAR) | `Mar` | `.mar` | R/W | ✅ | — | Firefox/Thunderbird update packages; members are listed and extracted as stored (bzip2/xz named in Method); writes mardor-identical archives; signed archives refuse edits | [wiki.mozilla.org](https://wiki.mozilla.org/Software_Update:MAR) |
| [MHTML](https://en.wikipedia.org/wiki/MHTML) | `Mht` | `.mht` `.mhtml` | R/W | ✅ | — | Saved web pages; resources named by Content-Location; created archives open in Chromium with relative links intact; add/remove splice parts, every other byte kept | [RFC 2557](https://www.rfc-editor.org/rfc/rfc2557) |
| [mbox (Unix mailbox)](https://en.wikipedia.org/wiki/Mbox) | `Mbox` | `.mbox` `.mbx` | R/W | ✅ | — | Entries are message_NN.eml | [RFC](https://www.rfc-editor.org/rfc/rfc4155) |
| [MOBI / AZW](https://en.wikipedia.org/wiki/Mobipocket) | `Mobi` | `.mobi` `.prc` `.azw` `.azw3` | WORM | ✅ | — | Creates MOBI 7 books from one UTF-8 HTML document (stored or PalmDOC), accepted by KindleUnpack; reads stored and PalmDOC text with trailing entries; HUFF/CDIC and DRM text stay raw records | [wiki.mobileread.com](https://wiki.mobileread.com/wiki/MOBI) |
| [MSG](https://en.wikipedia.org/wiki/MSG_(file_format)) | `Msg` | `.msg` | R/W | ✅ | wipe | CFB envelope; MAPI properties are not synthesised | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/exchange_server_protocols/ms-oxmsg/) |
| [MXL (compressed MusicXML)](https://en.wikipedia.org/wiki/MusicXML) | `Mxl` | `.mxl` | R/W | ✅ | defrag · wipe |  | [w3.org](https://www.w3.org/2021/06/musicxml40/tutorial/compressed-mxl-files/) |
| [ODP](https://en.wikipedia.org/wiki/OpenDocument) | `Odp` | `.odp` | R/W | ✅ | defrag · wipe |  | [libreoffice.org](https://www.libreoffice.org) |
| [ODS](https://en.wikipedia.org/wiki/OpenDocument) | `Ods` | `.ods` | R/W | ✅ | defrag · wipe |  | [libreoffice.org](https://www.libreoffice.org) |
| [ODT](https://en.wikipedia.org/wiki/OpenDocument) | `Odt` | `.odt` | R/W | ✅ | defrag · wipe |  | [libreoffice.org](https://www.libreoffice.org) |
| [Microsoft OneNote](https://en.wikipedia.org/wiki/Microsoft_OneNote) | `OneNote` | `.one` `.onetoc2` | R | ✅ | — | Validates the MS-ONESTORE header and first root file-node fragment; exposes the root list and transaction-log fragment raw; object graph not decoded | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-onestore/) |
| [OneNote package](https://en.wikipedia.org/wiki/Microsoft_OneNote) | `OnePkg` | `.onepkg` | R | ✅ | — | Cabinet of the notebook's sections; read-only: Microsoft's packages are signed and their LZX is encoder-specific, so they cannot be reproduced, and no OneNote can confirm a package we build ([docs](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/ONEPKG-ON-DISK.md)) | [PRONOM](https://www.nationalarchives.gov.uk/PRONOM/fmt/987) |
| [PDF](https://en.wikipedia.org/wiki/PDF) | `Pdf` | `.pdf` | R/W | ✅ | wipe | Image extraction and file-attachment surface, not a page renderer or editor; encrypted PDFs (standard handler, RC4 40/128, AES-128/256) open with the user or owner password, list no page slices and refuse added attachments | [ISO](https://www.iso.org/standard/75839.html) |
| [PPT](https://en.wikipedia.org/wiki/Microsoft_PowerPoint) | `Ppt` | `.ppt` | R/W | ✅ | wipe | CFB envelope; presentation streams are not synthesised | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-ppt/6be79dde-33c1-4c1b-8ccc-4b2301c08662) |
| [PPTX](https://en.wikipedia.org/wiki/Office_Open_XML) | `Pptx` | `.pptx` | R/W | ✅ | defrag · wipe |  | [ecma-international.org](https://ecma-international.org/publications-and-standards/standards/ecma-376/) |
| [PST / OST](https://en.wikipedia.org/wiki/Personal_Storage_Table) | `Pst` | `.pst` `.ost` | R | ✅ | — | Header only: MS-PST HEADER and ROOT fields with verified CRCs; folders and messages are not enumerated | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-pst/141923d5-15ab-4ef1-a524-6dce75aae546) |
| [Sketch](https://en.wikipedia.org/wiki/Sketch) | `Sketch` |  | R | ✅ | wipe |  | [developer.sketch.com](https://developer.sketch.com/file-format/) |
| [Thumbs.db](https://en.wikipedia.org/wiki/Windows_thumbnail_cache) | `ThumbsDb` | `.db` | R/W | ✅ | wipe | CFB envelope; catalog streams are not synthesised | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-cfb/53989ce4-7b05-4f8d-829b-d08d6148375b) |
| [Windows thumbcache](https://en.wikipedia.org/wiki/Windows_thumbnail_cache) | `Thumbcache` |  | R | ✅ | — | `thumbcache_*.db` of Vista–11, found by its `CMMM` signature; entries are the cached BMP/JPEG/PNG thumbnails; agrees with dissect.thumbcache on its whole test corpus; the `idx` database is refused | [GitHub](https://github.com/libyal/documentation/blob/main/Windows%20Explorer%20Thumbnail%20Cache%20database%20format.asciidoc) |
| [TNEF (winmail.dat)](https://en.wikipedia.org/wiki/Transport_Neutral_Encapsulation_Format) | `Tnef` | `.dat` `.tnef` | R/W | ✅ | defrag |  | [GitHub](https://github.com/Yeraze/ytnef) |
| [VSDX](https://en.wikipedia.org/wiki/Microsoft_Visio) | `Vsdx` | `.vsdx` `.vstx` `.vssx` `.vsdm` … | R/W | ✅ | defrag · wipe |  | [ecma-international.org](https://ecma-international.org/publications-and-standards/standards/ecma-376/) |
| WACZ | `Wacz` | `.wacz` | WORM | ✅ | wipe | ZIP around WARC plus package metadata | [specs.webrecorder.net](https://specs.webrecorder.net/wacz/1.1.1/) |
| [Internet Archive ARC](https://archive.org/web/researcher/ArcFileFormat.php) | `IaArc` | `.arc` (by `filedesc://` magic) | R/W | ✅ | — | ARC 1.0/2.0 crawl files (`.arc.gz` via gzip); entries are record bodies named by URL; warcio reads what we write; records are added only to version-1 files | [archive.org](https://archive.org/web/researcher/ArcFileFormat.php) |
| [WARC](https://en.wikipedia.org/wiki/WARC_(file_format)) | `Warc` | `.warc` | WORM | ✅ | defrag · wipe | Entries are listed as "resource: name"; create emits resource records | [iipc.github.io](https://iipc.github.io/warc-specifications/) |
| [Safari web archive](https://en.wikipedia.org/wiki/Webarchive) | `WebArchive` | `.webarchive` | R/W | ✅ | — | Binary-plist saved pages incl. subframes; resources named by URL; edits keep every other key (responses, frame names); binary plists byte-identical to CPython plistlib | [developer.apple.com](https://developer.apple.com/documentation/webkit/webarchive) |
| Web Bundle | `Wbn` | `.wbn` | WORM | ✅ | — | Minimal CBOR walk; create collapses inputs into one bundle | [datatracker.ietf.org](https://datatracker.ietf.org/doc/draft-ietf-wpack-bundled-responses/) |
| [WordPerfect](https://en.wikipedia.org/wiki/WordPerfect) | `WordPerfect` | `.wpd` `.wp` `.wp5` `.wp6` … | R | ✅ | — |  | [sourceforge.net](https://sourceforge.net/projects/libwpd/) |
| [XLS](https://en.wikipedia.org/wiki/Microsoft_Excel#File_formats) | `Xls` | `.xls` | R/W | ✅ | wipe | CFB envelope; workbook streams are not synthesised | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-xls/cd03cb5f-ca02-4934-a391-bb674cb8aa06) |
| [XLSX](https://en.wikipedia.org/wiki/Office_Open_XML) | `Xlsx` | `.xlsx` | R/W | ✅ | defrag · wipe |  | [ecma-international.org](https://ecma-international.org/publications-and-standards/standards/ecma-376/) |
| [XPS / OpenXPS](https://en.wikipedia.org/wiki/Open_XML_Paper_Specification) | `Xps` | `.xps` `.oxps` | R/W | ✅ | defrag · wipe |  | [ecma-international.org](https://ecma-international.org/publications-and-standards/standards/ecma-388/) |

### 🎮 Game, engine and console archives

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| Sega AFS | `Afs` | `.afs` | R/W | ✅ | defrag · wipe | Alignment and metadata block paths | [GitHub](https://github.com/MaikelChan/AFSPacker) |
| Square Enix AKB | `Akb` | `.akb` | WORM | ✅ | defrag · wipe | Entries are entry_NNN.bin | [GitHub](https://github.com/vgmstream/vgmstream) |
| CRI AWB / AFS2 | `Awb` | `.awb` `.acb` | WORM | ✅ | defrag · wipe | Entries are cue_NNNNN.bin | [GitHub](https://github.com/vgmstream/vgmstream) |
| Bethesda BA2 | `Ba2` | `.ba2` | R/W | ✅ | defrag · wipe | BTDX GNRL scope | [en.uesp.net](https://en.uesp.net/wiki/Skyrim_Mod:File_Formats/BA2) |
| EA / Westwood BIG | `Big` | `.big` | R/W | ✅ | defrag · wipe |  | [MultimediaWiki](https://wiki.multimedia.cx/index.php/Electronic_Arts_Formats) |
| Bethesda BSA | `Bsa` | `.bsa` | R/W | ✅ | defrag · wipe |  | [en.uesp.net](https://en.uesp.net/wiki/Skyrim_Mod:File_Formats/BSA) |
| DxLib archive (DXA) | `DxArchive` | `.dxa` `.wolf` | R | — | — | DxLib game archives, also WOLF RPG Editor's `.wolf`: versions 6 and 8, XOR-keyed, LZ and Huffman coded; version 6 keys recovered from the header, version 8 with the archive password (default when none); checked against archives DxLib's own DxaEncode made. No checksum in the format | [DXA-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/DXA-ON-DISK.md) |
| [Bloodlines DZIP](https://en.wikipedia.org/wiki/Vampire:_The_Masquerade_%E2%80%93Bloodlines) | `Dzip` | `.dzip` | R/W | ✅ | defrag · wipe |  | — |
| [GameMaker data.win](https://en.wikipedia.org/wiki/GameMaker) | `GameMaker` | `.win` `.unx` `.ios` | WORM | ✅ | — | Entries are chunks/<TAG>.bin | [GitHub](https://github.com/UnderminersTeam/UndertaleModTool) |
| Nintendo 3DS GAR | `Gar` | `.gar` | R/W | ✅ | defrag · wipe |  | [3dbrew.org](https://www.3dbrew.org/wiki/GAR) |
| [Game Boy ROM](https://en.wikipedia.org/wiki/Game_Boy) | `Gb` | `.gb` `.gbc` | R | ✅ | — |  | [gbdev.io](https://gbdev.io/pandocs/The_Cartridge_Header.html) |
| LucasArts GOB | `Gob` | `.gob` `.goo` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/luciusDXL/TheForceEngine) |
| Godot PCK | `GodotPck` | `.pck` | R/W | ✅ | defrag · wipe |  | [docs.godotengine.org](https://docs.godotengine.org/en/stable/contributing/development/file_formats/pck.html) |
| Build engine GRP | `Grp` | `.grp` | R/W | ✅ | defrag · wipe |  | [moddingwiki.shikadi.net](https://moddingwiki.shikadi.net/wiki/GRP_Format) |
| Descent HOG | `Hog` | `.hog` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/dxx-rebirth/dxx-rebirth) |
| [Total Annihilation HPI](https://en.wikipedia.org/wiki/Total_Annihilation) | `Hpi` | `.hpi` `.ufo` `.ccx` `.gp3` | R/W | ✅ | defrag · wipe | Unencrypted / zlib subset | [units.tauniverse.com](https://units.tauniverse.com/tutorials/tadesign/tutorials/hpi.htm) |
| LucasArts LFD | `Lfd` | `.lfd` | WORM | ✅ | defrag · wipe | Entries are DATA.<stem> and RMAP.resource | [GitHub](https://github.com/MikeG621/LfdReader) |
| LiveMaker VF archive | `LiveMaker` |  | R/W | ✅ | — | game.dat, archives appended to the game exe, save files; zlib, stored and LiveMaker Pro scrambled members, CRC-32 checked; split sets (.ext directory, .dat, .001 ... parts) are read whole and refused for editing; .gal images are not handled | [GitHub](https://github.com/morkt/GARbro) |
| Minecraft region (MCA) | `Mca` | `.mca` `.mcr` | WORM | ✅ | — | Chunks are `chunk_X_Z.nbt`; gzip, zlib, stored and LZ4-Java block-stream creation; oversized (external `.mcc`) chunks are listed but not written or extracted | [minecraft.wiki](https://minecraft.wiki/w/Region_file_format) |
| Cyan Mohawk | `Mhk` | `.mhk` | WORM | ✅ | defrag · wipe | Entries are typed tDAT_NNNN names | [GitHub](https://github.com/scummvm/scummvm) |
| Westwood MIX | `Mix` | `.mix` | WORM | ✅ | defrag · wipe | Hash-keyed names; hex names are synthesised where the original is absent | [GitHub](https://github.com/OpenRA/OpenRA) |
| [Blizzard MPQ](https://en.wikipedia.org/wiki/MPQ) | `Mpq` | `.mpq` `.w3m` `.w3x` | R/W | ✅ | defrag · wipe | Every compression mask (PKWARE DCL, zlib, bzip2, Huffman, ADPCM, sparse, LZMA), imploded and encrypted files, versions 1 and 2; StormLib extracts what we write, and in-place edits keep `(attributes)` valid. HET/BET-only archives are refused | [zezula.net](http://www.zezula.net/en/mpq/main.html) |
| Nintendo NARC | `Narc` | `.narc` `.carc` | R/W | ✅ | defrag · wipe |  | [problemkaputt.de](https://problemkaputt.de/gbatek.htm) |
| [Nintendo DS ROM](https://en.wikipedia.org/wiki/Nintendo_DS) | `Nds` | `.nds` | R/W | ✅ | defrag · wipe | NitroFS-oriented output, not ARM boot-code synthesis | [problemkaputt.de](https://problemkaputt.de/gbatek.htm) |
| [NES ROM](https://en.wikipedia.org/wiki/INES) | `Nes` | `.nes` | R | ✅ | — |  | [nesdev.org](https://www.nesdev.org/wiki/INES) |
| NScripter NSA | `Nsa` | `.nsa` | R/W | ✅ | defrag · wipe |  | [nscripter.com](https://www.nscripter.com/) |
| [Quake PAK](https://en.wikipedia.org/wiki/PAK_(file_format)) | `Pak` | `.pak` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/id-Software/Quake) |
| PSP PBP | `Pbp` | `.pbp` | WORM | ✅ | defrag · wipe | Fixed EBOOT section names only | [psdevwiki.com](https://www.psdevwiki.com/psp/PBP) |
| Nintendo Switch PFS0 / NSP | `Pfs0` | `.nsp` `.pfs0` | R/W | ✅ | defrag · wipe |  | [switchbrew.org](https://switchbrew.org/wiki/NCA#PFS0) |
| Sony PSARC | `Psarc` | `.psarc` | R/W | ✅ | defrag · wipe | zlib block path; encrypted and LZMA variants are rejected; names stored lower-case | [psdevwiki.com](https://www.psdevwiki.com/ps3/PlayStation_archive_(PSARC)) |
| [Portable Sound Format](https://en.wikipedia.org/wiki/Portable_Sound_Format) | `Psf` | `.psf` `.psf2` `.minipsf` `.minipsf2` … | WORM | ✅ | — |  | [web.archive.org](https://web.archive.org/web/20060212232218/http://wiki.neillcorlett.com/PSFFormat) |
| Nintendo RARC | `Rarc` | `.arc` `.rarc` | WORM | ✅ | defrag · wipe | Entries are typed tDAT_NNNN names | [wiki.cloudmodding.com](https://wiki.cloudmodding.com/zgcn/ARC) |
| RPG Maker RGSSAD | `Rgss` | `.rgssad` `.rgss2a` `.rgss3a` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/morkt/GARbro) |
| RPG Maker MV/MZ encrypted asset | `RpgMakerMvAsset` | `.rpgmvp` `.rpgmvo` `.rpgmvm` `.png_` … | WORM | ✅ | — | One image or sound; password = System.json `encryptionKey` (PNG and Ogg decrypt without it); output byte-identical to Petschko's encrypter | [GitHub](https://github.com/Petschko/RPG-Maker-MV-Decrypter) |
| Ren'Py RPA | `Rpa` | `.rpa` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/renpy/renpy) |
| NScripter SAR | `Sar` | `.sar` | R/W | ✅ | defrag · wipe | Uncompressed NSA family | [nscripter.com](https://www.nscripter.com/) |
| Nintendo SARC | `Sarc` | `.sarc` `.pack` `.bars` | R/W | ✅ | defrag · wipe | Endian-aware reader; hash-sorted writer | [zeldamods.org](https://zeldamods.org/wiki/SARC) |
| BioWare SFAR | `Sfar` | `.sfar` | WORM | ✅ | wipe | LZX-compressed payload extraction is limited | [GitHub](https://github.com/ME3Tweaks/LegendaryExplorer) |
| Sir-Tech SLF | `Slf` | `.slf` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/ja2-stracciatella/ja2-stracciatella) |
| [SNES ROM](https://en.wikipedia.org/wiki/Super_Nintendo_Entertainment_System) | `Snes` | `.sfc` `.smc` `.fig` `.swc` | R | ✅ | — |  | [snes.nesdev.org](https://snes.nesdev.org/wiki/ROM_header) |
| Mass Effect TFC | `Tfc` | `.tfc` | WORM | ✅ | — | Entries are bundle_NNNNN.bin | [GitHub](https://github.com/ME3Tweaks/LegendaryExplorer) |
| Nintendo U8 | `U8` | `.u8` `.arc` | R/W | ✅ | defrag · wipe |  | [wiibrew.org](https://wiibrew.org/wiki/U8_archive) |
| Unreal UMX | `Umx` | `.umx` | WORM | ✅ | wipe | Header/package shell output only; the export table is not encoded | [wiki.beyondunreal.com](https://wiki.beyondunreal.com/Legacy:Package_File_Format) |
| Unity asset bundle | `UnityBundle` | `.bundle` `.unity3d` `.assetbundle` | R/W | ✅ | defrag | BlocksInfo-at-end bundles edit in place by appending tail blocks; other layouts rebuild | [docs.unity3d.com](https://docs.unity3d.com/Manual/AssetBundlesIntro.html) |
| [Unity package](https://docs.unity3d.com/Manual/AssetPackages.html) | `UnityPackage` | `.unitypackage` | R/W | ✅ | — | Assets at their project paths with `<path>.meta` beside them; edits keep GUIDs, metas and previews | [docs.unity3d.com](https://docs.unity3d.com/Manual/AssetPackages.html) |
| Unreal .pak | `UnrealPak` | `.pak` | WORM | ✅ | defrag |  | [GitHub](https://github.com/panzi/u4pak) |
| Valve VPK | `Vpk` | `.vpk` | R/W | ✅ | defrag · wipe |  | [developer.valvesoftware.com](https://developer.valvesoftware.com/wiki/VPK) |
| Volition VPP v1 | `Vpp` | `.vpp` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/gibbed/Gibbed.Volition) |
| Volition VPP v2 | `VppV2` | `.vpp_pc` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/gibbed/Gibbed.Volition) |
| [Doom WAD](https://en.wikipedia.org/wiki/Doom_WAD) | `Wad` | `.wad` | R/W | ✅ | defrag · wipe | Lump names are 8 characters | [doomwiki.org](https://doomwiki.org/wiki/WAD) |
| Quake / Half-Life WAD2/WAD3 | `Wad2` | `.wad` | R/W | ✅ | defrag · wipe |  | [developer.valvesoftware.com](https://developer.valvesoftware.com/wiki/WAD) |
| [KiriKiri XP3](https://en.wikipedia.org/wiki/Kirikiri) | `Xp3` | `.xp3` | R/W | ✅ | — | Stored and zlib members, raw or zlib index, 1.x and 2.32 headers; reads KiriKiri 2 Releaser archives, writes archives KiriKiri Z runs; game-specific encryption is not decoded (members failing Adler-32 are refused) | [krkrz.github.io](https://krkrz.github.io/) |
| [WinterMute DCP](https://en.wikipedia.org/wiki/Wintermute_Engine) | `WinterMuteDcp` | `.dcp` | R/W | ✅ | — | WME 1.x packages, versions 0x100 and 0x200, stored and zlib files; writes ProjectMan-layout packages the WME engine runs; master indexes are listed, their data live in other packages | [GitHub](https://github.com/retrodump/Wintermute-Engine) |
| YukaScript YPF | `Ypf` | `.ypf` | R/W | ✅ | defrag · wipe |  | [GitHub](https://github.com/morkt/GARbro) |
| [ZX Spectrum snapshot / tape](https://en.wikipedia.org/wiki/ZX_Spectrum_software) | `ZxSnapshot` | `.sna` `.z80` `.tap` `.tzx` | R | ✅ | — |  | [sinclair.wiki.zxnet.co.uk](https://sinclair.wiki.zxnet.co.uk/wiki/TAP_format) |

### 💾 Backup and disk-image containers

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| [Acronis True Image .tib](https://en.wikipedia.org/wiki/Acronis_True_Image) | `AcronisTib` | `.tib` | R/W | — | — | FileMeta chain and InputItem attribute streams decoded | [GitHub](https://github.com/dennisss/acronis-tib) |
| [Acronis .tibx](https://en.wikipedia.org/wiki/Acronis_Tibx) | `AcronisTibx` | `.tibx` | R | ✅ | — | Page-frame walk plus LSM sub-header; record-stream decode is bounded | [acronis.com](https://www.acronis.com) |
| [AFF4](https://en.wikipedia.org/wiki/Advanced_Forensic_Format) | `Aff4` |  | WORM | ✅ | — | Logical images (AFF4-L and pyaff4's v1.1) list and extract as files from ZipSegments, ImageStreams (stored, Snappy, LZ4, Deflate, zlib) and in-metadata streams, matching pyaff4 on its reference images; Map-backed files and physical images list as raw members. Creates AFF4-L 2.1 ZipSegment volumes (stored or deflate, ZIP64 local headers, MD5/SHA-1/SHA-256/SHA-512 stream hashes) that pyaff4 reads byte for byte with every hash verified; pyaff4 predates AFF4-L 2.1, so its CLI `-l`/`-v` reject the version label, while its extraction and hashing code accept the volume | [GitHub](https://github.com/aff4/Standard) |
| AOMEI Backupper .adi/.afi | `Aomei` | `.adi` `.afi` | R/W | ✅ | — | BIFH/BIFT and BR header/index structures; no vendor byte-compat claim for own output | [aomeitech.com](https://www.aomeitech.com) |
| [Microsoft NTBackup (MTF)](https://en.wikipedia.org/wiki/NTBackup) | `Bkf` | `.bkf` | R/W | ✅ | — | Microsoft Tape Format 1.00a: folders and files read, written and edited, also in NTBackup backups with their Type 1 catalog (rewritten to match; a no-op rewrite gives back NTBackup's catalog byte for byte) and in multi-set backups (`set-NN/` paths); mtftar and ntbkup read what we write and edit, ntbkup also the regenerated catalog; a Windows 2000 NTBackup file reads the same through us, mtftar and ntbkup; NTBackup's own restore utility (under wine) catalogs our written and edited backups and recreates their folders and file names (wine lacks the call it writes file data with, so the data itself is not checked there); compressed, encrypted and sparse streams listed, not decoded; Type 2 catalogs and spanned media are not edited | [Microsoft Tape Format 1.00a](http://laytongraphics.com/mtf/MTF_100a.PDF) |
| EaseUS Todo Backup .pbd | `EaseUsPbd` | `.pbd` | R | ✅ | — | Chunk-stream extraction path | [easeus.com](https://www.easeus.com) |
| [Symantec / Norton Ghost](https://en.wikipedia.org/wiki/Ghost_(disk_utility)) | `Ghost` | `.gho` `.ghs` | R/W | ✅ | — |  | [Archive Team](http://fileformats.archiveteam.org/wiki/Ghost_image) |
| Macrium Reflect X | `Macrium` | `.mrimgx` `.mrbakx` `.mrimg` | WORM | ✅ | — | Open-spec .mrimgx path; entries are disk-image.raw plus block-NN.$* members | [GitHub](https://github.com/macrium/mrimgx_file_layout) |
| Macrium Reflect pre-X | `MacriumPreX` | `.mrimg` `.mrbak` `.mrex` `.mrsql` | R | ✅ | — |  | [macrium.com](https://www.macrium.com) |
| Paragon .pbf | `Paragon` | `.pbf` | R/W | ✅ | — | Own clean-room container path; entries are chunk_NNNNNN.bin, so edits address chunks | [paragon-software.com](https://www.paragon-software.com) |
| [partclone (Clonezilla)](https://en.wikipedia.org/wiki/Clonezilla) | `Partclone` | `.aa` `.img` | WORM | ✅ | — | Format 0002; creates from image.img (+ extracted metadata.ini, allocation.map) with CRC32 or no checksum, verified by partclone.chkimg/restore 0.3.27; XXH64 strips are read, not written; format 0001 is refused | [partclone.org](https://partclone.org) |
| [Apple Sparsebundle](https://en.wikipedia.org/wiki/Sparse_image) | `Sparsebundle` | `.sparsebundle` | R | ✅ | — | Read from the bundle directory (open its Info.plist); media checked against libmodi on hdiutil-written bundles; a partitioned medium lists per partition | [developer.apple.com](https://developer.apple.com/library/archive/documentation/Darwin/Reference/ManPages/man1/hdiutil.1.html) |
| [Apple Sparseimage](https://en.wikipedia.org/wiki/Sparse_image) | `Sparseimage` | `.sparseimage` | R/W | ✅ | — |  | [developer.apple.com](https://developer.apple.com/library/archive/documentation/Darwin/Reference/ManPages/man1/hdiutil.1.html) |
| [Veeam .vbk/.vib/.vrb](https://en.wikipedia.org/wiki/Veeam) | `Veeam` | `.vbk` `.vib` `.vrb` | R | ✅ | — | Summary/trailer path only; the undocumented block layer is not guessed | [GitHub](https://github.com/synacktiv/veeam-velociraptor) |
| VMware VIB | `Vib` | `.vib` | WORM | ✅ | — |  | [blogs.vmware.com](https://blogs.vmware.com/cloud-foundation/2011/09/13/whats-in-a-vib/) |

### 🧩 Executables, resources and other pseudo-archives

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| [PE resources (.rsrc)](https://en.wikipedia.org/wiki/Portable_Executable) | `PeResources` | `.dll` `.exe` `.ocx` `.cpl` … | R | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/windows/win32/debug/pe-format) |
| [PE sections](https://en.wikipedia.org/wiki/Portable_Executable) | `PeSections` |  | R | ✅ | — | Sections (raw `.rsrc`), CERTIFICATE, out-of-section debug data, COFF_SYMBOLS, `[n]` gaps and `[overlay]`; agrees with 7-Zip's PE handler; selected explicitly or by `MZ` magic | [Microsoft Learn](https://learn.microsoft.com/windows/win32/debug/pe-format) |
| [TE (Terse Executable)](https://en.wikipedia.org/wiki/Unified_Extensible_Firmware_Interface) | `Te` | `.te` | R | ✅ | — | UEFI PEI modules; sections checked against 7-Zip on EDK2 firmware images | [uefi.org](https://uefi.org/specifications) |
| [DXBC (shader bytecode)](https://en.wikipedia.org/wiki/High-Level_Shader_Language) | `Dxbc` | `.dxbc` | R/W | ✅ | — | One entry per chunk (RDEF, ISGN, SHEX, STAT, …); writes the checksum fxc verifies; adding a PRIV chunk or dropping RDEF/STAT matches fxc `-setprivate`/`-Qstrip_reflect` byte for byte | [GitHub](https://github.com/microsoft/DirectXShaderCompiler/blob/main/include/dxc/DxilContainer/DxilContainer.h) |
| [Resource-only DLL](https://en.wikipedia.org/wiki/Dynamic_link_library) | `ResourceDll` |  | WORM | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/windows/win32/debug/pe-format) |
| [Courgette patch](https://www.chromium.org/developers/design-documents/software-updates-courgette/) | `Courgette` | `.courgette` | R | ✅ | — | Header and element transformations listed; `CourgettePatch.Apply` reproduces what the courgette tool produces (PE32, PE32+, x86 ELF elements, GBSDIF42 deltas) and `CourgettePatch.Create` writes element-less patches the tool applies; layout: [COURGETTE-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/COURGETTE-ON-DISK.md) | [chromium.org](https://chromium.googlesource.com/chromium/src/courgette) |
| [ELF](https://en.wikipedia.org/wiki/Executable_and_Linkable_Format) | `Elf` | `.elf` `.so` `.o` `.ko` | R | ✅ | — |  | [sco.com](https://www.sco.com/developers/gabi/) |
| [Mach-O](https://en.wikipedia.org/wiki/Mach-O) | `MachO` | `.macho` `.dylib` `.bundle` `.o` | R | ✅ | — |  | [GitHub](https://github.com/apple-oss-distributions/xnu) |
| [DOS MZ executable](https://en.wikipedia.org/wiki/DOS_MZ_executable) | `Mz` | `.exe` `.com` `.ovl` `.bin` | R | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/debug/pe-format) |
| [.NET assembly](https://en.wikipedia.org/wiki/.NET_assembly) | `NetAssembly` |  | R | ✅ | — |  | [ecma-international.org](https://ecma-international.org/publications-and-standards/standards/ecma-335/) |
| [WebAssembly module](https://en.wikipedia.org/wiki/WebAssembly) | `Wasm` | `.wasm` | R | ✅ | — |  | [webassembly.github.io](https://webassembly.github.io/spec/core/binary/index.html) |
| [Windows ICO/CUR](https://en.wikipedia.org/wiki/ICO_(file_format)) | `Ico` | `.ico` | R/W | ✅ | defrag |  | [Microsoft Learn](https://learn.microsoft.com/en-us/previous-versions/ms997538(v=msdn.10)) |
| [Windows CUR cursor](https://en.wikipedia.org/wiki/ICO_(file_format)) | `Cur` | `.cur` | WORM | ✅ | defrag |  | [Microsoft Learn](https://learn.microsoft.com/en-us/previous-versions/ms997538(v=msdn.10)) |
| [ANI (animated cursor)](https://en.wikipedia.org/wiki/ANI_(file_format)) | `Ani` | `.ani` | WORM | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/menurc/about-cursors) |
| [TTC](https://en.wikipedia.org/wiki/TrueType#TrueType_Collection) | `Ttc` | `.ttc` | WORM | ✅ | — | Inputs must be .ttf/.otf fonts | [Microsoft Learn](https://learn.microsoft.com/en-us/typography/opentype/spec/) |
| [OTC](https://en.wikipedia.org/wiki/OpenType) | `Otc` | `.otc` | R | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/en-us/typography/opentype/spec/) |
| [TTF (per-glyph)](https://en.wikipedia.org/wiki/TrueType) | `Ttf` | `.ttf` | R | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/en-us/typography/opentype/spec/) |
| [OTF (per-glyph)](https://en.wikipedia.org/wiki/OpenType) | `Otf` | `.otf` | R | ✅ | — |  | [Microsoft Learn](https://learn.microsoft.com/en-us/typography/opentype/spec/) |
| [gettext .mo](https://en.wikipedia.org/wiki/Gettext) | `Mo` | `.mo` | WORM | ✅ | — | Entries are NNNN_<stem>.txt | [gnu.org](https://www.gnu.org/software/gettext/manual/html_node/MO-Files.html) |
| [gettext .po](https://en.wikipedia.org/wiki/Gettext) | `Po` | `.po` `.pot` | R | ✅ | — |  | [gnu.org](https://www.gnu.org/software/gettext/manual/html_node/PO-Files.html) |
| Chromium resource pack | `ChromiumPak` | `.pak` | R/W | ✅ | — | Chrome/Electron/CEF `.pak` versions 4 and 5; entries are the decimal resource ids, aliases listed as such; writes grit-identical packs and rewrites installed Chrome packs byte for byte; `.pak` is shared with Quake and Unreal paks and told apart by structure | [chromium.googlesource.com](https://chromium.googlesource.com/chromium/src/+/main/tools/grit/grit/format/data_pack.py) |
| [AppleSingle](https://en.wikipedia.org/wiki/AppleSingle_and_AppleDouble_formats) | `AppleSingle` | `.as` `.applesingle` | R/W | ✅ | — | Inputs must map to AppleSingle entry ids | [RFC](https://www.rfc-editor.org/rfc/rfc1740) |
| [AppleDouble](https://en.wikipedia.org/wiki/AppleSingle_and_AppleDouble_formats) | `AppleDouble` | `.appledouble` | R/W | ✅ | — | Same body as AppleSingle under the sidecar magic; a data fork is refused, it belongs in the sibling file | [RFC](https://www.rfc-editor.org/rfc/rfc1740) |
| [PKCS #12](https://en.wikipedia.org/wiki/PKCS_12) | `Pkcs12` | `.p12` `.pfx` | R | ✅ | — |  | [RFC](https://www.rfc-editor.org/rfc/rfc7292) |
| [dvdisaster ecc](https://dvdisaster.jcea.es/) | `DvdisasterEcc` | `.ecc` | WORM | ✅ | — | Header as metadata.ini (values as dvdisaster -t reports them), RS01 sector CRCs and parity, RS03 CRC and parity layers; the ecc MD5 (RS01) or the self CRCs (RS03) are checked. Creates RS01 files (`Roots` 8-100) and RS03 files (method `rs03`, `Roots` 8-170) byte for byte as dvdisaster 0.79.10 writes them ([format notes](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/DVDISASTER-ECC-ON-DISK.md)); dvdisaster tests images and repairs damaged ones with ours | [dvdisaster.jcea.es](https://dvdisaster.jcea.es/) |
| Error-correcting SeqBox | `EcSbx` | `.ecsbx` | WORM | ✅ | — | blkar versions 17/18/19: the protected file reassembled from its interleaved data blocks and checked against the stored hash; damaged data blocks are refused, not repaired. Creates containers (`Version`, `DataShards`, `ParityShards`, `Burst`) byte for byte as blkar 7.2.7 writes them for the same UID and times; blkar decodes and repairs ours | [GitHub](https://github.com/darrenldl/blockyarchive) |
| [lziprecover fec](https://www.nongnu.org/lzip/manual/lziprecover_manual.html) | `LzipFec` | `.fec` | WORM | ✅ | — | metadata.ini, CRC32/CRC32-C arrays and FEC blocks, every packet CRC checked; values as lziprecover 1.25 lists them. Creates the fec file of one file (GF(2^8) or GF(2^16), `FecBlocks`, `BlockSize`), byte for byte what lziprecover 1.25 writes for the same parameters; lziprecover tests files and repairs damaged blocks with ours | [nongnu.org](https://www.nongnu.org/lzip/manual/lziprecover_manual.html) |
| [PAR2](https://en.wikipedia.org/wiki/Parchive) | `Par2` | `.par2` | WORM | ✅ | — | Lists the set (packets, protected names and sizes); creates one-file recovery sets whose packets match par2cmdline 0.8.1, which verifies and repairs from them | [parchive.sourceforge.net](https://parchive.sourceforge.net) |
| RAR recovery volume | `RarRecoveryVolume` | `.rev` | R | ✅ | — | RAR 5.0 and RAR 3.x new-style volumes as metadata.ini (volume counts, number, data-volume sizes and CRCs) and recovery data, CRCs checked; layout in docs/REV-ON-DISK.md | [rarlab.com](https://www.rarlab.com/) |
| [Motorola S-record](https://en.wikipedia.org/wiki/SREC_(file_format)) | `Srec` | `.s19` `.s28` `.s37` `.srec` … | WORM | ✅ | — | Entries are metadata.ini plus firmware.bin | [srecord.sourceforge.net](https://srecord.sourceforge.net) |
| [Windows shell link](https://en.wikipedia.org/wiki/Shortcut_(computing)) | `Lnk` | `.lnk` | WORM | ✅ | — | Entries are header.bin / linkinfo.bin | [Microsoft Learn](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-shllink/) |
| [PCAP](https://en.wikipedia.org/wiki/Pcap) | `Pcap` | `.pcap` `.cap` | R/W | ✅ | — | Entries are metadata.ini plus packet_NNNN.bin; creates captures tcpdump and Wireshark read; edits keep untouched records byte-identical | [tcpdump.org](https://www.tcpdump.org) |
| [PCAPNG](https://en.wikipedia.org/wiki/Pcap) | `Pcapng` | `.pcapng` `.ntar` | R/W | ✅ | — | Entries are metadata.ini plus packet_NNNN.bin; timestamps honour if_tsresol; creates captures Wireshark reads; edits keep untouched blocks byte-identical | [GitHub](https://github.com/pcapng/pcapng) |

### 🧪 Scientific, data and CAD containers

| Format | Id | Extensions | State | Test | Maintenance | Notes | Reference |
| --- | --- | --- | :---: | :---: | --- | --- | --- |
| [Apache Arrow IPC](https://en.wikipedia.org/wiki/Apache_Arrow) | `Arrow` | `.arrow` `.feather` | R | ✅ | — |  | [arrow.apache.org](https://arrow.apache.org/docs/format/Columnar.html) |
| [Apache Avro OCF](https://en.wikipedia.org/wiki/Apache_Avro) | `Avro` | `.avro` | R | ✅ | — |  | [avro.apache.org](https://avro.apache.org/docs/current/specification/) |
| [Collada (.dae)](https://en.wikipedia.org/wiki/COLLADA) | `Collada` | `.dae` | R | ✅ | — |  | [collada.org](http://www.collada.org/2005/11/COLLADASchema) |
| [DICOM](https://en.wikipedia.org/wiki/DICOM) | `Dicom` | `.dcm` `.dicom` | R | ✅ | — |  | [dicom.nema.org](https://dicom.nema.org/medical/dicom/current/output/html/part10.html) |
| [DICOMDIR](https://en.wikipedia.org/wiki/DICOM) | `DicomDir` | `.dcmdir` | R | ✅ | — |  | [dicom.nema.org](https://dicom.nema.org/medical/dicom/current/output/chtml/part10/chapter_8.html) |
| [DXF (AutoCAD Drawing Exchange)](https://en.wikipedia.org/wiki/AutoCAD_DXF) | `Dxf` | `.dxf` | R | ✅ | — |  | [help.autodesk.com](https://help.autodesk.com/view/OARX/2022/ENU/?guid=GUID-235B22E0-A567-4CF6-92D3-38A2306D73F3) |
| [FITS](https://en.wikipedia.org/wiki/FITS) | `Fits` | `.fits` `.fit` `.fts` | WORM | ✅ | wipe | Entries are hdu_* header/data members | [fits.gsfc.nasa.gov](https://fits.gsfc.nasa.gov) |
| [HDF4](https://en.wikipedia.org/wiki/Hierarchical_Data_Format) | `Hdf4` | `.hdf` `.hdf4` `.h4` | R | ✅ | — |  | [hdfgroup.org](https://www.hdfgroup.org/solutions/hdf4/) |
| [HDF5](https://en.wikipedia.org/wiki/Hierarchical_Data_Format) | `Hdf5` | `.h5` `.hdf5` | R | ✅ | — |  | [GitHub](https://github.com/HDFGroup/hdf5) |
| [Apache Iceberg metadata](https://en.wikipedia.org/wiki/Apache_Iceberg) | `Iceberg` |  | R | ✅ | — |  | [iceberg.apache.org](https://iceberg.apache.org/spec/) |
| [LevelDB SSTable](https://en.wikipedia.org/wiki/LevelDB) | `Leveldb` | `.ldb` `.sst` | R | ✅ | — |  | [GitHub](https://github.com/google/leveldb) |
| [MATLAB MAT v5](https://en.wikipedia.org/wiki/MATLAB) | `Matlab` | `.mat` | R | ✅ | — |  | [mathworks.com](https://www.mathworks.com/help/pdf_doc/matlab/matfile_format.pdf) |
| [MATLAB MAT v4](https://en.wikipedia.org/wiki/MATLAB) | `MatlabV4` | `.mat` | R | ✅ | — |  | [mathworks.com](https://www.mathworks.com/help/pdf_doc/matlab/matfile_format.pdf) |
| [Access MDB / ACCDB](https://en.wikipedia.org/wiki/Microsoft_Access) | `Mdb` | `.mdb` `.accdb` | R | ✅ | — |  | [GitHub](https://github.com/mdbtools/mdbtools) |
| [NetCDF (Classic)](https://en.wikipedia.org/wiki/NetCDF) | `NetCdf` | `.nc` `.cdf` | R | ✅ | — |  | [unidata.ucar.edu](https://www.unidata.ucar.edu/software/netcdf/) |
| [NIfTI](https://en.wikipedia.org/wiki/Neuroimaging_Informatics_Technology_Initiative) | `Nifti` | `.nii` | R | ✅ | — |  | [nifti.nimh.nih.gov](https://nifti.nimh.nih.gov/) |
| [NumPy .npy](https://en.wikipedia.org/wiki/NumPy) | `Npy` | `.npy` | WORM | ✅ | — | Single array: header.bin plus array.bin | [numpy.org](https://numpy.org/doc/stable/reference/generated/numpy.lib.format.html) |
| [NumPy .npz](https://en.wikipedia.org/wiki/NumPy) | `Npz` | `.npz` | WORM | ✅ | wipe | Members carry the .npy suffix | [numpy.org](https://numpy.org/doc/stable/reference/generated/numpy.lib.format.html) |
| [Wavefront OBJ (3D model)](https://en.wikipedia.org/wiki/Wavefront_.obj_file) | `Obj` | `.obj` | R | ✅ | — |  | [paulbourke.net](https://paulbourke.net/dataformats/obj/) |
| [ONNX](https://en.wikipedia.org/wiki/Open_Neural_Network_Exchange) | `Onnx` | `.onnx` | R | ✅ | — |  | [GitHub](https://github.com/onnx/onnx/blob/main/onnx/onnx.proto) |
| [Apache ORC](https://en.wikipedia.org/wiki/Apache_ORC) | `Orc` | `.orc` | R | ✅ | — |  | [orc.apache.org](https://orc.apache.org/specification/) |
| [Apache Parquet](https://en.wikipedia.org/wiki/Apache_Parquet) | `Parquet` | `.parquet` | R | ✅ | — |  | [GitHub](https://github.com/apache/parquet-format) |
| [PLY (Stanford polygon)](https://en.wikipedia.org/wiki/PLY_(file_format)) | `Ply` | `.ply` | R | ✅ | — |  | [paulbourke.net](http://paulbourke.net/dataformats/ply/) |
| [SQLite 3 Database](https://en.wikipedia.org/wiki/SQLite) | `Sqlite` | `.sqlite` `.sqlite3` `.db3` | R | ✅ | — |  | [sqlite.org](https://www.sqlite.org/fileformat2.html) |
| [SQLite Archive](https://sqlite.org/sqlar.html) | `Sqlar` | `.sqlar` | R/W | ✅ | — | The `sqlar` table of a SQLite database (zlib or stored rows); SQLite reads what we write and edits, and we read what the sqlite3 shell writes; databases with other tables refuse edits | [sqlite.org](https://sqlite.org/sqlar.html) |
| [STL (stereolithography)](https://en.wikipedia.org/wiki/STL_(file_format)) | `Stl` | `.stl` | R | ✅ | — |  | [fabbers.com](https://www.fabbers.com/tech/STL_Format) |
| [Autodesk 3DS](https://en.wikipedia.org/wiki/.3ds) | `Tds` | `.3ds` | R | ✅ | — |  | [paulbourke.net](http://paulbourke.net/dataformats/3ds/) |
| [TFRecord](https://en.wikipedia.org/wiki/TensorFlow) | `TfRecord` | `.tfrecord` `.tfrecords` | WORM | ✅ | defrag · wipe | Entries are record_NNNNN.bin | [tensorflow.org](https://www.tensorflow.org/tutorials/load_data/tfrecord) |
| [Zarr array metadata](https://en.wikipedia.org/wiki/Zarr_(data_format)) | `Zarr` |  | R | ✅ | — |  | [zarr-specs.readthedocs.io](https://zarr-specs.readthedocs.io/) |

### 🎞️ Media containers

| Container | Id | Extensions | Demux | Mux | Remux / edit | Notes | Reference |
| --- | --- | --- | :---: | :---: | :---: | --- | --- |
| [ASF / WMV / WMA](https://en.wikipedia.org/wiki/Advanced_Systems_Format) | `Asf` | `.asf` `.wma` `.wmv` | ✅ | ✅ | ✅ | Header Object children and Data Object walked; unencrypted audio streams muxed and remuxed from the canonical stream entries | [Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/wmformat/overview-of-the-asf-format) |
| [AVI](https://en.wikipedia.org/wiki/Audio_Video_Interleave) | `Avi` | `.avi` | ✅ | ✅ | ✅ | movi demux; AVI 1.0 mux/remux preserves movi packet order and idx1 flags; elementary mux accepts video frames plus PCM audio; header chunks can be relocated in place | [Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/directshow/avi-riff-file-reference) |
| [Bink](https://en.wikipedia.org/wiki/Bink_Video) | `Bik` | `.bik` `.bk2` | ✅ | ✅ | — | Reverse-engineered; packet-aware demux preserves frame sizes, keyframes and interleaving for encoded-stream mux/remux; no codec encoder | [MultimediaWiki](https://wiki.multimedia.cx/index.php/Bink_Container) |
| [FLV](https://en.wikipedia.org/wiki/Flash_Video) | `Flv` | `.flv` | ✅ | ✅ | ✅ | AVC re-framed as Annex-B, AAC as ADTS, MP3 raw; other codecs as concatenated frames. Mux takes AAC/MP3 audio packets only; remux rewrites the container preserving native tag payloads, timestamps and order | [rtmp.veriskope.com](https://rtmp.veriskope.com/pdf/video_file_format_spec_v10_1.pdf) |
| [HLS M3U8](https://en.wikipedia.org/wiki/HTTP_Live_Streaming) | `M3u8` | `.m3u8` `.m3u` | ✅ | — | — | A manifest, not a container: it references segments it does not hold, so there is nothing to mux | [RFC](https://www.rfc-editor.org/rfc/rfc8216) |
| [Matroska / WebM](https://en.wikipedia.org/wiki/Matroska) | `Mkv` | `.mkv` `.webm` `.mka` `.mks` | ✅ | ✅ | ✅ | Tracks, attachments and chapters; Cues can be moved to the front in place | [matroska.org](https://www.matroska.org/technical/elements.html) |
| [MP4 / MOV / 3GP](https://en.wikipedia.org/wiki/MP4_file_format) | `Mp4` | `.mp4` `.m4v` `.m4a` `.mov` … | ✅ | ✅ | ✅ | Track demux; audio-only mux from AAC/PCM inputs; fast-start relayout in place | [ISO](https://www.iso.org/standard/83102.html) |
| [MPEG program stream / VOB](https://en.wikipedia.org/wiki/MPEG_program_stream) | `MpegPs` | `.mpg` `.mpeg` `.vob` `.m2p` … | ✅ | ✅ | ✅ | PES headers stripped; DVD private-stream-1 substreams (AC-3, DTS, LPCM, sub-picture) split. Mux rebuilds an MPEG-2 program stream from MPEG-1/2, MPEG-4 Part 2, AVC, HEVC, MPEG-audio and AAC elementary streams; DVD private streams stay read-only | [ISO](https://www.iso.org/standard/75928.html) |
| [MPEG transport stream](https://en.wikipedia.org/wiki/MPEG_transport_stream) | `MpegTs` | `.ts` `.m2ts` `.mts` | ✅ | ✅ | — | Per-PID elementary streams as raw PES; mux writes one PAT/PMT and packetises the supplied elementary streams | [ISO](https://www.iso.org/standard/75928.html) |
| [RealMedia](https://en.wikipedia.org/wiki/RealMedia) | `RealMedia` | `.rm` `.rmvb` `.ra` | ✅ | ✅ | — | Reverse-engineered; demux plus encoded-audio mux and remux, no video writer | [MultimediaWiki](https://wiki.multimedia.cx/index.php/RealMedia) |
| [Smacker](https://en.wikipedia.org/wiki/Smacker_video) | `Smk` | `.smk` | ✅ | — | — | Reverse-engineered; no writer | [MultimediaWiki](https://wiki.multimedia.cx/index.php/Smacker) |
| [Blu-ray PGS (.sup)](https://en.wikipedia.org/wiki/Presentation_Graphic_Stream) | `Sup` | `.sup` | ✅ | ✅ | ✅ | Complete PCS-to-END display sets can be reassembled losslessly; bitmap/timing authoring is outside this pseudo-archive surface | [GitHub](https://github.com/mjuhasz/BDSup2Sub) |
| [VobSub](https://en.wikipedia.org/wiki/VobSub) | `VobSub` | `.idx` | ✅ | ✅ | — | Index plus one sub-picture stream, not a multi-track container; raw `.spu` input muxes to 2 KiB MPEG-PS sectors and extracted `.bin` chunks are written back byte-exact | [sam.zoy.org](http://sam.zoy.org/writings/dvd/subtitles/) |

### 🛡️ Executable packers (descriptors)

| Packer | Id | Extensions | State | Notes | Reference |
| --- | --- | --- | :---: | --- | --- |
| [UPX](https://en.wikipedia.org/wiki/UPX) | `Upx` |  | R | Signature/evidence detection plus in-process NRV payload decompression | [GitHub](https://github.com/upx/upx) |
| [ASPack](https://en.wikipedia.org/wiki/ASPack) | `AsPack` |  | R |  | [aspack.com](http://www.aspack.com) |
| ASProtect | `AsProtect` |  | R |  | [aspack.com](http://www.aspack.com) |
| aPACK (DOS exe) | `Apack` |  | R | Restores aPACK 1.00 programs (standard, `-s`, `-m` and tiny stubs) by running the stub in the built-in 8086 emulator; image, relocations and registers equal the original programs | [ibsensoftware.com](https://ibsensoftware.com/products_aPACK.html) |
| AXE (DOS exe) | `Axe` |  | R | Restores AXE 2.2 programs by emulating the stub; equal to the originals except SP two lower, as AXE starts them (UNP 4.11 agrees) | [Archive Team](http://fileformats.archiveteam.org/wiki/AXE) |
| BeRoEXEPacker | `BeRoExePacker` |  | R | Lists what the handler recovers: decompressed payload (LZMA or aPLib body, E8/E9 filter reversed), synthetic rebuild and `metadata.ini` with the level reached | [GitHub](https://github.com/horsicq/Detect-It-Easy) |
| bzexe | `Bzexe` |  | R |  | [sourceware.org](https://sourceware.org/bzip2/) |
| Crinkler | `Crinkler` |  | R |  | [GitHub](https://github.com/runestubbe/Crinkler) |
| DIET (DOS exe) | `Diet` |  | R | Restores DIET 1.00-1.45f EXE and COM files; files from DIET 1.45f come back byte-identical to UNP 4.11's restoration (Deark conversion) | [Archive Team](http://fileformats.archiveteam.org/wiki/DIET) |
| EXEPACK (DOS exe) | `ExePack` |  | R | Restores EXEPACK.EXE and LINK /EXEPACK programs; equal to UNP 4.11's restoration apart from the minimum allocation, which keeps the packed program's total memory (Deark conversion) | [Archive Team](http://fileformats.archiveteam.org/wiki/EXEPACK) |
| ExeLITE (DOS exe) | `ExeLite` |  | R | Restores ExeLITE programs by emulating the stub, the original header (allocation included) taken from where the stub keeps it | [sac.sk](https://www.sac.sk/download/pack/elite.zip) |
| FSG | `Fsg` |  | R |  | [GitHub](https://github.com/horsicq/Detect-It-Easy) |
| GoPacker | `GoPacker` |  | R |  | [GitHub](https://github.com/packing-box/docker-packing-box) |
| [gzexe](https://en.wikipedia.org/wiki/Gzip) | `Gzexe` |  | R |  | [gnu.org](https://www.gnu.org/software/gzip/manual/gzip.html) |
| Huan | `Huan` |  | R |  | [GitHub](https://github.com/frkngksl/Huan) |
| kkrunchy | `Kkrunchy` |  | R |  | [GitHub](https://github.com/farbrausch/fr_public) |
| [LZEXE (DOS exe)](https://en.wikipedia.org/wiki/LZEXE) | `LzExe` |  | R | Restores LZEXE 0.90/0.91/1.00a programs: image, relocations and registers equal UNP 4.11's restoration, minimum allocation as LZEXE recorded it (Deark conversion) | [Archive Team](http://fileformats.archiveteam.org/wiki/LZEXE) |
| MEW | `Mew` |  | R |  | [GitHub](https://github.com/horsicq/Detect-It-Easy) |
| MPRESS | `MPress` |  | R |  | [matcode.com](https://matcode.com/) |
| NsPack | `NsPack` |  | R |  | [GitHub](https://github.com/horsicq/Detect-It-Easy) |
| Origami | `Origami` |  | R |  | [GitHub](https://github.com/dr4k0nia/Origami) |
| Papaw | `Papaw` |  | R |  | [GitHub](https://github.com/dimkr/papaw) |
| PECompact 2 | `PeCompact` |  | R | Lists what the handler recovers: the LZMA payload, the memory image with sections at their RVAs (filter reversed) and per-section files; layout in [docs/PECOMPACT-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/PECOMPACT-ON-DISK.md) | [bitsum.com](https://bitsum.com/portfolio/pecompact/) |
| PEtite | `Petite` |  | R |  | [un4seen.com](https://www.un4seen.com/petite/) |
| PGMPAK (DOS exe) | `Pgmpak` |  | R | Restores PGMPAK 0.15 programs by emulating the stub (loaded high, child PSP); image, relocations, registers and allocation equal the original programs; UNP 4.11 agrees on image and relocations |  |
| [PKLITE (DOS exe)](https://en.wikipedia.org/wiki/PKLITE) | `PkLite` |  | R | Restores PKLITE 1.00-2.01 EXE and COM files (extra, large and 1.20 variants included); files from PKLITE 1.15 and 2.01 come back byte-identical to `pklite -x` and UNP 4.11 (Deark conversion) | [Archive Team](http://fileformats.archiveteam.org/wiki/PKLITE) |
| RLPack | `RlPack` |  | R | Lists what the handler recovers: per-section LZMA or aPLib blocks at their RVAs, x86 call/jump filter reversed | [GitHub](https://github.com/horsicq/Detect-It-Easy) |
| Shrinkler | `Shrinkler` |  | R |  | [GitHub](https://github.com/askeksa/Shrinkler) |
| Silent_Packer | `SilentPacker` |  | R |  | [GitHub](https://github.com/SilentVoid13/Silent_Packer) |
| [Themida](https://en.wikipedia.org/wiki/Themida) | `Themida` |  | R |  | [oreans.com](https://www.oreans.com/themida.php) |
| TINYPROG (DOS exe) | `TinyProg` |  | R | Restores TINYPROG 3.x programs by emulating the stub; image, relocations and registers equal the original programs | [Archive Team](http://fileformats.archiveteam.org/wiki/TINYPROG) |
| WinUpack / Upack | `WinUpack` |  | R | Lists what the handler recovers: the payload decoded with Upack's range coder, call/jump filter reversed | [GitHub](https://github.com/horsicq/Detect-It-Easy) |
| WWPACK (DOS exe) | `Wwpack` |  | R | Restores WWPACK 3.05 programs (P command) by emulating the stub; image, relocations and registers equal the original programs | [Archive Team](http://fileformats.archiveteam.org/wiki/WWPACK) |
| [VMProtect](https://en.wikipedia.org/wiki/VMProtect) | `VmProtect` |  | R |  | [vmpsoft.com](https://vmpsoft.com) |
| Yoda's Crypter | `YodaCrypter` |  | R |  | [sourceforge.net](https://sourceforge.net/projects/yodap/) |

### 🛠️ Executable packer handlers

`FileFormat.ExePackers` and `FileFormat.Upx` carry the packer descriptors above plus the `IExecutablePackerHandler` implementations that detect a packer, locate its payload and, where the format is understood, inflate it with the package's own building blocks. Levels: **Unpack** — payload located and decompressed to a memory image (a byte-identical pre-packing file is generally unreachable because packers rebuild imports, relocations and resources); **Locate** — packer recognised and its payload emitted, decompression not yet wired; **Detect** — recognition and diagnostics only (runtime protectors).

| Packer | Level | Core / notes |
| --- | --- | --- |
| UPX | Unpack | NRV2B/D/E and LZMA cores; full detect → decompress → memory image → synthetic rebuild. LZMA-mode payloads (method 14) are located and reported, not decoded. |
| ASPack | Unpack | Own LZ77 + Huffman core (`AsPackLzDecoder`), not aPLib. Region table drives an in-place restore of every packed section; the E8/E9 call filter is reversed. |
| BeRoEXEPacker | Unpack | Entry stub parsed for its immediates; LZMA (129 of 130 samples) or aPLib body decoded, E8/E9 filter reversed, `reconstructed.exe` emitted. |
| Eronana Packer | Unpack | Static LZ77 + canonical-Huffman decoder validated byte-for-byte against a real sample. |
| Enigma Virtual Box | Unpack* | `.enigma1`/`.enigma2` recognised; sampled corpus inflates through the managed aPLib path. Bundled file-tree extraction remains. |
| MEW | Unpack* | Section layout recognised; managed generic payload recovery emits `reconstructed.exe`; other variants fall back to payload location. |
| Molebox | Unpack | 2.x loader chain replayed: LCG keystream over an LZSS'd loader blob, IDEA-protected configuration, per-section IDEA + zlib. All 415 recoverable sections in the corpus come back byte-identical. The boxed data files list and extract through the `Molebox` archive format. |
| MPRESS | Unpack | 2.x: bare LZMA1 stream behind MPRESS's own 8-byte header, decoded through `BB_Lzma`; E8/E9 transform reversed. 1.x packs with another codec and stays at payload location. |
| Packman | Unpack | Shared aPLib PE pipeline; decompressed payload plus synthetic rebuilt PE. |
| PEtite | Unpack | Block table behind the entry stub replayed; every block inflated with the PEtite DEFLATE dialect; absolute-branch transform reversed. Imports, relocations and OEP are not rebuilt. |
| PECompact | Unpack | PECompact 2 LZMA codec: the bytes under the entry sequence are put back, the one LZMA stream is decoded, sections are placed by the table in the aPLib-compressed data block and the E8/E9 filter plus its exception lists are reversed. Code section byte-identical for 102 of 107 corpus originals; imports, resources and relocations are not rebuilt. Layout: [PECOMPACT-ON-DISK.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/PECOMPACT-ON-DISK.md) |
| RLPack | Unpack | Own `{sourceRva, destinationRva}` block table, one bare LZMA or aPLib stream per section; x86 call/jump filter reversed. All 130 corpus samples decompress. |
| WinUpack | Unpack | Upack's LZMA-idiom range coder plus call/jump filter, driven by the loader's parameter block; both container shapes decode. |
| Yoda's Crypter | Unpack | Stub walker replays the per-build byte cipher and restores the original entry point; 129 of 130 corpus samples decrypt. |
| LZEXE / PKLITE / EXEPACK / DIET (DOS) | Unpack | Stubs walked, LZ77 / run-length images decoded, relocation tables and headers rebuilt; checked against UNP 4.11 and `pklite -x` on files the real packers made (see `Compression.Tests/ExePackers/DosVectors`). |
| aPACK / ExeLITE / TINYPROG / AXE / WWPACK / PGMPAK (DOS) | Unpack | The packer's own stub runs in a built-in 8086/80186 emulator under a minimal DOS until the original program starts; relocations come from two runs at different load segments. Checked against the original programs those packers were given. |
| GZEXE / BZEXE | Unpack | Shell wrappers with embedded gzip / bzip2 payload; the original executable is restored statically. |
| Papaw | Unpack | ELF wrapper with obfuscated XZ/LZMA2 payload; appended original restored. |
| GoPacker | Unpack | Appended Zstandard executable payload restored. |
| Origami | Unpack | .NET wrapper with XORed raw-Deflate managed payload; original assembly restored. |
| PyPePacker | Unpack | Python zipapp PE wrapper; EntropyEncoding v2, RC6-CBC and gzip reversed. |
| PE-Toy | Unpack | `.petoy` shell section with aPLib payload through the shared aPLib PE pipeline. |
| Silent_Packer | Unpack | ELF64 XOR section-insertion wrapper; `.text` and entry point restored for the supported variant. |
| Huan | Unpack | PE64 loader with encrypted `.huan` section; embedded PE decrypted. |
| hXOR-Packer | Unpack | Stored and single-byte-XOR transforms reversed byte-for-byte; the bespoke-Huffman modes stay at payload location. |
| Xor_Packer | Unpack | .NET wrapper with Base64/XOR/Base64 settings; embedded PE decoded. |
| Alternate EXE Packer | Unpack | A UPX 3.96 front end; routed through the UPX pipeline rather than a duplicate detector. |
| _(generic aPLib PE)_ | Unpack | `aplib_pe` fallback: any PE whose section inflates to a clean aPLib stream. |
| _(generic NRV PE)_ | Unpack | `nrv_pe` fallback: any PE whose section inflates as NRV2B/2D/2E to a plausible payload. |
| FSG | Locate* | `FSG!` marker and t/ta/a layouts recognised; synthetic aPLib-FSG fixtures unpack through the generic path. |
| NsPack | Locate | `nsp0`/`nsp1` layout; `nsp1` opens with the relocated resource directory, then a second-stage loader, then the compressed data — the table has to be read before a decoder is written. |
| Neolite | Locate* | Ordinary section names; `.text` opens with the loader and no section is dense enough to be a single compressed image. |
| JDPack / Exe32pack / eXpressor / Alienyze | Locate | Packer section emitted as `compressed_payload.bin`; custom LZ recovery remains. |
| Amber | Locate | Reflective PE loader; a plaintext embedded PE is carved when present, the XOR/RC4-obscured payload is located otherwise. |
| SimpleDpack | Locate | `.dpack` blob plus stripped-section targets emitted; the published release did not match its documented LZMA container, so nothing is decoded against an unconfirmed format. |
| PE-Packer (czs108) | Locate | `.shell` section emitted; the +0xCC cipher and import rewrite are documented but their byte ranges live in a MASM-compiled shell with no reference binary. |
| squishy | Locate | `logicoma` section and credit text recognised against real 0.1.3/0.2.0 output; closed-source context-mixing payload is not decoded. |
| Themida / WinLicense, TELock, Yoda's Protector | Detect / Locate | Runtime protectors: the protected body is emitted as `protected_section_*.bin`; no decompression is claimed. Yoda's Protector's cipher and LZO1X stream are understood, the section-name restore is not. |
| Crinkler, kkrunchy, Shrinkler | Detect | Demoscene compressing linkers with undocumented context-mixing payloads; metadata and diagnostics only. |

Measured against the [chesvectain/PackingData](https://github.com/chesvectain/PackingData) corpus (130 samples per packer): recognition 2455 of 2470; of the 1562 samples with a pre-packing original, 1300 come back with a distinctive 32-byte run of that original in the recovered body. Per-packer counts and the analysis of the still-blocked packers are in [`docs/EXE-PACKER-NOTES.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/EXE-PACKER-NOTES.md). The Packing Box manifest audit (`DatasetProbe.PackingBoxPackersManifest_IsFetchableAndAuditsRegisteredHandlers`) reports which of its 104 packer entries have no handler yet.

### 🔗 Compound formats

`tar.gz`, `tar.bz2`, `tar.xz`, `tar.zst`, `tar.lz4`, `tar.lz`, `tar.br`, `tar.Z`, `tar.lzma` and `tar.lzo` are composed from the TAR descriptor and the matching stream descriptor (`CanCompoundWithTar`). Detection and writing reuse those two layers; there is no second TAR implementation.

### 🚧 Gaps

- **Media containers.** AVI, MPEG-TS, RealMedia and Smacker demux only; MP4, Matroska, ASF, Bink, FLV and MPEG-PS mux audio tracks only. This is a limit of what demuxing preserves, not of the container specs. The demuxers hand back each track as a codec elementary stream — AVC re-framed as Annex-B, AAC as ADTS, per-PID PES — and per-frame timestamps, interleaving order and the index live in the container layer that is dropped on the way out. Muxing those entries back would mean inventing presentation timing rather than restoring it, so the writers are not there. Closing this needs a demux surface that carries timed packets, not another writer. Bink, Smacker, RealMedia and ASF are additionally reverse-engineered rather than specified. M3U8, PGS `.sup` and VobSub are not container muxes at all: a playlist is a manifest referencing segments it does not contain, and the two subtitle formats are single streams. ISO-BMFF brands are parsed generically, without a brand registry.
- **Whole-image and typed-input writers** (Amiga disk archivers, DMS, sparse images, PBP, ICO/CUR/ANI, TTC, AppleSingle/AppleDouble, Wrapster, OVA) create only what their format can hold; arbitrary file trees are refused with a message rather than mangled.
- **Undocumented backup formats** (Acronis, AOMEI, EaseUS, Macrium, Paragon, Veeam) are decoded to the depth the evidence supports; unknown encrypted or index layers stay unknown.
- **Executable packers** blocked at Locate are listed above with the reason; the manifest audit names the unmapped ones.

## 🚀 Quick start

### Detect and list an archive

```csharp
using Compression.Registry;

using var input = File.OpenRead("payload.tar.gz");
var archive = FormatRegistry.DetectArchiveOperations(input);
foreach (var entry in archive.List(input))
  Console.WriteLine($"{entry.Name,-40} {entry.Size,12:N0}");
```
### Round-trip a compression stream

```csharp
using FileFormat.Brotli;

byte[] original = File.ReadAllBytes("page.html");
var format = new BrotliFormatDescriptor();
byte[] compressed = format.Compress(original);
byte[] restored = format.Decompress(compressed);
```

### Demux a media container

```csharp
using FileFormat.MpegPs;

using var vob = File.OpenRead("VTS_01_1.VOB");
var demuxer = new MpegPsFormatDescriptor();
demuxer.Extract(vob, "out", password: null, files: null); // stream_E0_mpeg2video.m2v, stream_BD_80_ac3.ac3, …
```

## 🏗️ Architecture

### Archive state model

A descriptor advertises what it can do twice, and the two must agree: a `FormatCapabilities` bit for quick gating, and the interface that carries the method the orchestrator calls.

| Implement… | …and the format gains |
| --- | --- |
| `IArchiveFormatOperations` | List / Extract / Test — **R** |
| `IArchiveCreatable` | Create — **WORM**; override `CreateFromStreams` for OOM-free creation |
| `IArchiveModifiable` | Add / Replace / Remove and purge (remove all) — **R/W**. The default implementation is the verified extract → edit → re-create rebuild; formats with a cheaper native editor override it |
| `IArchiveDefragmentable` | defrag |
| `IArchiveShrinkable` | shrink |
| `IWipeEmpty` / `IArchiveLayoutMap` | wipe (zero proven-dead gaps; the layout map also feeds the block-map preview) |
| `ILayoutOptimizable` | optimize |
| `IFileInternalLayoutMap` / `IFileInternalChunkMover` | reorder container metadata in place |
| `IStreamFormatOperations` | single-stream compress / decompress with `FormatCreateOptions` tunables |

`CanModify` is withheld from create-only formats whose checksum chain an append would break (WIM, split WIM) and from writers that reject an arbitrary edited member set (Wrapster, OVA), even though the rebuild machinery could run; `WriteCapabilityHonestyTests` enforces that every `CanModify` claimant implements `IArchiveModifiable`, and `ArchiveModifyRoundTripTests` proves the edit round-trips.

The full model — tiers, archive vs. pseudo-archive, the five maintenance verbs and the composite `compact`, the block-map display contract and the streaming paths — is specified in [`docs/ARCHIVE-MODEL.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/ARCHIVE-MODEL.md). How the verbs are provided without bespoke per-format code, and the rule that decides when `CanModify` may be advertised, are in [`docs/MAINTENANCE-MECHANISMS.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/MAINTENANCE-MECHANISMS.md). Per-verb coverage of the filesystem descriptors is the support matrix of [`Hawkynt.FileFormats.FileSystems/README.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/Hawkynt.FileFormats.FileSystems/README.md); for the archive descriptors it is the Maintenance column above.

### On-disk derivations

Measurements behind derived codec specifications are recorded in: [`docs/LZMS-ON-DISK.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/LZMS-ON-DISK.md) (WIM LZMS resources, verified by `wimlib-imagex verify`) and [`docs/QUANTUM-ON-DISK.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/QUANTUM-ON-DISK.md) (CAB Quantum folders, verified by `cabextract`). MCM 0.84 is documented in [`docs/MCM-ON-DISK.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/MCM-ON-DISK.md), derived from its GPL source as a specification and verified against mcm itself. The CTW 0.1 reference carries no licence, so its format was written down first and implemented from that: [`docs/CTW-ON-DISK.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/CTW-ON-DISK.md). The BitRock installer layout is documented beside its reader in [`Hawkynt.FileFormats.Archives/FileFormats/FileFormat.BitRock/FORMAT-NOTES.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/Hawkynt.FileFormats.Archives/FileFormats/FileFormat.BitRock/FORMAT-NOTES.md). Size ceilings of the underlying building blocks are measured in [`docs/LARGE-INPUTS.md`](https://github.com/Hawkynt/CompressionWorkbench/blob/main/docs/LARGE-INPUTS.md).

## 🧭 When to use this package

Use it when a .NET process needs to enumerate, extract, test, create, edit or inspect a broad range of archives, packages, images and streams without native archive libraries. If all you need is ordinary ZIP at default settings, `System.IO.Compression.ZipArchive` is simpler. Original-vendor encoder parity for proprietary formats is not implied: readable, writable, interoperable output is the goal.

## 📚 API reference

<!-- API:BEGIN generated by Hawkynt/RepositoryTemplate/package-readme — edit the XML docs in source, not here -->

Every public and protected member of all 2890 types, generated from the built assembly and its XML documentation, is in [REFERENCE.md](https://github.com/Hawkynt/CompressionWorkbench/blob/main/Hawkynt.FileFormats.Archives/REFERENCE.md).

<!-- API:END -->

## 🔌 Dependencies

| Dependency | Role |
| --- | --- |
| [`Hawkynt.Compression.Core`](https://www.nuget.org/packages/Hawkynt.Compression.Core/) | Shared compression, entropy, transform, bit-I/O and registry primitives |
| [`Hawkynt.FileFormats.Images`](https://www.nuget.org/packages/Hawkynt.FileFormats.Images/) | ICO/CUR payload conversion and ANI parsing behind the bundled bridge assemblies |
| Native archive/compression libraries | **None required at runtime.** |

## ⚠️ Limitations

- WORM is not R/W: creating a valid archive is different from safely editing one, and only descriptors with a proven edit path advertise `CanModify`.
- R/W by rebuild rewrites the container; formats whose listing renames entries (track images, chunked backup images, hash-keyed game archives) can only address entries by the names they list.
- LZFSE: `bvx1` blocks are read but never written. StuffIt X reads but does not write method 7 (JPEG), and encrypts only the data stream (not the catalog) when writing; method 7 refuses the JPEG layouts it does not reproduce (luma sampled more than twice per direction or chroma subsampled differently, 12-bit precision, frame types other than SOF0/SOF2, other component sets); and it does not put the English preprocessor in front of Brimstone, which does not mark its own end. Iron blocks whose recency list would overflow are stored, and such streams from elsewhere are refused. The UMX writer emits the envelope shell only. SFAR: LZX payload extraction is limited. Inno Setup: some versions expose no per-file extraction; creating an installer needs an installed Inno Setup 6.0 to 7.1.1 (its SetupLdr.e32, Setup.e32 and Default.isl are native code and text that are never shipped), and the installer has no uninstaller, script, components or encryption.
- PEA SRI*/HRI* cascades at strength 7 run scrypt over a 1 GiB table: opening one takes about a minute (pea itself needs one and a half to two).
- OLE2 (DOC / XLS / PPT / MSG / Thumbs.db / MSI) creation produces a valid CFB envelope, not the application's document or database streams.
- RAR and 7z creation target the implemented RAR4/RAR5 and 7z paths, not every historical writer version, and no vendor encoder heuristic is reproduced.
- LittleBit is lossy: decompression returns approximated weights, not the original bytes. Optimisation runs layer by layer (on the weights, or on supplied calibration activations), not as the papers' whole-model distillation over a training corpus, which needs a model runtime this package does not have. Large matrices at high ranks take minutes each.
- Media containers are demuxed at the container level; carried codecs are decoded only where the audio package provides them.
- MPEG-TS elementary streams are emitted as raw PES; MPEG-PS strips PES headers. PyInstaller onefile builds for Linux are detected as ELF by the stronger magic.
- Installer and package parsing is inspection only; no install logic or script is executed.
- Undocumented proprietary structures are documented only to the depth evidenced by code, tests and reference files. Unknown structure is not filled with guesses.

## ❤️ Support
If this project saves you time or money, consider supporting its development:

[![GitHub Sponsors](https://img.shields.io/badge/GitHub-Sponsors-EA4AAA?logo=githubsponsors)](https://github.com/sponsors/Hawkynt)
[![PayPal](https://img.shields.io/badge/PayPal-Donate-00457C?logo=paypal)](https://www.paypal.me/hawkynt)

## 📜 License

Licensed under LGPL-3.0-or-later — see the repository [LICENSE](https://github.com/Hawkynt/CompressionWorkbench/blob/main/LICENSE).
