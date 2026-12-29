# Architecture

This document describes the high-level architecture of CompressionWorkbench: how the projects relate to each other, how format detection works, how to extend the system, and the performance strategies used throughout.

---

## Project Structure

```
CompressionWorkbench.slnx
|
+-- Core
|   +-- Compression.Core                  Primitives and building blocks (Huffman, LZ77, BWT, etc.),
|   |                                     plus the streams, containers and filesystems that more
|   |                                     than one meta-package delivers
|   +-- Compression.Registry              Interfaces and registries (IFormatDescriptor, IBuildingBlock)
|   +-- Compression.Registry.Generator    Roslyn source generator for zero-reflection discovery
|   +-- Compression.Lib                   Umbrella library: format detection, archive ops, SFX builder
|
+-- Analysis
|   +-- Compression.Analysis              Binary analysis engine (signatures, entropy, fingerprinting,
|                                         reverse engineering, external tool integration, visualization)
|   +-- Compression.Benchmarks            Building-block benchmark harness
|
+-- Mounting
|   +-- Compression.Mounting              Mount-neutral session / backend contracts
|   +-- Compression.Mounting.Dokan        Windows Dokany 2 backend
|   +-- Compression.Mounting.Fuse         Linux FUSE3 backend
|
+-- User Interfaces
|   +-- Compression.CLI                   Command-line tool (cwb)
|   +-- Compression.NativeUI              Cross-platform NativeForms shell: archive browser, analysis, maintenance
|   +-- Compression.Shell                 Windows Explorer context menu integration
|
+-- Self-Extracting Archives
|   +-- Compression.Sfx.Cli               Console SFX stub
|   +-- Compression.Sfx.Ui                GUI SFX stub (NativeForms, NativeAOT: Win32/GTK/macOS)
|
+-- NuGet meta-packages (each compiles the formats it owns; every format lives in one of them)
|   +-- Hawkynt.FileFormats.Archives      Compiles the FileFormats/FileFormat.* sources it owns,
|   |                                     and bundles Hawkynt.FileFormats.Audio for the media
|   |                                     containers it projects as pseudo-archives
|   +-- Hawkynt.FileFormats.FileSystems   Compiles the FileSystems/FileSystem.* and disk-image
|   |                                     FileFormats/FileFormat.* sources it owns
|   +-- Hawkynt.FileFormats.Audio         Compiles the Codecs/Codec.* and FileFormats/FileFormat.*
|   |                                     audio sources it owns
|   +-- Hawkynt.Algorithms.Hashing
|   +-- Hawkynt.Algorithms.Checksums
|
+-- Tests
    +-- Compression.Tests                 NUnit test project (all tests in one project)
```


### Dependency Graph

```
Hawkynt.FileFormats.* ---> Compression.Core     (algorithm primitives)
Hawkynt.FileFormats.* ---> Compression.Registry (IFormatDescriptor, IStreamFormatOperations,
                                                 IArchiveFormatOperations, IFilesystemDriverProvider)

Compression.Lib -----> Hawkynt.FileFormats.Archives, .Audio, .FileSystems
Compression.Lib -----> Compression.Core
Compression.Lib -----> Compression.Registry
Compression.Lib <----- Compression.Registry.Generator  (source generator, compile-time only)

Compression.Analysis -> Compression.Lib          (format detection, trial decompression)
Compression.Mounting -> Compression.Registry     (mount-neutral session contracts)
Compression.CLI ------> Compression.Analysis
Compression.NativeUI -> Compression.Analysis, Compression.Mounting, Compression.Mounting.Dokan, Compression.Mounting.Fuse
Compression.Tests ----> Compression.Lib, Compression.Analysis
```

Each format is a self-contained set of sources in its own folder, in its own namespace, compiled into the meta-package assembly that owns it or into `Compression.Core` when more than one package delivers it. A format's sources use only `Compression.Core` (for primitives) and `Compression.Registry` (for interfaces); they never reach for `Compression.Lib` or for another format. `Compression.Lib` references the three meta-packages and `Compression.Core`, which between them carry every format.

