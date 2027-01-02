# Contributing

This guide covers how to build, test, and extend CompressionWorkbench.

For the shape of the thing you are extending, read
[`ARCHITECTURE.md`](ARCHITECTURE.md) — project layout, the format-detection
pipeline, and the source generator. The mount-side contracts, which are
deliberately stricter than the archive API, are in
[`docs/FILESYSTEM-DRIVER-ARCHITECTURE.md`](docs/FILESYSTEM-DRIVER-ARCHITECTURE.md).

---

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`)
- Windows for the Shell extension (`Compression.Shell`); the UI (`Compression.NativeUI`) builds and runs on both Windows and Linux
- Any OS for the CLI, core library, and tests

---

## Build

```bash
build/get-nativeforms.sh   # once (build/get-nativeforms.ps1 on Windows)
dotnet build CompressionWorkbench.slnx
```

`Compression.NativeUI` needs NativeForms at the commit pinned in `build/NativeForms.ref`: the
published packages lag behind it. The script fetches that commit to `../NativeForms`, where
`build/NativeForms.props` finds it (the same checkout CI makes); point `NativeFormsSource` at a
checkout elsewhere. Without one the build falls back to the packages and says so.

The solution uses the `.slnx` XML solution format. `Directory.Build.props` applies shared settings to all projects: `net10.0` target, C# 14, nullable reference types enabled, and warnings-as-errors.

---

## Test


Fixtures run in parallel (`Compression.Tests/TestParallelism.cs`); the tests inside one fixture
run in order. Keep every fixture independent: its own temp directory (`Guid`-named), its own
device-mapper or mount names, no fixed paths shared with another fixture, no process-wide
settings. A fixture that must change process-wide state (the current directory, an environment
variable, a global switch or observer) is marked `[NonParallelizable]` with the reason beside it.
Add `-- NUnit.NumberOfTestWorkers=1` to run the suite sequentially, as the performance step does.

Never hold a whole volume in memory when it can be large (HAMMER starts at 1 GB): a CI runner has
16 GB for all fixtures that run at once. `Compression.Tests/Support/ScratchImage.cs` gives a
writable copy of an image that goes to a scratch file above 64 MB.

### Default tier

The tier that must pass. It excludes every category that needs an external tool
or measures throughput. Exclusions use `TestCategory!=`; `Category!=` matches
nothing and quietly runs the whole suite.

```bash
dotnet test Compression.Tests \
  --filter "TestCategory!=EndToEnd&TestCategory!=OsIntegration&TestCategory!=ExternalInterop&TestCategory!=ExternalFsInterop&TestCategory!=PolyglotInterop&TestCategory!=Performance"
```

### The advisory tiers

Each runs on its own in CI and is allowed to fail, because the tool it needs may
not exist on a given runner. Locally they are opt-in:

| Category | What it needs | What it proves |
|---|---|---|
| `EndToEnd` | 7z, gzip, bzip2, xz, zstd, lz4, tar | Our output is readable by the real archivers, and theirs by us |
| `ExternalInterop` | third-party readers | A foreign reader accepts what we wrote |
| `ExternalFsInterop` | fsck/mount tooling, dmsdos, DOSBox-X, QEMU | A real filesystem driver mounts and checks our images |
| `OsIntegration` | PowerShell, mtools, genisoimage, qemu-img | Native OS tooling agrees with us |
| `PolyglotInterop` | Python, Perl, Ruby, Node | Readers in other languages parse our output |
| `Performance` | nothing external | Throughput and large-input behaviour |

```bash
dotnet test Compression.Tests --filter "Category=EndToEnd"
```

Tests skip cleanly with an actionable message when their tool is absent, rather
than failing. Staging a licensed MS-DOS image for the DBLSPACE / DRVSPACE gates
is described in
[`Compression.Tests/Support/MsDosImageStaging.md`](Compression.Tests/Support/MsDosImageStaging.md).

---

## Branches and pull requests

Changes reach `main` through pull requests, not direct pushes.

1. Branch off current `main`, one branch per feature or issue, named `<kind>/<short-slug>` — `feat/`, `fix/`, `docs/`, `perf/`, `refactor/`, `chore/`.
2. Keep one concern per branch. A branch that fixes two unrelated things is two branches.
3. Build and test until green, then commit and push the branch.
4. Open a pull request. Say what changed and how it was verified; write `Closes #n` so merging closes the issue.
5. Merge the pull request and delete the branch.

