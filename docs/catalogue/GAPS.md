# 🧾 Format catalogue — gaps

> What 7-Zip, libarchive, XADMaster, binwalk, Universal Extractor 2, PRONOM, Wikipedia and the German
> Wikipedia's list of compression programs know about that this repository does not, does only
> partly, or only reads. Snapshot of 2026-10-19; the German list was added on 2026-11-13.

The data is in [`reference-formats.csv`](reference-formats.csv): one row per real-world format,
codec or filesystem, with the sources that list it, the descriptor or building-block ids that cover
it here, and a gap type. [`our-registry.csv`](our-registry.csv) is the census of the registries the
mapping was checked against. `CatalogueConsistencyTests` fails when the CSV names an id that no longer
exists. It warns when a capability letter has drifted from the live descriptor.

## 📊 Headline numbers

| Measure | Value |
| --- | ---: |
| Catalogue rows | 1029 |
| … formats listed by at least one source | 586 |
| … registry ids no source lists (OURS-ONLY) | 443 |
| Source-listed rows mapped to something here | 429 / 586 (73.2 %) |
| … of rows listed by ≥ 2 sources | 152 / 159 (95.6 %) |
| … of rows listed by ≥ 3 sources | 77 / 77 (100.0 %) |
| … of rows listed by ≥ 4 sources | 43 / 43 (100.0 %) |

| Gap type | Rows | Meaning |
| --- | ---: | --- |
| `MISSING` | 154 | a source lists it; no descriptor or building block covers it |
| `READ-ONLY-BUT-SOURCES-WRITE` | 29 | we only read it; a source or the format's own tool writes it |
| `PARTIAL` | 59 | covered, but the reader handles only part of the format (see the table below) |
| `OK` | 344 | covered with no known gap against what the sources list |
| `OURS-ONLY` | 444 | in our registry, listed by none of the eight sources |

### Per source

"Mapped" means at least one of our ids covers the row, partial or not. "OK" excludes partial and
read-only rows.

| Source | Rows it lists | Mapped | % | OK |
| --- | ---: | ---: | ---: | ---: |
| 7-Zip (formats + codecs) | 96 | 94 | 97.9 | 89 |
| libarchive (formats + filters) | 28 | 28 | 100.0 | 27 |
| XADMaster / The Unarchiver | 127 | 110 | 86.6 | 94 |
| binwalk v3 | 79 | 56 | 70.9 | 51 |
| Universal Extractor 2 | 124 | 104 | 83.9 | 74 |
| PRONOM | 87 | 83 | 95.4 | 75 |
| Wikipedia | 268 | 200 | 74.6 | 162 |
| Wikipedia (de): list of compression programs | 124 | 83 | 66.9 | 51 |

These totals are computed from the checked-in CSV mapping, refreshed on 2026-11-20. The source inventories retain their original 2026-10-19 snapshot; the German list is revision 268525499 (2026-07-05). The detailed ranking and shell comparison below preserve that earlier audit; consult the CSV and runtime registries for current coverage.

## 📋 Wikipedia (de): Liste von Datenkompressionsprogrammen

