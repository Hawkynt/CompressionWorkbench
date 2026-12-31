#pragma warning disable CS1591
using Compression.Registry;
using Compression.Registry.Streaming;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Udf;

/// <summary>
/// R/W descriptor for UDF 2.01 (Universal Disk Format) volume images per
/// ECMA-167 and the OSTA UDF profile.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://ecma-international.org/publications-and-standards/standards/ecma-167/</c> — ECMA-167 — the base volume/file structure standard</description></item>
///   <item><description>OSTA "Universal Disk Format Specification, revision 2.01" (osta.org) — the UDF profile of ECMA-167</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Universal_Disk_Format</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
public sealed class UdfFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveWriteConstraints, IArchiveModifiable, IArchiveDefragmentable, IFilesystemExtentMap, IFilesystemBlockMover, IWipeEmpty, IFormatOptionsSchema, ILayoutOptimizable {

  // ── IFormatOptionsSchema ────────────────────────────────────────────────

  /// <summary>
  /// Tunable knobs for UDF 2.01 creation. The natural per-volume knob is the
  /// PVD Volume Identifier (ECMA-167 §7.2.5) — Linux's udf driver surfaces
  /// this string as the volume label. Image geometry is auto-sized to fit
  /// the file content.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor(
      Key: "VolumeLabel",
      DisplayName: "Volume identifier",
      Kind: FormatOptionKind.String,
      Default: "UDF Volume",
      Description: "ECMA-167 PVD Volume Identifier (dstring, max 31 ASCII chars). " +
        "Shown by file managers and the udf driver as the volume label."),
  ];

  /// <summary>
  /// Every used range of the volume, as <see cref="UdfExtentMap"/> describes it: structures as
  /// MetadataReserved, folders and file data as Used.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    RefuseRemapped(image);
    return UdfExtentMap.Enumerate(image);
  }

  /// <summary>
  /// The extent map, the block mover, the in-place editors and the rebuilds all address plain
  /// Type 1 partitions. A volume that maps blocks through a VAT, a sparing table or a metadata
  /// file is read but never changed: a wrong map would wipe or move live data.
  /// </summary>
  private static void RefuseRemapped(Stream image) {
    if (UdfReader.UsesRemapping(image))
      throw new NotSupportedException(
        "UDF volumes with virtual (VAT), sparable or metadata partitions are read-only: editing them is not supported.");
  }

  /// <summary>
  /// The editors, the block mover and the rebuild know only what <see cref="UdfWriter"/> writes:
  /// 2048-byte blocks, no space set, no links, attributes or streams.
  /// </summary>
  private static void RequireOwnLayout(Stream image, bool geometryOnly = false) {
    RefuseRemapped(image);
    if (UdfReader.FindEditObstacle(image, geometryOnly) is { } obstacle)
      throw new NotSupportedException($"UDF: the volume was left unchanged: {obstacle}.");
  }

  /// <summary>
  /// Zeros every block the volume counts as free, and the rest of each file's last block unless
  /// <paramref name="wipeClusterTips"/> is false. What is free comes from the space bitmap or
  /// table; a volume without one is only wiped when this library wrote it. A volume that is
  /// damaged, was not unmounted cleanly or also holds an ISO 9660 file system is refused.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true) {
    ArgumentNullException.ThrowIfNull(image);
    RefuseRemapped(image);
    IEnumerable<DefragBlockInfo> used;
    using (var reader = new UdfReader(image, leaveOpen: true)) {
      if (reader.WipeObstacle is { } obstacle)
        throw new NotSupportedException($"UDF: the volume was left unchanged: {obstacle}.");
      used = reader.Layout();
      if (!wipeClusterTips) {
        long block = reader.LogicalBlockSize;
        used = used.Select(e => e with { Length = (e.Offset + e.Length + block - 1) / block * block - e.Offset });
      }
    }
    return UnusedSpaceWiper.Wipe(image, used, image.Length, wipeClusterTips);
  }

  /// <summary>
  /// Rebuilds a volume of this library as small as its files allow. Any other is passed on as it
  /// is, because the writer knows neither links nor free space nor attributes.
  /// </summary>
  public void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    try {
      RequireOwnLayout(input);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      input.Position = 0;
      output.Position = 0;
      output.SetLength(0);
      input.CopyTo(output);
      return;
    }
    ((IArchiveShrinkable)this).ShrinkDefault(input, output);
  }

  // ── IFilesystemBlockMover delegation ───────────────────────────────────

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    RequireOwnLayout(image, geometryOnly: true);
    new UdfBlockMover().MoveExtent(image, srcOffset, dstOffset, length, zeroSource);
  }

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length) {
    RequireOwnLayout(image, geometryOnly: true);
    new UdfBlockMover().UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length);
  }

  // WORM write constraints — UDF has no inherent ceiling; minimum viable image ~1 MB.
  /// <summary>
  /// Gets the max total archive size.
  /// </summary>
  public long? MaxTotalArchiveSize => null;
  /// <summary>
  /// Gets the min total archive size.
  /// </summary>
  public long? MinTotalArchiveSize => 1 * 1024 * 1024;
  /// <summary>
  /// Gets the accepted inputs description.
  /// </summary>
  public string AcceptedInputsDescription => "UDF 2.01 disc image; any files, flat directory.";
  /// <summary>
  /// Accepts any file the writer can address. Short allocation descriptors cap
  /// an extent below 2^30 bytes (OSTA UDF §2.3.10.1) and only so many of them
  /// fit in one File Entry, so a file past that ceiling is declined here rather
  /// than written as a volume nothing can read.
  /// </summary>
  public bool CanAccept(ArchiveInputInfo input, out string? reason) {
    reason = null;
    if (input is null || input.IsDirectory)
      return true;

    long size;
    if (input.InMemoryContent is { } content)
      size = content.LongLength;
    else if (File.Exists(input.FullPath))
      size = new FileInfo(input.FullPath).Length;
    else
      return true;

    if (size <= UdfWriter.MaxFileBytes)
      return true;

    reason = $"UDF addresses at most {UdfWriter.MaxFileBytes:N0} bytes per file without " +
      "allocation descriptor continuation, which this writer does not record.";
    return false;
  }

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Udf";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "UDF";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries |
    FormatCapabilities.SupportsDirectories;

  /// <summary>
  /// Adds (or replaces) files at the root of an existing UDF image. Uses
  /// <see cref="UdfModifier"/> for true random-access I/O — only the
  /// Partition Descriptor sector, the root directory's File Entry sector,
  /// the FID extent, and the new file's FE + data sectors are touched.
  /// The 32 KiB system area, VRS, AVDP, LVD, and FSD are left untouched.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    RequireOwnLayout(archive);
    foreach (var (name, data) in FilesOnly(inputs))
      UdfModifier.AddFile(archive, name, data);
  }

  /// <summary>
  /// Removes the named entries from an existing UDF image. Uses
  /// <see cref="UdfModifier"/> for O(touched bytes) random-access I/O — the
  /// FID's deleted flag (ECMA-167 §14.4.3 bit 2) is set, its identifier
  /// bytes are zeroed, the tag is re-CRC'd, and the file's FE and data
  /// extents are zero-wiped.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) {
    RequireOwnLayout(archive);
    foreach (var name in entryNames)
      UdfModifier.RemoveFile(archive, name, wipeData: true);
  }

  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".udf";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".udf"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    // The volume recognition sequence starts at 32 KB, one 2048-byte descriptor
    // per sector: BEA01, then NSR02/NSR03, then TEA01. Registering NSR at the
    // first sector only meant a standard sequence matched nothing at all and
    // the image fell through to a boot-sector heuristic.
    new("BEA01"u8.ToArray(), Offset: 0x8001, Confidence: 0.90),
    new("NSR02"u8.ToArray(), Offset: 0x8801, Confidence: 0.90),
    new("NSR03"u8.ToArray(), Offset: 0x8801, Confidence: 0.90),
    new("NSR02"u8.ToArray(), Offset: 0x8001, Confidence: 0.90),
    new("NSR03"u8.ToArray(), Offset: 0x8001, Confidence: 0.90),
  ];
  /// <summary>
  /// Gets the methods.
  /// </summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];
  /// <summary>
  /// Gets the tar compression format id.
  /// </summary>
  public string? TarCompressionFormatId => null;
  /// <summary>
  /// Gets the family.
  /// </summary>
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  /// <summary>
  /// Gets the description.
  /// </summary>
  public string Description => "Universal Disk Format";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new UdfReader(stream);
    return r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored", e.IsDirectory, false, e.LastModified
    )).ToList();
  }

  /// <summary>
  /// Writes every file and folder that can be read whole, then names what is damaged or not
  /// supported. A link is written as a file that holds its target.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var r = new UdfReader(stream, leaveOpen: true);
    var selected = files == null ? r.Entries : r.Entries.Where(e => MatchesFilter(e.Name, files)).ToList();
    Exception? damaged = null, unsupported = null;
    var damagedCount = 0;
    var unsupportedCount = 0;
    foreach (var e in selected) {
      if (e.IsDirectory) {
        CreateEntryDirectory(outputDir, e.Name);
        continue;
      }
      try {
        UdfReader.EnsureReadable(e);
      } catch (InvalidDataException ex) {
        damaged ??= ex;
        ++damagedCount;
        continue;
      } catch (NotSupportedException ex) {
        unsupported ??= ex;
        ++unsupportedCount;
        continue;
      }
      using var output = CreateEntryFile(outputDir, e.Name);
      r.ExtractTo(e, output);
    }

    // Somebody who asked for some files only hears of the rest of the image when it may be
    // the reason that one of them was not found.
    var concernsTree = files == null || selected.Count == 0;
    if (concernsTree)
      r.Verify();
    if (concernsTree && r.Damage is { } damage)
      throw new InvalidDataException($"UDF: the image is damaged: {damage}. {Count(damagedCount)} not written.", damaged);
    if (damaged is not null)
      throw new InvalidDataException($"{damaged.Message.TrimEnd('.')}. {Count(damagedCount)} not written.", damaged);
    if (concernsTree && r.Unsupported is { } part)
      throw new NotSupportedException($"UDF: {part}. {Count(unsupportedCount)} not written.", unsupported);
    if (unsupported is not null)
      throw new NotSupportedException($"{unsupported.Message.TrimEnd('.')}. {Count(unsupportedCount)} not written.", unsupported);

    static string Count(int count) => count == 1 ? "1 listed file was" : $"{count} listed files were";
  }

  /// <summary>
  /// Opens a single UDF file entry as a bounded read-only <see cref="Stream"/>.
  /// UDF stores file data in extents pointed to by File Entries — the reader's
  /// extract follows those allocation descriptors and returns the assembled
  /// bytes; they are wrapped in a <see cref="BoundedEntryStream"/> sized to
  /// the entry's logical size.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    if (archive.CanSeek) archive.Position = 0;
    var r = new UdfReader(archive, leaveOpen: true);
    foreach (var e in r.Entries) {
      if (e.IsDirectory) continue;
      if (!string.Equals(e.Name, entryName, StringComparison.OrdinalIgnoreCase)) continue;
      // Spilled to scratch that deletes itself on close, so an entry larger than
      // memory still opens as an ordinary stream.
      var scratch = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite,
        FileShare.None, 81920, FileOptions.DeleteOnClose);
      var written = r.ExtractTo(e, scratch);
      scratch.Position = 0;
      return new BoundedEntryStream(scratch, written, leaveOpen: false);
    }
    return new BoundedEntryStream(new MemoryStream(System.Array.Empty<byte>(), writable: false),
      0, leaveOpen: false);
  }

  /// <summary>Native in-memory single-entry extraction.</summary>
  public byte[] ExtractEntryToMemory(Stream archive, string entryName, string? password) {
    using var s = this.OpenEntry(archive, entryName, password);
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return ms.ToArray();
  }

  /// <summary>
  /// Performs the create operation.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    var w = new UdfWriter {
      VolumeIdentifier = options?.GetOption("VolumeLabel", "UDF Volume") ?? "UDF Volume",
    };
    foreach (var i in inputs) {
      if (i.IsDirectory) continue;
      w.AddFile(i.ArchiveName, i.ReadContent());
    }
    w.WriteTo(output);
  }

  /// <summary>
  /// Streaming creation. UDF descriptor CRCs (FID / File Entry / VDS tags) cover
  /// only the 16-byte tag bodies, NEVER file data, and the writer emits sectors
  /// strictly forward in LBN order — so each file's body can be streamed from
  /// <see cref="StreamingArchiveInput.OpenStream"/> in 64 KiB chunks straight
  /// into the sequential output when its data block is reached. No buffering of
  /// the body is required and the output is byte-identical to <see cref="Create"/>.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new UdfWriter {
      VolumeIdentifier = options?.GetOption("VolumeLabel", "UDF Volume") ?? "UDF Volume",
    };
    foreach (var input in inputs) {
      if (input.IsDirectory) continue;
      w.AddStreamingFile(input.Name, input.Size, input.OpenStream);
    }
    w.WriteTo(output);
  }

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Largest volume the in-place pass is offered for. Its guard holds a copy
  /// of the image to compare payloads across the pass, so a volume past this
  /// takes the streaming path instead.
  /// </summary>
  private const long MaxBufferedImageBytes = 256L * 1024 * 1024;

  /// <summary>Every file's bytes, as the guard compares them before and after.</summary>
  private static IReadOnlyList<byte[]> ReadEntriesForGuard(Stream stream) {
    stream.Position = 0;
    using var reader = new UdfReader(stream, leaveOpen: true);
    var contents = new List<byte[]>();
    foreach (var entry in reader.Entries) {
      if (entry.IsDirectory) continue;
      using var buffer = new MemoryStream();
      reader.ExtractTo(entry, buffer);
      contents.Add(buffer.ToArray());
    }

    return contents;
  }

  /// <summary>Plans the new layout and moves the runs into it, repointing as it goes.</summary>
  private static void DefragmentWithPlanner(Stream archive, DefragOptions options) {
    archive.Position = 0;
    var mover = new UdfBlockMover();
    mover.Init(archive);

    archive.Position = 0;
    var extents = UdfExtentMap.Enumerate(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      "scanning", 0, 0, -1, archive.Length, extents, "Analysing layout"));

    var moves = Compression.Core.Layout.DefragPlanner.Plan(
      extents, mover.FirstDataByte, archive.Length, mover.BlockSize,
      options.Profile, options.Mode, holeSize: options.HoleSize, holeAt: options.HoleAt,
      metadataZone: options.MetadataZonePlacement);
    if (moves.Count == 0) {
      options.OnProgress?.Invoke(new DefragProgressEvent(
        "complete", 1, -1, -1, archive.Length, extents, "Already defragmented"));
      return;
    }

    Compression.Core.Layout.DefragPlannerExecutor.Execute(archive, options, mover, moves,
      archive.Length, reinitAfterMove: null);

    archive.Position = 0;
    var postExtents = UdfExtentMap.Enumerate(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      "complete", 1, -1, -1, archive.Length, postExtents, "Defragmentation complete"));
  }

  /// <summary>
  /// Mode-aware UDF 2.01 defragmentor via read-extract-rebuild dispatch
  /// through <see cref="DefragRebuilder"/>. The writer always emits a fresh
  /// contiguous-from-start image with system area + VRS + AVDP + VDS + FSD
  /// + root FE and a packed file-data region.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    RequireOwnLayout(archive);

    // Moving what is out of place beats writing the volume out again: a file's
    // extents are named by allocation descriptors in its file entry, so a move
    // is the copy plus those eight bytes.
    //
    // The mover reads the descriptor chain — anchor, volume descriptor
    // sequence, partition, file set, directories — once in Init and remembers
    // where each file entry sits. Walking it again per move is what kept this
    // path unused.
    // The guard below snapshots the image to compare payloads across the pass,
    // so it is only offered where a snapshot fits; a volume past the cap takes
    // the streaming path.
    if (archive.CanSeek && archive.Length <= MaxBufferedImageBytes) {
      var planned = false;
      // The in-place pass is kept only if every payload still reads back: it
      // can refuse partway, and a rebuild is the honest answer when it does.
      DefragContentGuard.RunOrRebuild(archive,
        readContents: ReadEntriesForGuard,
        inPlace: () => { DefragmentWithPlanner(archive, options); planned = true; },
        rebuild: () => planned = false);
      if (planned) return;
      archive.Position = 0;
    }
    // Every consolidate mode lands on the same layout here: the writer emits a
    // fresh volume packed from the first data block, and has no way to place
    // files against the tail. Carving a hole is the one request it cannot meet.
    if (options.Mode is DefragMode.CarveHole)
      throw new NotSupportedException(
        "UDF defragmentation cannot carve a hole: the rebuild always start-packs the volume.");

    // Files go through scratch rather than a byte[] image, so a volume larger
    // than an array can hold still defragments.
    var tempPath = Path.GetTempFileName();
    var spill = new List<string>();
    try {
      using (var temp = File.Open(tempPath, FileMode.Open, FileAccess.ReadWrite)) {
        var w = new UdfWriter();
        using (var r = new UdfReader(archive, leaveOpen: true)) {
          foreach (var e in r.Entries) {
            if (e.IsDirectory) continue;
            var path = Path.GetTempFileName();
            spill.Add(path);
            long size;
            using (var scratch = File.Create(path))
              size = r.ExtractTo(e, scratch);
            var captured = path;
            w.AddStreamingFile(e.Name, size, () => File.OpenRead(captured));
          }
        }
        w.WriteTo(temp);

        options.OnProgress?.Invoke(new DefragProgressEvent(
          Phase: "commit", Fraction: 1.0, CurrentReadOffset: archive.Length,
          CurrentWriteOffset: temp.Length, ImageSize: temp.Length, BlockMap: null));

        temp.Position = 0;
        archive.Position = 0;
        temp.CopyTo(archive);
        archive.SetLength(temp.Length);
        archive.Flush();
      }
    } finally {
      File.Delete(tempPath);
      foreach (var path in spill)
        try { File.Delete(path); } catch { /* scratch file already gone */ }
    }
  }
}