The mount-side layering — block devices, filesystem sessions, and the rule that CompressionWorkbench parses every source layer itself — is described separately in [`docs/FILESYSTEM-DRIVER-ARCHITECTURE.md`](docs/FILESYSTEM-DRIVER-ARCHITECTURE.md).

---

## Format Detection Pipeline

Format detection uses a four-stage pipeline, implemented in `Compression.Lib.FormatDetector`:

### Stage 1: Magic Bytes

The first bytes of the file are checked against all registered format signatures. Signatures are hash-indexed by their first bytes for O(n) lookup rather than linear scanning. Each `IFormatDescriptor` provides a `MagicSignatures` list with byte patterns and offsets.

A signature that fixes fewer than 16 bits (`MagicSignature.IsHint`: one byte, or a masked pattern) is only a hint, because one file in 256 meets it by chance. In content-only detection, of a file or of a partition, a hint names the format only when its descriptor implements `IHeaderConfirmation` and finds the format's structure in the header; otherwise the file stays `Unknown`. A hint still settles which claimant of a shared extension gets a file. What confirms a hint:

| Format | Structure behind the byte |
|--------|---------------------------|
| ARC | Method 1 to 11, a NUL-terminated name without control characters, a first entry that fits the file |
| Compact Pro | The directory's CRC-32 when the directory is in the bytes read, otherwise volume 1 and a directory offset below 16 MiB and inside the file |
| GEMDOS | A BIOS Parameter Block with legal values in every field |
| Intel HEX | A complete first record whose checksum holds |
| Macrium pre-X | Block lengths of at most 64 MiB, and a first block that fits the file |
| MPEG-TS | The sync byte at the start of the first three packets |
| ONNX | `ir_version` up to 32, then only `ModelProto` fields with their wire types |
| PKCS#12 | A DER/BER sequence that fits the file and starts with version 3 and the authSafe sequence |
| SBC | A second frame with the same parameters where the first ends |
| TI-TXT | A hexadecimal address line, then hexadecimal byte pairs, another address or `q` |
| TRSDOS | Directory records that are free, or carry a printable name |

### Stage 2: Trial Decompression

If magic bytes are ambiguous or absent, the `TrialDecompressor` (in `Compression.Analysis`) attempts all registered stream decompressors in parallel. Each decompressor runs in a try/catch with a timeout. A successful decompression that produces low-entropy output is a strong signal. Early termination occurs when a high-confidence match is found.

### Stage 3: Extension Fallback

If the above stages are inconclusive, the file extension is matched against all registered format extensions. Both single extensions (`.gz`) and compound extensions (`.tar.gz`, `.tgz`) are checked. Compound extensions are checked first for specificity.

### Stage 4: Deep Probing

Candidate formats from earlier stages are validated by parsing their headers and checking internal structure. For example, a ZIP candidate must have a valid local file header, and a TAR candidate must have a valid POSIX header with correct checksum.

### Disk images: content before extension

`.img`, `.ima`, `.image`, `.bin`, `.raw`, `.dd`, `.dsk`, `.hdd`, `.hda`, `.disk`, `.iso`, `.vfd` and `.flp` name "some disk image" without saying which, so for these the bytes are asked first and an extension claimant only gets the file when the content proves nothing. The same probe runs for files with no extension, or one nobody claims. First hit wins:

| # | Evidence | Result |
|---|----------|--------|
| 1 | A signature of ≥ 0.9 confidence and ≥ 4 bytes inside sector 0 | That format (VHDX, QCOW2, VMDK, XFS, SquashFS, gzip, …) |
| 2 | ISO 9660 / UDF volume descriptors at 32 KiB | `Iso` / `Udf` — ahead of any partition table, so a hybrid ISO whose system area carries an MBR or GPT browses as the ISO |
| 3 | GPT header at LBA 1 whose CRC32 matches (UEFI 2.10 §5.3.2), at 512- or 4096-byte logical blocks | `PartitionedDisk` |
| 4 | Sector 0 ends in 0x55AA: validated MBR table vs. volume boot record (FAT BPB, NTFS/exFAT OEM ID) | Table only → `PartitionedDisk`; boot record only → that filesystem; both → `PartitionedDisk` only if a partition holds a recognisable filesystem |
| 5 | Apple Partition Map | `PartitionedDisk` |
| 6 | A checksummed SGI volume header, Sun label or Amiga Rigid Disk Block, a stand-alone BSD disklabel (both magics, sane geometry), or an Atari AHDI root sector (disk size and every record inside the image, known partition ids) | `PartitionedDisk` |
| 7 | A filesystem superblock signature of ≥ 0.75 confidence, up to the deepest one registered (ZFS at 128 KiB) | That filesystem |