[The German list](https://de.wikipedia.org/wiki/Liste_von_Datenkompressionsprogrammen) names
programs, not formats. It has a table of 58 archivers and front-ends, 47 executable packers and 7
unpackers or identifiers. Two files hold it:

- [`sources/wikipedia_de_programs.tsv`](sources/wikipedia_de_programs.tsv): one row per program,
  the formats it lists, the row of its own format, and a status;
- [`sources/wikipedia_de.tsv`](sources/wikipedia_de.tsv): one row per format those programs
  handle, mapped to the catalogue row it marks in `src_wikipedia_de`, with its status and what
  would close the gap.

Status: **FULL**, read and write proven (catalogue gap `OK` with read and create); **PARTIAL**,
read-only or only some methods; **MISSING**, no descriptor; **REFUSED**, no descriptor and a
reason recorded; **NOT-A-FORMAT**, a front-end or tool that only uses other programs' formats.
Front-ends were resolved to the formats they list, and those formats were checked.

| Status | Formats | Programs (table) | Packers | Identifiers |
| --- | ---: | ---: | ---: | ---: |
| FULL | 50 | 20 | 1 |  |
| PARTIAL | 30 | 12 | 16 |  |
| MISSING | 50 | 9 | 29 |  |
| REFUSED | 2 | 1 |  |  |
| NOT-A-FORMAT | 2 | 16 | 1 | 7 |
| **Total** | **134** | **58** | **47** | **7** |

Six of the 50 missing formats could not be identified (IZArc's ENC and MBF; QuickZip's Czip,
LZA, RS and SGX), so they have no catalogue row. Of the 47 packers, three have an
`ExecutablePackerHandler` but no descriptor (eXPressor, exe32pack, NeoLite); BeRoEXEPacker,
RLPack, WinUpack and PECompact are listed through descriptors over their handlers. The catalogue counts them as `MISSING` because it maps
descriptors only.

### Ranked gaps

Ranked by real-world prevalence: 3 means everyday files, 2 means common within a niche, 1 means
rare. Ties are broken by the number of catalogue sources. The first 30 rows:

| # | Format | Status | Weight | What would make it real |
| ---: | --- | --- | :---: | --- |
| 1 | ZIP | PARTIAL | 3 | Done: WinZip JPEG (96) is read (a WinZip 21 sample) and written (unar extracts ours); WinZip MP3 (94) is read and written (a WinZip 21 sample and packMP3 output). WavPack (97) is read only, with no WinZip-written sample. Password-based 3DES-168 strong encryption is read and written, checked against PKZIP 14.40 both ways; certificate-based and RC2 strong encryption still need samples (PKZIP 14.40 offers only AES and 3DES-168). |
| 2 | NSIS | PARTIAL | 3 | Creation uses externally supplied NSIS 3 Unicode stubs; zlib, bzip2 and LZMA, solid or not, are verified with the original stubs and 7-Zip. Uninstallers and custom scripts are not written. |
| 3 | UPX | PARTIAL (read-only) | 3 | Writing refused: provable output needs UPX's GPL loader stubs. |
| 4 | PECompact | PARTIAL (read-only) | 3 | Done: the PeCompact descriptor lists what the handler recovers (125 of 127 PackingData samples decompress; code byte-identical for 102 of 107 originals, layout in [PECOMPACT-ON-DISK](../PECOMPACT-ON-DISK.md)). The two samples with a non-aPLib data block are refused; packing is not a goal. |
| 5 | ACE | PARTIAL | 2 | The writer lacks the ACE 2.0 SOUND/PIC modes. Oracle: unace, acefile (BSD-2). |
| 6 | StuffIt | PARTIAL | 2 | Every compression method reads: method 6 (fixed Huffman) passes the stored CRC-16 of a StuffIt 1.x archive and equals StuffIt-Go's output, method 8 (MW) is verified with unar on StuffIt 1.x archives; segmented sets are read and written, verified with unar on our own sets (no real sample); method 14 is read and verified with unar; classic DES and StuffIt 5 RC4 reads and writes are proven. Rung 1: XADMaster (LGPL); oracle: unar. |
| 7 | StuffIt X | PARTIAL | 2 | Method 7 (JPEG recompression) and AES, Blowfish, DES and RC4 encryption are read: StuffIt Deluxe's own archives restore testfile.jpg byte for byte and open with their password (rung 1: KaitoKit, MIT; unar decodes neither). Encryption is written too (one AES-256, Blowfish, DES or RC4 layer over the data stream), and StuffIt Expander 2011 expands it; method 7 is not written. Archives with a recovery record are refused; their layout is measured in [STUFFITX-RECOVERY-ON-DISK](../STUFFITX-RECOVERY-ON-DISK.md). Every other coding is read and the writer stores or codes Deflate, Brimstone, Darkhorse, Cyanide, Blend, Obscured and Iron streams, optionally behind the English or x86 preprocessor, all verified with unar; StuffIt Expander 2011 expands our stored, Deflate, Brimstone, Darkhorse, Iron and Obscured archives, folders included, but refuses our Cyanide and Blend streams. Rung 1: XADMaster (LGPL); oracles: unar, StuffIt Expander. |
| 8 | ALZip | OK | 2 | Done: split sets read and written; obfuscated deflate (method 3) read and written (rung 1: XADMaster), our method-3 output extracted byte-exact by unar, ALZip 5.52 and Bandizip 7.38. No ALZip release we could run writes method 3, so no ALZip-made method-3 sample exists. |
| 9 | PEA | OK | 2 | Done: volume sets, every single-cipher encryption and the TRI*/SRI*/HRI* triple cascades are read and written, single files and volume sets edited in place, all verified with pea. Rung 1: PeaZip is LGPL-3; the pea CLI is the oracle. |
| 10 | PAK (NoGate) | PARTIAL | 2 | Read by the ARC reader: Crushed (method 10, rung 1 XADMaster) and Distilled, checked on NoGate's own PAK 2.51 distribution (every member's CRC-16, unar). .pak names route to other PAK formats (open as .arc); self-extractors are not opened; not written (PAK 2.51 under DOSBox would be the oracle). |
| 11 | 7-Zip-zstd coders in 7z | PARTIAL | 2 | Write Zstandard, Brotli and LZ4 (the encoders exist); decode LZ5 and Lizard (BB_Lizard exists). Oracle: 7-Zip-zstd. |
| 12 | ASPack | PARTIAL (read-only) | 2 | The read side is real; creating packed executables is not a goal. |
| 13 | DIET | OK | 2 | Done: EXE and COM files are restored against DIET 1.45f and UNP 4.11; data files are read (all three layouts) and written (DietData), DIET 1.45f restoring ours. |
| 14 | EXECryptor | MISSING | 2 | Runtime protector: detection is the ceiling; needs samples. |
| 15 | FSG | PARTIAL (read-only) | 2 | Remaining variants against the corpus originals. |
| 16 | LZEXE | PARTIAL (read-only) | 2 | The read side is real. |
| 17 | MEW | PARTIAL (read-only) | 2 | Non-standard LZMA framing variants remain. |
| 18 | MPRESS | PARTIAL (read-only) | 2 | MPRESS 1.x codec undecoded; corpus samples exist. |
| 19 | NsPack | PARTIAL (read-only) | 2 | Payload located only; decode the nsp1 loader table (130 corpus samples). |
| 20 | Obsidium | MISSING | 2 | Runtime protector: detection is the ceiling; needs samples. |
| 21 | PESpin | MISSING | 2 | Runtime protector: detection is the ceiling; needs samples. |
| 22 | PEtite | PARTIAL (read-only) | 2 | Rebuild imports, relocations and OEP. |
| 23 | PKLITE (DOS) | PARTIAL (read-only) | 2 | The read side is real. |
| 24 | RLPack | PARTIAL (read-only) | 2 | Done: the RlPack descriptor lists what the handler recovers; packing is not a goal. |
| 25 | Themida | PARTIAL (read-only) | 2 | Virtualising protector: detection is the honest ceiling. |
| 26 | WinUpack | PARTIAL (read-only) | 2 | Done: the WinUpack descriptor lists what the handler recovers; packing is not a goal. |
| 27 | VMProtect | PARTIAL (read-only) | 2 | Virtualising protector: detection is the honest ceiling. |
| 28 | FreeArc | PARTIAL | 1 | mm and external compressors; FreeArc (GPL) is an oracle only. |
| 29 | Compact Pro | PARTIAL | 1 | Multi-volume archives; encrypted entries are read but not written (no producer accepts ours); decryption verified against MacExtract (rev 4b507c2…) only; no real Compact Pro-encrypted sample. |
| 30 | KGB Archiver | PARTIAL | 1 | KGB Archiver 2 (PAQ7-based) and encrypted .kge are not read; KGB is GPL, so rung 2 with the kgb2 binary as oracle. |