```bash
git switch -c fix/deflate-block-boundary main
# ...work, build, test...
git push -u origin fix/deflate-block-boundary
gh pr create --fill
gh pr merge --squash --delete-branch
```

---

## Continuous Integration

The repository uses GitHub Actions for build, test, coverage, and release automation. All workflow files live in `.github/workflows/`.

### Workflows

| Workflow | File | Trigger | Purpose |
|---|---|---|---|
| CI | `ci.yml` | pull request, `workflow_call`, manual | Cross-platform (Ubuntu + Windows) build and test matrix. The default tier must pass; the six external-tool tiers run with `continue-on-error`. Also verifies the meta-packages pack and checks the package READMEs. |
| Release | `release.yml` | manual dispatch only | Runs CI, publishes self-contained single-file CLI (Windows + Linux) and UI (Windows), pushes the `Hawkynt.*` NuGet packages, then tags `v<version>`. |
| Nightly | `nightly.yml` | push to `main`, manual | Publishes a `nightly-YYYY-MM-DD` prerelease and prunes old ones on a Grandfather-Father-Son schedule. |
| Build artifacts | `_build.yml` | `workflow_call` (internal) | Shared block behind Release and Nightly: SFX-stub staging and the multi-RID publish. |
| Coverage | `coverage.yml` | daily cron 03:17 UTC, manual | Instrumented run plus an HTML report. Deliberately not a PR gate — instrumenting the full suite costs hours. |
| Generate | `generate.yml` | push to any branch but `main`, manual | Refreshes `screenshots/main-window.png` from a deterministic demo archive and commits it back to the branch. |
| Branch screenshots | `branch-screenshots.yml` | push to any branch but `main`/`master`, manual | Recaptures `docs/screenshots/*.png` from the UI and commits them back to the branch. |

`.github/workflows/README.md` is the fuller description of the pipeline and its helper scripts.

### Running CI Steps Locally

The same commands the workflows run are reproducible locally. Note the filter
key is `TestCategory`, not `Category` — `Category` silently matches nothing and
gives you a green run over zero exclusions.

```bash
# Build and default-tier test run (mirrors ci.yml)
dotnet restore CompressionWorkbench.slnx
dotnet build CompressionWorkbench.slnx --configuration Release --no-restore
dotnet test Compression.Tests --configuration Release --no-build \
  --filter "TestCategory!=EndToEnd&TestCategory!=OsIntegration&TestCategory!=ExternalInterop&TestCategory!=ExternalFsInterop&TestCategory!=PolyglotInterop&TestCategory!=Performance"

# Coverage (mirrors coverage.yml)
dotnet test Compression.Tests --configuration Release \
  --filter "TestCategory!=EndToEnd&TestCategory!=OsIntegration&TestCategory!=ExternalInterop&TestCategory!=ExternalFsInterop&TestCategory!=PolyglotInterop&TestCategory!=Performance" \
  --collect:"XPlat Code Coverage" --results-directory ./coverage
dotnet tool install -g dotnet-reportgenerator-globaltool
reportgenerator -reports:./coverage/**/coverage.cobertura.xml \
  -targetdir:./coverage/report -reporttypes:HtmlInline_AzurePipelines

# Publish (mirrors _build.yml)
dotnet publish Compression.CLI/Compression.CLI.csproj \
  --configuration Release --self-contained --runtime linux-x64 \
  --output publish/cli -p:DebugType=none -p:GenerateDocumentationFile=false
```

For the external-tool tiers to run locally, install the tools listed under the corresponding CI steps (`p7zip-full gzip bzip2 xz-utils zstd lz4 tar cpio genisoimage mtools qemu-utils` on Linux, `7zip` on Windows).

### Validating Workflow Changes

GitHub Actions workflows cannot be run locally with perfect fidelity, but `actionlint` is the recommended syntax linter:

```bash
# Install via Go, Homebrew, or prebuilt binary from github.com/rhysd/actionlint
actionlint .github/workflows/*.yml
```

---

## Publish

### CLI Tool (single-file, self-contained)

```bash
dotnet publish Compression.CLI -c Release --self-contained -r win-x64 -o publish/cli -p:DebugType=none -p:GenerateDocumentationFile=false
```

Replace `win-x64` with `linux-x64` or `osx-arm64` for other platforms.

### Desktop shell

```bash
dotnet publish Compression.NativeUI -c Release --self-contained -r win-x64 -o publish/ui -p:DebugType=none -p:GenerateDocumentationFile=false
```