A valid MBR (UEFI 2.10 §5.2.1) has a boot indicator of 0x00 or 0x80 in all four entries, and each used entry starts at LBA ≥ 1 inside the image, is at least one sector long and does not overlap another used entry. A trailing 0x55AA alone does not make a partition table: every FAT, NTFS and exFAT boot sector has one. Bytes that prove nothing stay `Unknown`, so noise named `.img` is no longer handed to the FAT reader. A `.bin` goes to `BinCue` only when it is a CD image: an ISO 9660 volume descriptor at sector 16 (2352-, 2336- or 2048-byte sectors) or the raw sector sync pattern at byte 0. A pure audio track has neither and stays `Unknown`. A `.img` path that does not exist yet, or is empty, still resolves to FAT as the create target, and such a `.bin` path to `BinCue`. The probe reads 40 KiB, and reads further, out to the deepest filesystem signature, only for stage 7. It never scans the image.

`PartitionedDisk` lists each partition as a `PartitionN_Type/` directory holding the filesystem detected inside it (`InnerFsDetector`, which also reads past 4 KiB to find ISO 9660, UDF, JFS, btrfs and ZFS). An LVM2 physical volume lists the logical volumes of its group the same way (`LvmVolumeGroup`, [docs/LVM2-ON-DISK.md](docs/LVM2-ON-DISK.md)). A partition it does not recognise becomes a single `PartitionN_Type.raw` entry. Partitions are read through a `PartitionWindowStream` and never copied out. `OpenEntry` hands back the window itself, or the inner filesystem's entry stream over it. Virtual-disk containers (VHD, VHDX, VMDK, QCOW2, VDI, Bochs) are detected by their own signatures and run the same partition-aware listing over their guest disk.

Tables: GPT at 512- or 4096-byte logical blocks (the block size is the one at which LBA 1 holds a CRC-valid header; a damaged primary falls back to the backup header), MBR with its EBR chain of logical partitions, APM, a BSD disklabel inside a BSD slice or standing alone, Amiga RDB, Sun and SGI labels, and Atari AHDI root sectors with their XGM chain. Writing:

| Operation | How | Refused when |
|-----------|-----|--------------|
| Add/remove `PartitionN_Type/path` | The partition's own filesystem editor runs in place on a `StagedWindowStream`: writes are staged and reach the disk only when every edit in the call succeeded | No recognised filesystem; its editor is only the generic re-create default; the filesystem refuses (full, unsupported case); it would grow past the partition |
| Add a root-level filesystem or `*.raw`/`*.img` image | New GPT/MBR entry after the last partition, 1 MiB-aligned where room allows, inside the usable LBA range; on an APM, `ApmEditor` takes a free run (the last one that fits, 1 MiB-aligned where it fits) and splits it | No free space; table full; not a partition image |
| Remove `PartitionN_Type` | `PartitionEditor.DeletePartition` (GPT, MBR, logical); `ApmEditor.DeletePartition` turns an APM entry into `Apple_Free`, merged with free neighbours; the sectors stay | BSD/RDB/Sun/SGI/AHDI tables |
| `Create` | Partition images on a fresh GPT (`scheme=gpt`, default), MBR or APM (`scheme=apm`, 63-entry map), `sectorSize=512`/`4096` (APM: `512`/`2048`), partitions 1 MiB-aligned | A loose file; more than 128 (GPT) / 4 (MBR) / 30 (APM) images |

Every refusal leaves the image byte-identical. `sgdisk -v`, `sfdisk --verify`, `parted`, `fdisk -b 4096`, `fsck.vfat` and `e2fsck` check the results (`PartitionedDiskExternalTests`); `parted` and `partx` check APM maps (`ApmEditorTests`). Resizing a partition is not an archive operation; the partition editor window does it through `PartitionEditor.ResizePartition` and the registered filesystem resizers.

