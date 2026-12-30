#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Btrfs;

/// <summary>
/// References:
/// <list type="bullet">
///   <item><description><c>https://btrfs.readthedocs.io/en/latest/dev/On-disk-format.html</c> — official btrfs on-disk format documentation (superblock, chunk/root/fs trees)</description></item>
///   <item><description><c>https://github.com/torvalds/linux/tree/master/fs/btrfs</c> — mainline kernel implementation</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Btrfs</c> — Wikipedia overview</description></item>
/// </list>
/// </summary>
public sealed class BtrfsFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveWriteConstraints, IArchiveDefragmentable, IFilesystemExtentMap, IFilesystemBlockMover, IWipeEmpty, IFormatOptionsSchema, ILayoutOptimizable {

  /// <inheritdoc />
  public DefragFeature SupportedDefragFeatures => DefragFeature.Packing | DefragFeature.CarveHole | DefragFeature.AscendingOrder;

  // ── IFormatOptionsSchema ────────────────────────────────────────────────

  /// <inheritdoc />
  /// <remarks>
  /// Btrfs write support is currently the WORM-minimal writer (single-leaf fs-tree,
  /// inline EXTENT_DATA). The knobs published here are reserved for future task #134
  /// expansion; only their defaults round-trip through the current writer. Non-default
  /// values are accepted but may be silently ignored — see <see cref="Create"/>.
  /// </remarks>
  /// <summary>
  /// Gets the options schema.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor(
      Key: "NodeSize", DisplayName: "B-tree node size", Kind: FormatOptionKind.Integer, Default: "16384",
      AllowedValues: ["4096", "8192", "16384", "32768", "65536"],
      Description: "B-tree node size in bytes. 16KB is the modern default."),
    new FormatOptionDescriptor(
      Key: "SectorSize", DisplayName: "Sector size", Kind: FormatOptionKind.Integer, Default: "4096",
      AllowedValues: ["4096"],
      Description: "Sector size — Linux mkfs.btrfs only supports 4096 today."),
    new FormatOptionDescriptor(
      Key: "Label", DisplayName: "Volume label", Kind: FormatOptionKind.String, Default: "",
      Description: "Optional volume label."),
    new FormatOptionDescriptor(
      Key: "Features", DisplayName: "Feature flags", Kind: FormatOptionKind.String, Default: "mixed-bg,no-holes",
      Description: "Comma-separated feature list; only the listed defaults are currently supported."),
  ];

  /// <summary>
  /// What the bytes of the image are used for, from the extent tree and the trees of the
  /// subvolumes: runs of files as Used, tree blocks and all else that is allocated as reserved.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image)
    => BtrfsExtentMap.Enumerate(image);



  // ── IFilesystemBlockMover delegation ───────────────────────────────────

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    var mover = new BtrfsBlockMover();
    mover.MoveExtent(image, srcOffset, dstOffset, length, zeroSource);
  }

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length) {
    var mover = new BtrfsBlockMover();
    mover.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length);
  }

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Largest image the in-place pass is offered for. Its guard holds a copy of
  /// the image to compare payloads across the pass.
  /// </summary>
  private const long PlannerImageCap = 256L * 1024 * 1024;

  /// <summary>Every file's bytes, as the guard compares them before and after.</summary>
  private static IReadOnlyList<byte[]> ReadPayloadsForGuard(Stream stream) {
    stream.Position = 0;
    using var reader = new BtrfsReader(stream, leaveOpen: true);
    return reader.Entries.Where(e => !e.IsDirectory).Select(reader.Extract).ToList();
  }

  /// <summary>Plans the new layout and moves the extents into it, repointing as it goes.</summary>
  private void DefragmentWithPlanner(Stream archive, DefragOptions options) {
    archive.Position = 0;
    var mover = new BtrfsBlockMover();
    mover.Init(archive);

    archive.Position = 0;
    var extents = this.EnumerateExtents(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      "scanning", 0, 0, -1, archive.Length, extents, "Analysing layout"));

    // The data chunk is where a file's extents live, and every tree the volume
    // needs sits in front of it. Packing from the volume's own first writable
    // byte would put a file on top of them — btrfs check reads that as a tree
    // block whose bytenr does not match itself.
    var firstData = extents
      .Where(e => e.Kind == DefragBlockKind.Used)
      .Select(e => e.Offset)
      .DefaultIfEmpty(mover.FirstDataByte)
      .Min();

    var moves = Compression.Core.Layout.DefragPlanner.Plan(
      extents, Math.Max(firstData, mover.FirstDataByte), archive.Length, mover.BlockSize,
      options.Profile, options.Mode, holeSize: options.HoleSize, holeAt: options.HoleAt,
      metadataZone: options.MetadataZonePlacement);
    if (moves.Count == 0) {
      options.OnProgress?.Invoke(new DefragProgressEvent(
        "complete", 1, -1, -1, archive.Length, extents, "Already defragmented"));
      return;
    }

    Compression.Core.Layout.DefragPlannerExecutor.Execute(archive, options, mover, moves,
      archive.Length, reinitAfterMove: null);

    // The extent tree accounts for every allocated address, so it has to be
    // told where they went — otherwise the next allocation reads a moved
    // extent's old home as free and writes over live data.
    mover.SettleExtentTree(archive);

    archive.Position = 0;
    var postExtents = this.EnumerateExtents(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      "complete", 1, -1, -1, archive.Length, postExtents, "Defragmentation complete"));
  }

  /// <summary>
  /// Defragments in place: the planner moves data extents, repoints their extent
  /// items and settles the extent tree; the pass is kept only if every file reads
  /// back unchanged. Anything else is refused and the volume left as it was — the
  /// rebuild that used to stand behind every refusal wrote a new volume at another
  /// size with new UUIDs, no label, no subvolumes and without compressed extents.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    archive.Position = 0;
    using (var reader = new BtrfsReader(archive, leaveOpen: true)) {
      if (reader.Damage is { } damage)
        throw new InvalidDataException($"Btrfs: a damaged volume is not defragmented: {damage}.");
      // The mover knows neither second copies nor checksums of data nor trees of several blocks.
      if (!reader.Volume.IsOurs)
        throw new NotSupportedException("Btrfs: only volumes this library wrote can be defragmented in place.");
    }
    DefragSupport.Require(options, this.SupportedDefragFeatures, "Btrfs");
    if (!archive.CanSeek || archive.Length > PlannerImageCap)
      throw new NotSupportedException(
        $"Btrfs: in-place defragmentation checks the result against a snapshot held in memory; volumes over {PlannerImageCap:N0} bytes are refused.");
    DefragContentGuard.RunOrRebuild(archive,
      readContents: ReadPayloadsForGuard,
      inPlace: () => DefragmentWithPlanner(archive, options),
      rebuild: () => throw new NotSupportedException("Btrfs: the volume cannot be laid out in place; it was left unchanged."));
  }


  // WORM-minimal writer constraints: a single leaf node holds ≤64 file
  // tuples (INODE_ITEM + DIR_INDEX + inline EXTENT_DATA). No chunk tree is
  // emitted — the reader's identity LogicalToPhysical fallback maps blocks.
  /// <summary>
  /// Gets the max total archive size.
  /// </summary>
  public long? MaxTotalArchiveSize => null;
  /// <summary>
  /// Gets the accepted inputs description.
  /// </summary>
  public string AcceptedInputsDescription =>
    "Btrfs WORM image: up to 64 flat files with inline extents, single fs-tree leaf node.";
  /// <summary>
  /// Performs the can accept operation.
  /// </summary>
  public bool CanAccept(ArchiveInputInfo input, out string? reason) {
    if (input.IsDirectory) { reason = "Btrfs writer only supports flat file lists (no directories)."; return false; }
    reason = null;
    return true;
  }

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Btrfs";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Btrfs Filesystem Image";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  // Not R/W: the in-place adder assumes this package's own layout and corrupts
  // volumes made by mkfs.btrfs, and removal existed only as a rebuild that drops the
  // label, UUID, owners, modes, times, links and xattrs. See FormatCapabilities.cs.
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries |
    FormatCapabilities.SupportsDirectories;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".btrfs";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".btrfs", ".img"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [new("_BHRfS_M"u8.ToArray(), Offset: 0x10040, Confidence: 0.90)];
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
  /// Btrfs copy-on-write filesystem image. The writer emits a populated
  /// <c>sys_chunk_array</c> inside the superblock and a real chunk tree
  /// with three chunks (<c>SYSTEM</c>, <c>METADATA</c>, <c>DATA</c>) that
  /// map every logical range used by the image to its physical offset,
  /// a dev tree with a <c>DEV_ITEM</c> for the single device, a root
  /// tree, and an FS tree leaf with inode + dir-index + inline
  /// <c>EXTENT_DATA</c> items per file. All metadata blocks carry
  /// CRC-32C (Castagnoli) at the start.
  /// </summary>
  public string Description => "Btrfs copy-on-write filesystem image with real chunk tree + CRC-32C metadata checksums";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new BtrfsReader(stream);
    return r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored",
      e.IsDirectory, false, e.LastModified
    )).ToList();
  }

  /// <summary>Up to this size a file is checked in memory; a larger one is read twice.</summary>
  private const long CheckInMemoryBytes = 16L << 20;

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <remarks>Files that cannot be read are not written; they are reported once all others are.</remarks>
  /// <exception cref="InvalidDataException">The image is damaged.</exception>
  /// <exception cref="NotSupportedException">The image is sound, but a part of it cannot be read.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var r = new BtrfsReader(stream);
    if (files == null) r.CheckOtherTrees();
    var selected = files == null ? r.Entries : r.Entries.Where(e => MatchesFilter(e.Name, files)).ToList();
    Exception? damaged = null, unsupported = null;
    var damagedCount = 0;
    var unsupportedCount = 0;
    foreach (var e in selected) {
      // Folders are created too, so an empty one survives extraction.
      if (e.IsDirectory) {
        CreateEntryDirectory(outputDir, e.Name);
        continue;
      }
      try {
        if (e.Size <= CheckInMemoryBytes) {
          WriteFile(outputDir, e.Name, r.Extract(e));
          continue;
        }
        r.EnsureReadable(e);
      } catch (InvalidDataException ex) {
        damaged ??= ex;
        ++damagedCount;
        continue;
      } catch (NotSupportedException ex) {
        unsupported ??= ex;
        ++unsupportedCount;
        continue;
      }
      using var target = CreateEntryFile(outputDir, e.Name);
      r.ExtractTo(e, target);
    }

    // Somebody who asked for some files only hears of the rest of the image when it may be
    // the reason that one of them was not found.
    var concernsTree = files == null || selected.Count == 0;
    if (concernsTree && r.Damage is { } damage)
      throw new InvalidDataException($"Btrfs: the image is damaged: {damage}. {Count(damagedCount)} not written.", damaged);
    if (damaged is not null)
      throw new InvalidDataException($"{damaged.Message} {Count(damagedCount)} not written.", damaged);
    if (concernsTree && r.Unsupported is { } part)
      throw new NotSupportedException($"Btrfs: {part}. {Count(unsupportedCount)} not written.", unsupported);
    if (unsupported is not null)
      throw new NotSupportedException($"{unsupported.Message} {Count(unsupportedCount)} not written.", unsupported);

    static string Count(int count) => count == 1 ? "1 listed file was" : $"{count} listed files were";
  }

  /// <summary>
  /// Opens a single filesystem entry as a bounded read-only stream. The
  /// reader produces the decoded file bytes by walking the entry's extent
  /// or block chain; the matched bytes are wrapped in a
  /// <see cref="Compression.Registry.Streaming.BoundedEntryStream"/> sized
  /// to the entry's logical length so cluster/extent slack past the entry's
  /// end is physically unreachable through this view.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    if (archive.CanSeek) archive.Position = 0;
    var r = new BtrfsReader(archive);
    foreach (var e in r.Entries) {
      if (e.IsDirectory) continue;
      if (!string.Equals(e.Name, entryName, StringComparison.OrdinalIgnoreCase)) continue;
      var bytes = r.Extract(e);
      return new Compression.Registry.Streaming.BoundedEntryStream(
        new MemoryStream(bytes, writable: false), bytes.Length, leaveOpen: false);
    }
    return new Compression.Registry.Streaming.BoundedEntryStream(
      new MemoryStream(System.Array.Empty<byte>(), writable: false), 0, leaveOpen: false);
  }

  /// <summary>Native in-memory single-entry extraction routed through the bounded <see cref="OpenEntry"/>.</summary>
  public byte[] ExtractEntryToMemory(Stream archive, string entryName, string? password) {
    using var s = this.OpenEntry(archive, entryName, password);
    using var memoryStream = new MemoryStream();
    s.CopyTo(memoryStream);
    return memoryStream.ToArray();
  }

  /// <summary>
  /// Performs the create operation.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    var w = new BtrfsWriter();

    // A seekable target goes through the streaming writer, which places each
    // file's bytes by seek in a second pass. WriteTo has to hold every payload in
    // the image buffer, so a volume whose contents exceed the array limit cannot
    // be built that way -- and the contents, not the volume, are what blow it.
    if (output.CanSeek) {
      foreach (var i in inputs) {
        if (i.IsDirectory) continue;
        var info = i;
        var size = info.InMemoryContent?.LongLength
                   ?? (File.Exists(info.FullPath) ? new FileInfo(info.FullPath).Length : 0);
        w.AddStreamingFile(info.ArchiveName, size, () => info.InMemoryContent is { } bytes
          ? new MemoryStream(bytes, writable: false)
          : File.OpenRead(info.FullPath));
      }
      w.BuildToStreaming(output);
      return;
    }

    foreach (var i in inputs) {
      if (i.IsDirectory) continue;
      w.AddFile(i.ArchiveName, i.ReadContent());
    }
    w.WriteTo(output);
  }

  /// <summary>
  /// Two-pass streaming creation. Pass 1 plans the chunk/extent/inode layout
  /// from each input's pre-known size; pass 2 emits all metadata (with CRC-32C)
  /// plus inline file data, then streams each regular (non-inline) file's bytes
  /// into its DATA-chunk extent via 64 KB chunks — file bytes never travel
  /// through a writer-held <c>byte[]</c>. Btrfs data extents carry no checksum
  /// (the inode is NODATASUM and the CSUM_TREE is empty), so post-filling the
  /// extent bytes after the metadata CRCs are stamped is sound and the output is
  /// byte-identical to <see cref="Create"/> for the same inputs. Files smaller
  /// than one sector are stored inline in the FS-tree leaf, so their (bounded)
  /// bytes are read up front and treated like a classic <c>AddFile</c>.
  /// Non-seekable targets fall back to the buffering base implementation.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<Compression.Registry.Streaming.StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new BtrfsWriter();
    if (!output.CanSeek) {
      // Non-seekable target: cannot do the seek-back second pass, so buffer
      // each entry into the writer's byte[] path and emit in one shot.
      foreach (var input in inputs) {
        if (input.IsDirectory) continue;
        using var src = input.OpenStream();
        using var ms = new MemoryStream();
        src.CopyTo(ms);
        w.AddFile(input.Name, ms.ToArray());
      }
      w.WriteTo(output);
      return;
    }
    foreach (var input in inputs) {
      if (input.IsDirectory) continue;
      w.AddStreamingFile(input.Name, input.Size, input.OpenStream);
    }
    w.BuildToStreaming(output);
  }

  /// <summary>
  /// Zeros what the extent tree does not list as allocated. Tips of files are left alone: where
  /// a volume has checksums, they cover whole sectors.
  /// </summary>
  /// <exception cref="NotSupportedException">The volume is damaged or cannot be mapped whole; nothing was changed.</exception>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true) {
    ArgumentNullException.ThrowIfNull(image);
    image.Position = 0;
    var mapped = BtrfsExtentMap.Read(image, out var obstacle);
    if (obstacle != null)
      throw new NotSupportedException($"Btrfs: it is not certain which space is unused, so none was wiped: {obstacle.TrimEnd('.')}.");
    image.Position = 0;
    return UnusedSpaceWiper.Wipe(image, mapped, image.Length, wipeClusterTips: false, fileSizeLookup: null);
  }
}