---

## Adding a Format

No format has a project of its own. Each one is a folder of sources inside the
meta-package that ships it, compiled straight into that package's assembly:

| Family | Folder |
| --- | --- |
| Archives, compression streams, containers | `Hawkynt.FileFormats.Archives/FileFormats/FileFormat.*` |
| Audio containers | `Hawkynt.FileFormats.Audio/FileFormats/FileFormat.*` |
| Audio codecs | `Hawkynt.FileFormats.Audio/Codecs/Codec.*` |
| Filesystems and disk images | `Hawkynt.FileFormats.FileSystems/FileSystems/FileSystem.*` and `.../FileFormats/FileFormat.*` |

A format that more than one package delivers is the exception: it compiles into
`Compression.Core`, which all of them depend on, so its types keep one identity.

### Step 1: Create the Folder

```bash
mkdir -p Hawkynt.FileFormats.Archives/FileFormats/FileFormat.YourFormat
```

The sources are picked up by the meta-package's default glob and inherit all
settings from `Directory.Build.props` (net10.0, C# 14, nullable,
warnings-as-errors, XML docs). Nothing needs adding to the `.csproj`: the
package already references `Compression.Core` and `Compression.Registry`.

### Step 2: Implement the Descriptor

Create a class implementing `IFormatDescriptor` with your format's metadata:

```csharp
using Compression.Registry;

namespace FileFormat.YourFormat;

/// <summary>Format descriptor for the YourFormat file format.</summary>
public sealed class YourFormatDescriptor : IFormatDescriptor {
  /// <inheritdoc />
  public string Id => "YourFormat";
  /// <inheritdoc />
  public string DisplayName => "Your Format";
  /// <inheritdoc />
  public FormatCategory Category => FormatCategory.Archive; // or Stream, Filesystem, etc.
  /// <inheritdoc />
  public FormatCapabilities Capabilities => FormatCapabilities.Read | FormatCapabilities.Write;
  /// <inheritdoc />
  public string DefaultExtension => ".yf";
  /// <inheritdoc />
  public IReadOnlyList<string> Extensions => [".yf"];
  /// <inheritdoc />
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <inheritdoc />
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new([0x59, 0x46], 0) // Magic bytes "YF" at offset 0
  ];
  /// <inheritdoc />
  public IReadOnlyList<FormatMethodInfo> Methods => [];
  /// <inheritdoc />
  public string? TarCompressionFormatId => null;
}
```

### Step 3: Implement Operations

For **compression streams**, implement `IStreamFormatOperations`:

```csharp
/// <summary>Stream operations for YourFormat.</summary>
public sealed class YourFormatStreamOps : IStreamFormatOperations {
  /// <inheritdoc />
  public void Decompress(Stream input, Stream output) {
    // Read compressed stream, write decompressed data
  }

  /// <inheritdoc />
  public void Compress(Stream input, Stream output) {
    // Read raw data, write compressed stream
  }
}
```

For **archive formats**, implement `IArchiveFormatOperations`:

```csharp
/// <summary>Archive operations for YourFormat.</summary>
public sealed class YourFormatArchiveOps : IArchiveFormatOperations {
  /// <inheritdoc />
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    // Parse archive directory, return entry list
  }

  /// <inheritdoc />
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    // Extract entries to outputDir: paths from FormatHelpers.CreateEntryFile / CreateEntryDirectory,
    // never Path.Combine(outputDir, name), which a name such as ../x or /x leaves.
    // They shorten names the host cannot hold; code that extracts in order to pack again wraps the
    // extraction in FormatHelpers.RequireFullNames(), or the archive would get the shortened names
  }

  /// <inheritdoc />
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    // Write archive from input files
  }
}
```

### Step 4: Wire It Up

Nothing to wire. The sources compile into the meta-package assembly, and
`Compression.Lib` references all three meta-packages, so the format is reachable
as soon as it builds — there is no `ProjectReference` and no
`CompressionWorkbench.slnx` entry to add. A filesystem additionally has to have a
derivable driver path, which
`Compression.Tests/Operations/FilesystemDriverCoverageTests.cs` requires.

The Roslyn source generator discovers the `IFormatDescriptor` implementation automatically at compile time. No manual registration is needed -- the CLI, UI, and format detection pipeline will all pick up the new format.

### Step 5: Add Tests