`FormatDetector.DetectByContent(Stream)` runs the same probe over a seekable stream, such as an entry inside a container, without a file on disk. `FormatDetector.DetectCached(path)` is `Detect` with a cache keyed on path, length and last-write time, for UI state that is re-evaluated on every repaint.

---

## Source Generator

The Roslyn incremental source generator (`Compression.Registry.Generator.FormatDescriptorGenerator`) discovers all implementations of `IFormatDescriptor`, `IBuildingBlock` and `IFilesystemDriverAdapter` at compile time. It scans all referenced assemblies for public, non-abstract classes implementing these interfaces. A descriptor declared below a `FileSystem.*` namespace is registered with `isFilesystem: true`, and a discovered driver adapter is registered through `FormatRegistry.RegisterFilesystemDriver` — both without reflection.

### Generated Output

The generator emits two files:

1. **FormatRegistration.g.cs** -- A partial class with `RegisterFormats()` and `RegisterBuildingBlocks()` methods containing explicit constructor calls for every discovered type:
   ```csharp
   static partial void RegisterFormats() {
     FormatRegistry.Register(new FileFormat.Zip.ZipFormatDescriptor());
     FormatRegistry.Register(new FileFormat.Gzip.GzipFormatDescriptor());
     FormatRegistry.Register(new FileSystem.Ext.ExtFormatDescriptor(), isFilesystem: true);
     // ... one call per discovered descriptor
   }
   static partial void RegisterBuildingBlocks() {
     BuildingBlockRegistry.Register(new Compression.Core.BuildingBlocks.BB_Deflate());
     // ... one call per discovered building block
   }
   ```

2. **FormatDetector.Format.g.cs** -- An enum with one member per discovered format ID, plus special values (`Unknown`, `Sfx`, compound tar formats).

### Why Source Generation

- **Zero reflection at runtime** -- No assembly scanning, no `Activator.CreateInstance`
- **Zero manual registration** -- Adding a new format project and referencing it from `Compression.Lib` is enough
- **Compile-time verification** -- If a descriptor class doesn't compile, the build fails immediately
- **Trimming-safe** -- No reflection means the .NET trimmer can safely remove unused code in single-file publish

---

## How to Add a New Format

1. Create a folder for the format inside the meta-package that will ship it — `Hawkynt.FileFormats.Archives/FileFormats/FileFormat.YourFormat`, `Hawkynt.FileFormats.Audio/FileFormats/FileFormat.YourFormat` or `Hawkynt.FileFormats.Audio/Codecs/Codec.YourCodec`, and `Hawkynt.FileFormats.FileSystems/FileSystems/FileSystem.YourFs` for a filesystem. No format gets a project of its own; the folder is sources only, and the namespace matches its name.

2. Implement `IFormatDescriptor` with metadata (ID, display name, extensions, magic bytes, capabilities):
   ```csharp
   using Compression.Registry;

   namespace FileFormat.YourFormat;

   public sealed class YourFormatDescriptor : IFormatDescriptor {
     public string Id => "YourFormat";
     public string DisplayName => "Your Format";
     public FormatCategory Category => FormatCategory.Archive;
     public FormatCapabilities Capabilities => FormatCapabilities.Read | FormatCapabilities.Write;
     public string DefaultExtension => ".yf";
     public IReadOnlyList<string> Extensions => [".yf", ".yourformat"];
     public IReadOnlyList<string> CompoundExtensions => [];
     public IReadOnlyList<MagicSignature> MagicSignatures => [
       new([0x59, 0x46], 0) // "YF" at offset 0
     ];
     public IReadOnlyList<FormatMethodInfo> Methods => [];
     public string? TarCompressionFormatId => null;
   }
   ```

3. Implement `IStreamFormatOperations` (for compression streams) or `IArchiveFormatOperations` (for multi-file archives).