The other 46 are rare (weight 1). In rank order: BlakHole, GCA
(refused), WinHKI, ICE (refused), PAQ, WinRK, SQX, UC2, YZ1, then single-source rows. Among the
single-source rows, Courgette has a BSD-3 source to convert (btoa is now read and written). QUAD needs its licence checked. IMP, JAR (.j), PAE, Aladdin Private File, Central Point
SFX, FLAMFILE and x-PRESS are closed. The rest are executable packers with no specification or
sample (four of them have handlers). For the full order, sort
[`sources/wikipedia_de.tsv`](sources/wikipedia_de.tsv) by `weight`, then by the catalogue
row's `source_count`.

## 🕳️ Original missing-format ranking (2026-10-19)

Ranking: two points per source that lists the format, plus a prevalence weight of 1–3 (3 means you
meet it in everyday files). The weights are a judgement call and are shown in the table. Ties are broken by source count, then by name. The first 40 rows:

| # | Format | Kind | Listed by | Weight | Why it matters |
| ---: | --- | --- | --- | :---: | --- |
| 1 | PEA (PeaZip) | archive | UniExtract, PRONOM, Wikipedia | 2 | the only missing format that three sources list; the [format is published](https://peazip.github.io/pea-file-format.html) |
| 2 | Android boot image | firmware | binwalk, UniExtract | 3 | in every Android firmware dump; the header is documented by AOSP |
| 3 | InstallShield (CAB v5+ / setup exe) | installer | UniExtract, PRONOM | 3 | one of the most common Windows installers of the 1990s–2010s |
| 4 | Apple Disk Copy 4.2 | disk image | PRONOM, Wikipedia | 2 | the classic Mac floppy image; small, fixed layout |
| 5 | ISZ (compressed ISO) | disk image | UniExtract, Wikipedia | 2 | UltraISO's native image format |
| 6 | KiriKiri XP3 | game | UniExtract, Wikipedia | 2 | a widespread visual-novel engine archive |
| 7 | Mozilla ARchive (MAR) | archive | PRONOM, Wikipedia | 2 | Firefox/Thunderbird update packages; documented |
| 8 | PHP archive (PHAR) | package | UniExtract, Wikipedia | 2 | PHP application bundles; the format is in the PHP manual |
| 9 | PowerISO DAA | disk image | UniExtract, Wikipedia | 2 | PowerISO's native image format |
| 10 | Windows Help (HLP) | document | UniExtract, PRONOM | 2 | the legacy WinHelp container with an LZ77 variant inside |
| 11 | DGCA | archive | UniExtract, Wikipedia | 1 | Japanese archiver |
| 12 | KGB Archiver | archive | UniExtract, Wikipedia | 1 | PAQ-based archiver; Wikipedia's writing table lists a writer |
| 13 | LogFS | filesystem | binwalk, Wikipedia | 1 | flash filesystem found in embedded images |
| 14 | MagicISO UIF | disk image | UniExtract, Wikipedia | 1 | MagicISO's native image format |
| 15 | PAK (NoGate ARC extension) | archive | XAD, Wikipedia | 1 | ARC superset; our `Pak` is the unrelated Quake PAK |
| 16 | sfArk | compression | UniExtract, Wikipedia | 1 | compressed SoundFont distribution format |
| 17 | CAB self-extractor (IExpress / MSCF SFX) | installer | UniExtract | 3 | `CabReader` requires `MSCF` at offset 0, so SFX-wrapped cabinets are not found |
| 18 | LUKS | disk image | binwalk | 3 | the standard Linux disk-encryption header |
| 19 | Linux LVM2 | partition table | 7-Zip | 3 | common on Linux servers; partition type 0x8E is recognised, the volumes are not |
| 20 | Linux kernel image (zImage/Image) | firmware | binwalk | 3 | every embedded Linux firmware |
| 21 | StuffIt Arsenic (method 15) | codec | XAD | 3 | the default method of StuffIt 5 and later, so most later `.sit` files cannot be extracted |
| 22 | VMFS | filesystem | Wikipedia | 3 | VMware datastores |
| 23 | WiX Burn bundle | installer | UniExtract | 3 | the bootstrapper behind many current MSI-based setups |
| 24 | Windows Update package (MSU) | installer | UniExtract | 3 | Windows update packages (CAB-based) |
| 25 | Wise Installer | installer | UniExtract | 3 | common 1990s–2000s Windows installer |
| 26 | AFF (v1–3) | disk image | Wikipedia | 2 | forensic image; only AFF4 is implemented (`Aff4`) |
| 27 | Android Archive (AAR library) | package | PRONOM | 2 | ZIP-based Android library package |
| 28 | Android Verified Boot (vbmeta) | firmware | 7-Zip | 2 | Android firmware metadata |
| 29 | Android logical partitions (`super.img`) | partition table | 7-Zip | 2 | the dynamic-partition container on every recent Android device |
| 30 | Apple Archive (`.aar`) | archive | Wikipedia | 2 | Apple's current archive format (`aa` tool) |
| 31 | Clickteam Install Creator | installer | UniExtract | 2 | Windows installer |
| 32 | Dreamcast GDI | disk image | UniExtract | 2 | GD-ROM dumps |
| 33 | ECM (Error Code Modeler) | disk image | UniExtract | 2 | the usual wrapper for CD images in retro distributions |
| 34 | InstallAware | installer | UniExtract | 2 | Windows installer |
| 35 | Internet Archive ARC (crawl) | archive | PRONOM | 2 | the predecessor of WARC; web archives still hold it |
| 36 | LTFS | filesystem | Wikipedia | 2 | the tape filesystem on LTO-5 and later |
| 37 | MIME HTML archive (MHT) | document | UniExtract | 2 | browser "single file" saves |
| 38 | Outlook Express mailbox (DBX) | document | UniExtract | 2 | legacy mail store |
| 39 | PKWARE Strong Encryption | encryption | 7-Zip | 2 | ZIP SES; 7-Zip lists it read-only |
| 40 | Safari webarchive | document | PRONOM | 2 | binary plist web archive |

Below the top 40, the remaining 197 `MISSING` rows are, by kind:

| Kind | Rows | Typical members |
| --- | ---: | --- |
| filesystem | 63 | historical, mainframe, appliance and flash filesystems (Wikipedia; SOS from XAD) |
| archive | 28 | historical archivers from Wikipedia (UC2, RK, YZ1, Zzip, …) and Amiga MDC / MXM |
| firmware | 27 | vendor firmware headers and obfuscations (binwalk) |
| installer | 18 | Windows installer builders (UniExtract) |
| disk image | 15 | flux and tape images (A2R, MOOF, SCP, Pasti, PZX, …) and Amiga disk packers |
| codec / encryption / filter | 19 | StuffIt and StuffIt X methods, DiskDoubler, Compact Pro, WinZip JPEG/WavPack, Swap2/4 |
| game | 10 | engine archives (UniExtract) |
| compression | 8 | pack, bzip 0.21, grzip, genozip, TERSE, … |
| other | 9 | recovery files, documents, executables |

Filter the CSV on `gap=MISSING` for the full list.

## ✍️ Read-only here, written elsewhere

Every catalogued row where a source records write support (7-Zip, libarchive, and Wikipedia's
"Comparison of file archivers" writing table) is creatable here. So this list comes from the
`native_writer` column: the format's own reference tool writes it, and we only read it.

| Format | Ours | Native writer | Listed by |
| --- | --- | --- | --- |
| Apple Partition Map | `PartitionedDisk` | pdisk / hdiutil | 7-Zip, PRONOM |
| GUID Partition Table (GPT) | `PartitionedDisk` | sgdisk / gdisk | 7-Zip, binwalk |
| MBR partition table | `PartitionedDisk` | fdisk / sfdisk | 7-Zip, binwalk |
| pcapng | `Pcapng` | dumpcap / Wireshark | binwalk, PRONOM |
| Acronis True Image | `AcronisTib`, `AcronisTibx` | Acronis True Image | Wikipedia |
| BeeGFS | `BeeGfs` | beegfs-setup-storage | Wikipedia |
| BitRock InstallBuilder | `BitRock` | InstallBuilder | UniExtract |
| NSIS installer | `Nsis` | makensis | 7-Zip, XADMaster, UniExtract |
| GPFS / IBM Storage Scale | `Gpfs` | mmcrfs | Wikipedia |
| GlusterFS | `GlusterFs` | gluster volume create | Wikipedia |
| HxC Floppy Emulator (HFE) | `Hfe` | HxC Floppy Emulator tool | PRONOM |
| JuiceFS | `JuiceFs` | juicefs format | Wikipedia |
| Lustre | `Lustre` | mkfs.lustre | Wikipedia |
| MooseFS | `MooseFs` | mfschunkserver | Wikipedia |
| Parchive (PAR/PAR2) | `Par2` | par2cmdline | Wikipedia |
| Raw disk image | `PartitionedDisk` | dd | Wikipedia |
| SQLite database | `Sqlite` | sqlite3 | UniExtract |
| Tahoe-LAFS | `TahoeLafs` | tahoe create-node | Wikipedia |
| UPX-packed executable | `Upx` | upx | UniExtract |
| Venti (Plan 9) | `Venti` | venti fmtarenas (plan9port) | Wikipedia |
| WOZ (Apple II) | `Woz` | Applesauce | PRONOM |
| pcap | `Pcap` | tcpdump | PRONOM |

`AcronisTib`, `Refs` and `TahoeLafs` declare `CanModify` without `CanCreate`: they can edit an
existing instance but cannot make a new one.

## 🧩 Partial readers

Found by reading the extract paths (`NotSupportedException` branches, method switches), not by
running real-world samples. The file named at the end of each row is where the limit sits.

| Format | Ours | Sources | What is missing |
| --- | --- | :---: | --- |
| 7z | `SevenZip` | 7 | header data in an external stream refused, which 7-Zip never writes (SevenZipHeaderCodec.cs) |
| ZIP | `Zip` | 7 | certificate-based, two-key 3DES and RC2 strong encryption refused; password-based AES and 3DES-168 strong encryption is read and written (ZipStrongEncryption.cs). WavPack (97) is read only, from WavPack-produced payloads, with no WinZip-written sample (ZipMethodCodecs.cs) |
| LHA / LZH | `Lzh` | 6 | every method and header level of lhasa's test suite reads except LHARK's lk7; lh2, lh3, lhx, pm1 and pm2 are read-only; self-extracting executables are not opened (LhaReader.cs) |
| StuffIt X | `StuffItX` | 4 | Method 7 is read but not written; StuffIt Expander refuses our Cyanide and Blend streams |
| zoo | `Zoo` | 4 | LZH method (2) unsupported (ZooReader.cs) |
| BCM | `Bcm` | 1 | BCM 2.x files (`BCM2`) refused: bcm 2.03 is exe-only; its framing, CRC-32C and libsais BWT are measured but its LZP and context-mixing model are not ([BCM2-ON-DISK.md](../BCM2-ON-DISK.md)); BCM 1.x reads and writes (BcmStream.cs) |
| ALZip | `AlZip` | 3 | store and deflate only (AlZipReader.cs) |
| APFS | `Apfs` | 3 | Fusion: tier-2 blocks held in the write-back cache are refused; per-file-key encryption refused; encrypted volumes are read with the password but not created or edited, as apfsck cannot check them (ApfsReader.cs) |
| Compiled HTML Help (CHM) | `Chm` | 3 | content sections above 1 unsupported (ChmReader.cs) |
| FreeArc | `FreeArc` | 3 | only storing and lzma blocks decode; tornado/ppmd/lzp/grzip/rep/delta/exe and encryption are refused (FreeArcMethods.cs) |
| QCOW / QCOW2 | `Qcow2` | 3 | an image marked corrupt is read but not edited (Qcow2Structures.cs) |
| SquashFS | `SquashFs` | 3 | v1-v3 and the sqlzma LZMA build are read only, never written; the 3.0 LZMA build ("hsqt") is read too; vendor LZMA builds that keep the plain magic are refused (SquashFsLegacyReader.cs) |
| UDF | `Udf` | 3 | type-1 partition maps only: no VAT/sparable/metadata partitions (UDF 1.50+ media) (UdfReader.cs) |
| Windows PE | `Mz`, `PeResources` | 3 | archive view of resources/overlay, not a full PE section extractor |
| SQX | `Sqx` | 1 | audio (5), text/PPMd (6) and ultra (7) methods, encryption and split volumes are refused (SqxReader.cs) |
| Compact Pro | `CompactPro` | 2 | stored and RLE only; LZ+RLE and LZ+Huffman unsupported (CompactProReader.cs) |
| DiskDoubler | `DiskDoubler` | 2 | single files only (no DDAR/DDA2 archives); methods 0, 1, 6, 9 decoded and checked against unar on real files; 2-5, 7, 8, 10 and delta refused (DiskDoublerReader.cs) |
| EnCase / Expert Witness (E01) | `Ewf` | 2 | single segment only (no .E02+), no L01 logical evidence, no Ex01 (EwfReader.cs) |
| PackIt | `PackIt` | 2 | encrypted PMa5/PMa6 entries refused; stored and Huffman entries verified on real archives against unar (PackItReader.cs) |
| Comic Book Archive | `Cbz`, `Cbr`, `Cb7` | 1 | .cbt (tar) and .cba (ACE) have no descriptor |
| DMS (Disk Masher) | `Dms` | 1 | NONE/SIMPLE/QUICK only; MEDIUM/DEEP/HEAVY1/HEAVY2 throw (DmsReader.cs) |
| EGG (ALZip) | `Egg` | 1 | store and deflate only; bzip2/LZMA/AZO, encryption and split archives unsupported (EggReader.cs) |
| Encoded text (uu/xx/b64/BinHex/yEnc) | `UuEncoding`, `B64Encoding`, `BinHex`, `YEnc` | 1 | no XXEncode descriptor |
| HA | `Ha` | 1 | stored only; HSC and ASC throw (HaReader.cs) |
| MS-DOS COMPRESS (KWAJ) | `Kwaj` | 1 | methods 2 (LZSS) and 3 (LZ+Huffman) throw (KwajStream.cs) |
| RAR audio / VM filters | `Rar` | 1 | RAR3 filters matched to the six standard programs only; no general RarVM (Rar3Decoder.cs) |
| ReFS | `Refs` | 1 | creating volumes and defragmenting refused; edits limited to overwrite, replace, rename, remove and add of files held in their directory row, and creating directories (RefsFormatDescriptor.cs) |
| RPG Maker archives | `Rgss` | 1 | RGSSAD v1-3 only; MV/MZ asset encryption (.rpgmv*) has no descriptor |
| Unity assets / bundles | `UnityBundle` | 1 | UnityFS bundles only; .unitypackage (tar.gz) and serialized-file internals are not handled |
| Windows thumbnail cache | `ThumbsDb` | 1 | Thumbs.db only; thumbcache_*.db has no descriptor |
| tar + compression (tar.gz/.bz2/.xz/.zst/.lz/.lz4/.br) | `TarGz`, `TarBz2`, `TarXz`, `TarZst`, `TarLzip`, `TarLz4`, `TarBr` | 1 | tar.Z / tar.lzma / tar.lzo have no compound descriptor (open via the stream format) |
| tar sparse files | `Tar` | 1 | GNU/PAX sparse members are not hole-reconstructed (TarReader.cs) |

### ⚠️ Found along the way (flagged, not fixed here)

- **Earlier silent-output findings.** The original audit named archive readers and disk-image paths that returned stored or compressed bytes as file content. Those observations do not describe the current implementations: the archive readers have since been corrected or removed; Btrfs decodes zlib/LZO/zstd extents and rejects unsupported encodings; VHDX resolves partial blocks through sector bitmaps and the parent; compressed VMDK grains are read through `VmdkVirtualDisk`. Current format limitations belong in `reference-formats.csv` and the corresponding reader tests, rather than this historical bug list.

- **Stale comments.** The "(not supported)" comments in `ArcConstants.cs` describe methods the
  reader does decode.

## 🚫 Refused: named codecs that cannot be made real

Codecs this repository once offered under a real codec's name without being that codec. Their own
algorithms were renamed; the real codec is refused for the reason given, so no descriptor or block
claims it.

| Codec | Why it is refused | The old code is now |
| --- | --- | --- |
| [cmix](https://github.com/byronknoll/cmix) (Byron Knoll) | GPL-3.0, so only a clean-room rewrite from a derived specification would do; cmix v21 is some 22,000 lines of models including LSTM and other floating-point networks whose results depend on the C library's `exp`/`log`/`tanh`, so byte-exact output from managed code cannot be proven, and the reference needs about 32 GB of RAM to run as an oracle on this machine | `BB_ContextMixingWordMatch`; the `.cmix` descriptor, which wrote an order-0 stream under cmix's name, is removed |
| [paq8hp12](http://mattmahoney.net/dc/text.html) (Rhatushnyak, Mahoney, Skibinski) | GPL, so only a clean-room rewrite from a derived specification would do, of some 5,500 lines (the PAQ8 model set tuned for English text plus its WRT word transform) whose mixer arithmetic follows its MMX/SSE2 code; and every stream depends on two data files it ships under the GPL, a 465 KB transform dictionary and a 465 KB model-training text, read at run time, which this LGPL repository cannot carry | `BB_ContextMixingSelectedWeights` |
| LZTURBO (powturbo) | closed format: the codec is distributed only as binaries and no description of its bitstream has been published, so there is nothing to convert, derive a specification from, or prove against beyond black-box output | removed: it was an LZ4-style byte-aligned LZ77 (4-bit literal and match lengths, 255-continued) with 3-byte offsets in a block header of our own, which `BB_Lz4` already covers with a real format |

## 🗑️ Removed: formats that do not exist

Descriptors this repository once offered for a format no specification, tool or disc describes.
They are deleted rather than kept under an invented name.

| Name it carried | Why it was removed |
| --- | --- |
| MFS-1 ("Acorn Master File System v1", `Mfs1`, `.mfs`/`.mfsd`) | No Acorn documentation, BeebWiki page, emulator or disc-image tool knows a format of that name; the BBC Master's own filing systems are DFS and ADFS. The descriptor was the Acorn DFS catalogue under another name, and oaknut-disc read and validated its images as plain Acorn DFS. It was not the classic Macintosh File System either (MDB signature `0xD2D7`), which is the separate `Mfs` descriptor. DFS images stay covered by `Bbc`. |

## ➕ Ours only

These registry ids are listed by none of the sources (456 at the 2026-10-19 snapshot, 437 now that the German list names some of them):

| Kind | Count | Typical members |
| --- | ---: | --- |
| archive | 185 | game archives (`Big`, `Gob`, `Grp`, `Hog`, `Mpq`, `Vpk`, `Wad`), document containers (`Docx`, `Odt`, `Epub`, `Xps`), scientific/data stores (`Hdf5`, `NetCdf`, `Parquet`, `Fits`), backup images (`Aomei`, `Macrium`, `Veeam`, `Paragon`), exe packers (`AsPack`, `Themida`, `VmProtect`) |
| media | 128 | audio codecs and containers, tracker modules, image and video demuxers |
| codec | 98 | building blocks no source names as a method (LZ77 family, entropy coders, context mixers) |
| filesystem | 27 | retro and niche filesystems (`TrDos`, `Ti99`, `Human68k`, `Pc98`, `Xenix`, `SysV`, `LittleFs`, `DoubleSpace`, `Stacker`, `Vdfs`) |
| compression | 18 | stream formats such as `Lzham`, `Lizard`, `Density`, `Yaz0`, `RefPack`, `Rnc`, `BriefLz` |

A few of these are plain ZIP/OLE2 variants that 7-Zip opens as ZIP or Compound, without naming them
separately: `Docx`, `Xlsx`, `Pptx`, `Odt`, `Epub`, `Xpi`, `Ipa`. They count as ours-only here only
because no source gives them a row of their own.

## 🖥️ The shell against 7-Zip File Manager, WinRAR and PeaZip

Evidence below is the original 2026-10-19 snapshot of `Compression.NativeUI`, `Compression.Shell` and `Compression.CLI`; it is retained as audit history, not a current feature matrix.

| Feature | 7-Zip FM | WinRAR | PeaZip | Here |
| --- | :---: | :---: | :---: | --- |
| Multi-volume create | ✓ | ✓ | ✓ | ✗ in the UI. The create dialog has no volume size. The library writes split WIM (`Swm`) and has `SplitFile` |
| Multi-volume extract | ✓ | ✓ | ✓ | ◐ `.001` sets via `SplitFile`; no RAR/ZIP/7z volume-set handling found |
| Encryption on create | ✓ | ✓ | ✓ | ✓ password, encrypt names (7z/RAR), AES choice (ZIP) |
| Password prompt on open/extract | ✓ | ✓ | ✓ | ✗ every GUI call passes `password: null`; encrypted archives report "no password" |
| Archive comments | ✓ (ZIP) | ✓ | ✓ | ✗ no view/edit |
| Test integrity | ✓ | ✓ | ✓ | ✓ Archive → Test (Ctrl+T), CLI `test` (no password, see above) |
| Repair / recovery records | ✗ | ✓ | ◐ | ✗ |
| Benchmark | ✓ | ✓ | ✓ | ✓ `BenchmarkWindow`, CLI `benchmark` (per building block) |
| SFX creation | ✓ | ✓ | ✓ | ✓ console or windowed stub per target runtime (7z/ZIP/RAR) |
| Hash / checksum tool | ✓ (CRC/SHA) | ◐ | ✓ | ✗ no command, although `Hawkynt.Algorithms.Checksums`/`Hashing` provide the algorithms |
| Archive conversion | ✗ | ✓ | ✓ | ✓ File → Convert, CLI `convert` / `convert-archive` / `convert-fs` |
| Drag-drop in and out | ✓ | ✓ | ✓ | ✓ lazy virtual files out, files and mail attachments in |
| Thumbnails / preview | ✗ | ◐ | ◐ | ✓ preview pane (image/text/hex), thumbnail view |
| Explorer context menu | ✓ | ✓ | ✓ | ✓ open, extract here/to folder, add to ZIP/7z |
| Edit inside archive (add/delete/rename) | ✓ | ✓ | ✓ | ✓ where the descriptor declares `CanModify`; rename in ZIP and several filesystem images |
| Search inside archives | ◐ | ✓ | ✓ | ✗ no filter box (strings search only in the analysis window) |
| Two-pane file manager | ✓ | ✗ | ✗ | ✗ single pane with tree and breadcrumb |
| Favorites / history | ✓ | ✓ | ✓ | ◐ back/forward history only |
| Scheduled backup / profiles | ✗ | ◐ | ✓ | ✗ (CLI `batch` templates only) |
| Secure delete | ✗ | ✓ | ✓ | ◐ wipe free space inside images only |
| Localization | ✓ | ✓ | ✓ | ✗ hard-coded English |
| Dark theme | ✗ | ✓ | ✓ | ✗ |
| Mount as drive | ✗ | ✗ | ✗ | ✓ Dokan / FUSE when present |
| Filesystem maintenance (defrag, shrink, compact) | ✗ | ✗ | ✗ | ✓ Defragment tab with block map |
| Analysis / carving / reverse engineering | ✗ | ✗ | ✗ | ✓ analysis window, CLI `analyze` / `carve` / `reverse-engineer` |

The reference-tool columns record common knowledge of each tool's current release, not a re-test;
◐ means partial or plugin-dependent. Largest UI gaps, in order:

1. a password prompt on open/extract;
2. multi-volume create/extract;
3. archive comments;
4. a hash tool;
5. search inside an archive;
6. repair/recovery records;
7. localization and a dark theme.

## 🔧 How the catalogue was built

- **Sources** (raw snapshots in [`sources/`](sources/)):
  - 7-Zip: the 7-zip.org format lists, plus the handler and codec file names in the `ip7z/7zip`
    source tree. R/W comes from the 7-zip.org pack/unpack lists.
  - libarchive: the README, plus the `archive_{read,write}_*` file names. tar and cpio variants are
    merged into one row each.
  - XADMaster / The Unarchiver: the theunarchiver.com list, plus the `XAD*Parser`/`*Handle` files and
    the libxad clients present in the `MacPaw/XADMaster` tree.
  - binwalk v3: the `src/signatures` and `src/extractors` file names and descriptions. `R` means an
    extractor exists, `D` means detection only. Pure crypto and text signatures (keys, hash
    constants, copyright strings) are excluded.
  - Universal Extractor 2: `docs/FORMATS.md`. The game archives it supports through plugins are not
    enumerated there.
  - PRONOM: DROID signature file V125, filtered by name. The DROID XML carries no format-type field,
    so the filter is keyword-based and may miss entries.
  - Wikipedia: List of archive formats; Comparison of file archivers (including its Writing table);
    List of file systems; Comparison of file systems; Disk image; Comparison of disc image software.
    A disk-image row is kept only when its extension appears in those articles. Network and pseudo
    filesystems are excluded unless we have a descriptor for them.
  - Wikipedia (de): Liste von Datenkompressionsprogrammen, revision 268525499, read through the
    MediaWiki raw-text endpoint. The program table, the executable-packer lists and the
    unpacker list are all included. A program's listed formats each become a source row in
    `sources/wikipedia_de.tsv`. Front-ends that write no format of their own are recorded as
    `NOT-A-FORMAT` in `sources/wikipedia_de_programs.tsv`. Names that match no known format are
    recorded but not catalogued. The column records only that a format is listed: the article
    does not say which program reads or writes which format.
- **Merging.** [`sources/merge-aliases.txt`](sources/merge-aliases.txt) maps every source row to a
  catalogue row: LHA = LZH, compress = .Z = LZW, tar.gz/tgz = the tar compound row, all FAT variants
  = FAT. Rows mapped to `-` were dropped on purpose.
- **Caveats.**
  - The `aliases_extensions` column is a convenience. Some extension lists were filled in from
    general knowledge during collection, so they are not evidence.
  - The reference-tool R/W letters come only from where a source states them.
  - The `notes` on partial rows come from a static reading of our readers, not from real-world
    samples.
- **Gap rules**, applied in order:
  1. No mapped id → `MISSING`.
  2. Mapped, no source lists it → `OURS-ONLY`.
  3. No mapped id can create, and a source writes it or `native_writer` names a tool →
     `READ-ONLY-BUT-SOURCES-WRITE`.
  4. A reader limit is recorded in `notes` → `PARTIAL`.
  5. Otherwise → `OK`.
- **Keeping it current.**
  - Run `CatalogueConsistencyTests` with `CWB_WRITE_DOCS=1` to refresh `our-registry.csv` and the
    `ours_*` capability letters.
  - Mapping a new descriptor to a catalogue row is a hand edit of the `ours` and `gap` cells.
  - A new descriptor that matches no source row belongs in a new `OURS-ONLY` row.