Add tests in `Compression.Tests`. At minimum, test round-trip (create then extract, verify data matches). If an external reference tool exists, add interop tests with `Assert.Ignore` when the tool is unavailable.

---

## Adding a Building Block

Building blocks are raw algorithm primitives without file format containers. They live in `Compression.Core` and are used for benchmarking.

### Step 1: Implement IBuildingBlock

Create a class in `Compression.Core/BuildingBlocks/`:

```csharp
using Compression.Registry;

namespace Compression.Core.BuildingBlocks;

/// <summary>Building block for the YourAlgorithm compression algorithm.</summary>
public sealed class BB_YourAlgorithm : IBuildingBlock {
  /// <inheritdoc />
  public string Id => "BB_YourAlgorithm";
  /// <inheritdoc />
  public string DisplayName => "Your Algorithm";
  /// <inheritdoc />
  public string Description => "Brief description of what this algorithm does";
  /// <inheritdoc />
  public AlgorithmFamily Family => AlgorithmFamily.Dictionary; // or Entropy, Transform, etc.

  /// <inheritdoc />
  public byte[] Compress(ReadOnlySpan<byte> data) {
    // Compress raw bytes -- no container, no headers
  }

  /// <inheritdoc />
  public byte[] Decompress(ReadOnlySpan<byte> data) {
    // Decompress raw bytes -- must round-trip with Compress
  }
}
```

The `Compress` and `Decompress` methods operate on raw `byte[]` data. Do not add file format headers or containers -- building blocks are algorithm primitives only.

### Step 2: Done

The source generator discovers `IBuildingBlock` implementations automatically. The benchmark tool (`cwb benchmark`) and benchmark tests will include the new block at the next build.

---

## Code Style

- **File-scoped namespaces**: `namespace FileFormat.YourFormat;` (not block-scoped)
- **C# 14**: Use latest language features (primary constructors, collection expressions, etc.)
- **Nullable reference types**: Enabled globally; annotate all public APIs
- **Warnings-as-errors**: The build fails on any warning; do not suppress warnings without justification
- **XML documentation**: Required on all public types and members (enforced by the build in library projects; the test project disables this)
- **Immutable headers**: File format header structures should be immutable record types
- **No emojis**: Do not use emoji characters in code, comments, or documentation files

---

## Format Capability Tiers — Promoting a Format Stepwise

> See [`docs/ARCHIVE-MODEL.md`](docs/ARCHIVE-MODEL.md) for the full capability
> model: the R/O/WORM/R-W tiers, archive vs. pseudo-archive, the five maintenance
> verbs (optimize / shrink / defrag / purge / wipe), the block-map display
> contract, the streaming (OOM-free) create/optimize/extract paths, and the
> **interface ⇒ capability** reference table. The ladder below is the promotion
> workflow; that doc is the contract each tier and verb must satisfy.

A format's `Capabilities` advertise what the descriptor can actually do. Promote in stages, each with its own acceptance gate. **Never advertise a capability you haven't verified at its gate.**

```
[golden sample]  ──►  R/O  ──►  WORM  ──►  R/W
   (optional         (read   (write+      (modify
    bootstrap)       only)   read-back)   in place)
```

### Stage 0 (optional) — Golden sample

Bootstrap a known-good image using a third-party tool (`mkfs.ext4`, `zip`, `bsdtar`, `mformat`, `mkisofs`, `genisoimage`, etc.) and check it into `test-corpus/` (gitignored — users drop their own files), OR generate one programmatically in test setup using a published reference implementation. This is the **independent oracle** — your reader is correct iff it reads this sample correctly.

### Stage 1 — R/O

**What:** parse the on-disk structure, list entries, extract per-entry bytes.

**Capabilities:** `CanList | CanExtract | CanTest`