4. Nothing to wire up. The folder is sources only, picked up by the meta-package's default glob, so there is no `<ProjectReference>` to add and nothing to register in `CompressionWorkbench.slnx`. The package already references `Compression.Core` and `Compression.Registry`, and `Compression.Lib` already references the package.

   The one exception is a format that **more than one meta-package delivers**. Compiling it into two packages would give its types two identities and break anything referencing both, so it goes in `Compression.Core` instead — every package already depends on Core, so this costs no new package dependency and keeps a single copy.

The source generator automatically discovers the new descriptor at the next build. No other changes are needed -- format detection, the CLI, and the UI will all pick up the new format.

---

## How to Add a Building Block

Building blocks are raw algorithm primitives in `Compression.Core` that can be benchmarked independently of any file format.

1. Create a class implementing `IBuildingBlock` in `Compression.Core`:
   ```csharp
   using Compression.Registry;

   namespace Compression.Core.BuildingBlocks;

   public sealed class BB_YourAlgorithm : IBuildingBlock {
     public string Id => "BB_YourAlgorithm";
     public string DisplayName => "Your Algorithm";
     public string Description => "Brief description of what it does";
     public AlgorithmFamily Family => AlgorithmFamily.Dictionary;

     public byte[] Compress(ReadOnlySpan<byte> data) {
       // Compress raw bytes, return compressed output
     }

     public byte[] Decompress(ReadOnlySpan<byte> data) {
       // Decompress raw bytes, return original data
     }
   }
   ```

2. The source generator discovers it automatically. No registration code needed.

The `Compress`/`Decompress` methods operate on raw byte data with no container format or headers. The benchmark tool and `cwb benchmark` command will automatically include the new block.

---

## Analysis Pipeline

The binary analysis engine lives in `Compression.Analysis` and provides several components that can be used independently or composed together.

### BinaryAnalyzer

The top-level orchestrator. Given a file or stream, it runs all analysis stages and produces an `AnalysisResult` containing signatures, fingerprints, entropy data, trial results, and chain reconstruction.

### SignatureScanner

Scans a byte buffer for known format signatures. Uses all magic signatures from `FormatRegistry` (auto-discovered from format descriptors). Returns a list of matches with offsets, format names, and confidence scores.

### AlgorithmFingerprinter

Computes statistical fingerprints (byte frequency distributions, bigram patterns, entropy profiles) and compares them against known algorithm profiles to identify what compression was used, even without valid headers.

### TrialDecompressor

Attempts all registered stream decompressors against the input data in parallel. Each trial runs with a timeout and in a try/catch. Results are ranked by confidence (successful decompression with valid output is high confidence).

### ChainReconstructor

Discovers layered compression chains (e.g., gzip wrapping bzip2 wrapping raw data). Recursively decompresses the output of successful trials until no further decompression succeeds.

### EntropyMap

Computes per-region Shannon entropy at multiple resolutions (64KB, 8KB, 1KB, 256B). Uses CUSUM binary segmentation for change-point detection and KL-divergence plus chi-square tests for boundary validation. Edge sharpening via 1D Canny-style gradient analysis identifies precise transitions between different data types.

### StreamingAnalyzer

Handles arbitrarily large files by reading in 64KB chunks. Computes entropy and byte statistics without materializing the full file. Returns per-chunk entropy profiles for the entire file.

---

## Reverse Engineering

### FormatReverser (Black-Box Tool Probing)

Orchestrates reverse engineering of an unknown tool's output format. Given an executable and argument template:

1. **ProbeGenerator** creates approximately 40 controlled inputs (empty, single byte, patterns, text, random, various sizes)
2. Each probe is run through the tool via `ExternalToolRunner`
3. **OutputCorrelator** cross-correlates all outputs to find common headers/footers, size fields, and payload structure
4. **CompressionIdentifier** analyzes the payload region by trying all building blocks and checking entropy
5. A summary report describes magic bytes, size fields, compression algorithm, filename storage, and determinism

### StaticFormatAnalyzer (Known-Content Analysis)

When archive files with known original content are available (but no tool):

1. Searches each archive for the original content stored verbatim (byte-for-byte match)
2. If not found verbatim, compresses the original with each building block and searches for the compressed form
3. Searches for the original filename in UTF-8 and UTF-16
4. Cross-correlates multiple samples to find common headers, footers, and size fields
5. Produces a structural map of the archive format

---

## Codec Independence

Product code uses only this repository's codecs — never the platform's `System.IO.Compression`
(`DeflateStream`, `GZipStream`, `ZLibStream`, `Brotli*`, `ZipArchive`, `ZipFile`). The platform's
zlib and brotli are native libraries whose output differs between operating systems and runtime
versions; a format that re-encodes data and compares the result (SquashFS in-place defrag, #443)
then behaves differently on Windows and Linux. Our encoders depend only on the input and the
settings, so the same call produces the same bytes everywhere.

| Need | Use |
| --- | --- |
| Raw Deflate (RFC 1951) | `DeflateCompressor` / `DeflateDecompressor`, or `RawDeflateStream` as a `Stream` |
| zlib (RFC 1950) | `FileFormat.Zlib.ZlibStream` (stream or static one-shot helpers) |
| gzip (RFC 1952) | `FileFormat.Gzip.GzipStream` (multi-member, any inner stream) |
| Brotli (RFC 7932) | `FileFormat.Brotli.BrotliStream` |
| ZIP container | `FileFormat.Zip.ZipReader` (`OpenEntryStream` streams stored/Deflate entries) / `ZipWriter` |

Level mapping from the platform's `CompressionLevel`: `NoCompression` → `None`, `Fastest` → `Fast`
(zlib level 1), `Optimal` → `Default` (6), `SmallestSize` → `Best` (9). `Maximum` is the
Zopfli-style optimal parse and buffers the whole input; the other levels stream through a 64 KB
window.

`NoPlatformCompressionTests` enforces the rule twice: it inspects the compiled product assemblies
for type and assembly references into `System.IO.Compression*` (which also catches global usings
and fully qualified names), and it searches the sources of every product project for the
namespace. Tests are exempt — there the platform codecs serve as an independent oracle — and so is
`Vendored/**`. Third-party NuGet packages and the CLI's Costura-injected assembly loader (which only
inflates what Costura embedded at build time) are outside the check.

---

## SIMD Strategy

Performance-critical paths use hardware intrinsics with runtime detection and scalar fallbacks.

### CRC-32

- **SSE4.2**: `Sse42.Crc32` for CRC-32C (Castagnoli) -- hardware instruction, processes 8 bytes per cycle
- **PCLMULQDQ**: Carry-less multiplication for IEEE CRC-32 -- processes 64 bytes at a time using 4-way parallel folding
- **ARM**: `Crc32.ComputeCrc32` / `Crc32.ComputeCrc32C` on ARM64 platforms
- **Scalar fallback**: Slice-by-8 table lookup for platforms without hardware support

### Match Finding

- **Vector256**: Vectorized byte comparison for extending LZ matches beyond the initial hash chain hit. Processes 32 bytes at a time to find the longest match.

### Histogram / Byte Frequency

- **Vector256**: Vectorized byte frequency counting for entropy calculation. Bins bytes in parallel using SIMD gather/scatter patterns.

### RLE Scanning

- **Vector256**: Vectorized run-length detection. Compares consecutive 32-byte lanes to find run boundaries in a single instruction.

All SIMD code paths are guarded by runtime `IsSupported` checks (e.g., `Avx2.IsSupported`, `Sse42.IsSupported`, `Crc32.IsSupported`) so the same binary runs on any x64 or ARM64 machine.

---

## Memory Strategy

### ArrayPool

Hot-path compression and decompression methods rent buffers from `ArrayPool<byte>.Shared` instead of allocating new arrays. This reduces Gen0 GC pressure during bulk operations. Used in:

- DEFLATE compressor/decompressor
- LZ4 block compression
- Snappy compression
- Brotli decompression
- Archive extraction loops (entry buffers)

All `ArrayPool.Rent` calls are paired with `ArrayPool.Return` in `finally` blocks to prevent leaks.

### stackalloc

Small, fixed-size buffers (headers, checksums, lookup tables under 1KB) use `stackalloc` to avoid heap allocation entirely. Examples:

- Format magic byte buffers (typically 4-16 bytes)
- CRC lookup table slices
- Small Huffman code length arrays

`stackalloc` is never used inside loops (CA2014) to prevent stack overflow.