**Acceptance gate:**
- `Reader_ReadsGoldenSample` — list+extract matches expected entries.
- `OpenEntry_ReturnsBoundedStream` — bounded by `entry.Size`, never leaks slack / adjacent entries / padding (the streaming pipeline's invariant; see `EntryIsolationFuzzTests`).
- `Reader_RejectsCorruptedImage` — bit-flips in magic/CRC fields surface as a clean exception, not a hang or silent misread.

### Stage 2 — WORM (Write Once Read Many)

**What:** create new images that round-trip through the reader. Once written, the image is not modified again.

**Capabilities:** `CanList | CanExtract | CanTest | CanCreate`

**Acceptance gates:**
1. **Round-trip via own reader:** `writer.Build(files) → bytes; reader.Read(bytes) → files` recovers names + sizes + bytes. Necessary but NOT sufficient — see §3.
2. **Spec compliance** (one of, in preference order):
   - **External-tool gate** — `[Category("ExternalConformance")]` test that runs a third-party validator (`fsck.X`, `xfs_repair -n`, `unzip -t`, etc.) against the writer's output. Use `Assert.Ignore` when the tool isn't installed so the test skips cleanly. The test guards CI on hosts where the tool IS installed.
   - **Spec field-offset audit** — manually cross-check every written field's offset against the published on-disk format spec. Note the spec section / URL in code comments at the writer entry point.
   - **Cross-implementation parity** — compare the writer's output byte-by-byte against a reference implementation's output for the same inputs.

3. **Two-pass streaming invariant** (where applicable for cluster/block/extent formats — see `FatWriter.BuildToStreaming`): cluster/extent tails past `entry.Size` stay sparse-zero. Source data never leaks past the declared size into adjacent allocations.

### Stage 3 — Modifier (Add / Delete / Overwrite) → Full R/W

**What:** in-place modification of existing images without rebuilding from scratch.

**Capabilities:** `CanList | CanExtract | CanTest | CanCreate | CanModify`

**Acceptance gates:**
1. **Round-trip via own reader** for every modify operation:
   - `Add(image, "new.txt", bytes)` — new entry readable; pre-existing entries unchanged.
   - `Remove(image, "old.txt")` — entry gone; pre-existing entries unchanged.
   - `Overwrite(image, "existing.txt", newBytes)` — content replaced; metadata (mtime/attrs unless explicitly changed) preserved.
2. **Re-verification via external tool** for each operation when the external-tool gate from Stage 2 exists. Modifying an image with a buggy writer can silently corrupt regions the writer never wrote — only the third-party tool catches this.
3. **Secure-delete invariant** (where security-relevant): a removed entry's content bytes are zeroed in the image (no recovery from raw bytes), not merely unlinked from the directory tree. See `FatRemover` for the canonical implementation.

### The mutual-compensation trap

Self round-trip passes when the reader and writer are **mutually wrong at the same offsets** (the "XFS-style" bug). Examples from this project's history:

- **XFS** writer used wrong superblock field offsets; reader used the same wrong offsets; self round-trip passed; `xfs_repair` rejected the image.
- **exFAT** multi-file defrag preserved bytes through our reader; external `fsck.exfat` flagged FAT chain corruption.
- **Btrfs** `csum_type = 97` — our reader accepted; `btrfs check` rejected.

The reader is NOT an independent oracle when it's the same codebase that wrote the bytes. Stage 2 acceptance gate #2 (external tool / spec audit / cross-impl parity) is the only protection.

### Promotion rule

Update `Capabilities` ONLY after the corresponding gate is implemented and green in CI. A writer with `CanCreate` set but no Stage 2 gate is more harmful than a missing writer — it misleads users into thinking they produced a mountable / tool-readable image. When the gate cannot be satisfied (proprietary format, no public spec, no tool), keep the previous tier and document the deferral in the descriptor's `Description`.

---

## Compression-Method `+` Postfix Convention

When a format publishes multiple compression methods, the convention for
indicating "slower but better" variants is a trailing `+`:

| Method id       | Meaning                                                    |
| --------------- | ---------------------------------------------------------- |
| `deflate`       | Default-fast variant                                        |
| `deflate+`      | ~10× effort (lazy matching, deeper search)                  |
| `deflate++`     | ~100× effort (Zopfli-style iteration, full optimisation)    |

Writers parse the method name with `MethodNameParser.Parse(...)` to recover
`(BaseMethod, PlusLevel)` and pick the effort tier. Round-trip tests must
verify that "+" output is byte-equal-readable AND strictly smaller than the
non-"+" baseline for compressible inputs.

Apply to any format that can spend extra CPU for better ratio: deflate,
LZ77 variants (DS LZ77, JM-LZH), Brotli, LZMA, etc.

---

## Testing Requirements

- All new code needs tests. At minimum, test the round-trip: compress then decompress (or create then extract) and verify the data matches.
- External interop tests should use `Assert.Ignore` (NUnit) when the required external tool is not available, so the test is skipped rather than failing.
- Test data should be deterministic (fixed seeds for random data, fixed strings for text).
- Do not commit large binary test files to the repository. Generate test data programmatically in setup methods.
