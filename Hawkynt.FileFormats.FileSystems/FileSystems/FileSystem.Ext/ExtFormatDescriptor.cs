#pragma warning disable CS1591
using Compression.Core.Layout;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Ext;

/// <summary>
/// References:
/// <list type="bullet">
///   <item><description><c>https://docs.kernel.org/filesystems/ext4/index.html</c> — the kernel's ext4 on-disk layout documentation (superblock, group descriptors, inodes, extents; ext2/3 are subsets)</description></item>
///   <item><description><c>https://e2fsprogs.sourceforge.net/ext2intro.html</c> — Card/Ts'o/Tweedie, "Design and Implementation of the Second Extended Filesystem"</description></item>
///   <item><description><c>https://github.com/tytso/e2fsprogs</c> — e2fsprogs, the canonical userspace implementation</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Ext4</c> — Wikipedia overview</description></item>
/// </list>
/// </summary>
public sealed class ExtFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveDefragmentable, IFilesystemExtentMap, IFilesystemBlockMover, IWipeEmpty, IFormatOptionsSchema, ILayoutOptimizable {

  /// <inheritdoc />
  public DefragFeature SupportedDefragFeatures => DefragFeature.Packing | DefragFeature.CarveHole | DefragFeature.AscendingOrder | DefragFeature.MetadataZone;

  /// <summary>
  /// Zeros all unused space in the ext2/3/4 image: free blocks, block-tip slack
  /// (the bytes between a file's real size and the end of its last allocated
  /// block), and any gaps outside the metadata regions. Driven by the generic
  /// <see cref="UnusedSpaceWiper"/> over the ext extent map, with an
  /// inode-size-based file-size lookup for block-tip precision.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true) {
    ArgumentNullException.ThrowIfNull(image);
    image.Position = 0;
    var imageSize = image.Length;

    Func<string, long>? fileSizeLookup = null;
    if (wipeClusterTips) {
      try {
        image.Position = 0;
        var reader = new ExtReader(image);
        var sizeMap = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in reader.Entries)
          if (!entry.IsDirectory)
            sizeMap[entry.Name] = entry.Size;
        fileSizeLookup = name => sizeMap.TryGetValue(name, out var s) ? s : -1;
      } catch {
        fileSizeLookup = null;
      }
    }

    image.Position = 0;
    var extents = ExtExtentMap.Enumerate(image);
    return UnusedSpaceWiper.Wipe(image, extents, imageSize, wipeClusterTips, fileSizeLookup);
  }

  // ── IFormatOptionsSchema ────────────────────────────────────────────────

  /// <summary>
  /// Tunables surfaced by the Convert Archive dialog / CLI for ext creation —
  /// revision (ext2/3/4), block size, optional journal toggle (gated on the
  /// revision selector via DependsOn), volume label, and inode size. The
  /// Journal knob is hidden in the UI for ext2 (which has no journal); for
  /// ext3/ext4 it defaults to enabled to match mkfs.ext{3,4} convention.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor(
      Key: "Version", DisplayName: "Filesystem Version", Kind: FormatOptionKind.Enum, Default: "ext4",
      AllowedValues: ["ext2", "ext3", "ext4"],
      Description: "ext filesystem revision. ext3 adds journaling; ext4 adds extents + large file support."),
    new FormatOptionDescriptor(
      Key: "BlockSize", DisplayName: "Block Size (bytes)", Kind: FormatOptionKind.Integer, Default: "4096",
      AllowedValues: ["1024", "2048", "4096"],
      IsAllocationGeometry: true),
    new FormatOptionDescriptor(
      Key: "Journal", DisplayName: "Enable Journal", Kind: FormatOptionKind.Boolean, Default: "true",
      DependsOn: "Version=ext3|ext4",
      Description: "Enable the journal (always on for ext3/ext4; ext2 has none)."),
    new FormatOptionDescriptor(
      Key: "VolumeLabel", DisplayName: "Volume Label", Kind: FormatOptionKind.String, Default: ""),
    new FormatOptionDescriptor(
      Key: "InodeSize", DisplayName: "Inode Size (bytes)", Kind: FormatOptionKind.Integer, Default: "256",
      AllowedValues: ["128", "256"],
      IsAllocationGeometry: true),
  ];

  /// <summary>
  /// Walks the superblock + BGD table + inode tree and yields the actual
  /// on-disk byte layout — every metadata region (SB, BGDT, block + inode
  /// bitmaps, inode tables) plus one extent per contiguous block run per
  /// file (coalesced for direct/indirect pointers; native ext4 extent runs
  /// surface as-is). Used by the defragment window's block-map preview.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image)
    => ExtExtentMap.Enumerate(image);

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Ext";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "ext2/3/4";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest |
    FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;

  // ── IFilesystemBlockMover delegation ───────────────────────────────────

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    var mover = new ExtBlockMover();
    image.Position = 0;
    using var ms = new MemoryStream();
    image.CopyTo(ms);
    mover.Init(ms.ToArray());
    mover.MoveExtent(image, srcOffset, dstOffset, length, zeroSource);
  }

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length) {
    var mover = new ExtBlockMover();
    image.Position = 0;
    using var ms = new MemoryStream();
    image.CopyTo(ms);
    mover.Init(ms.ToArray());
    mover.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length);
  }

  // ── IArchiveShrinkable: genuine in-place shrink ─────────────────────────

  /// <summary>
  /// Genuine in-place ext shrink: trims trailing free blocks via
  /// <see cref="ExtInPlaceShrinker"/> (updating bitmap / descriptors / superblock /
  /// backups / checksums; every surviving block stays byte-identical). When the
  /// in-place path declines — e.g. a target that would need a whole block group
  /// removed — the volume is copied through unchanged.
  /// </summary>
  public void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    try {
      input.Position = 0;
      // A scratch file rather than a MemoryStream: the in-place shrinker needs a
      // writable copy of the whole volume, and a MemoryStream cannot hold one
      // past 2 GB ("Stream was too long").
      using var work = CreateScratchStream();
      input.CopyTo(work);
      var result = ExtInPlaceShrinker.ShrinkToFit(work);
      if (result.WasReduced) {
        output.Position = 0;
        output.SetLength(0);
        work.Position = 0;
        work.CopyTo(output);
        return;
      }
    } catch (NotSupportedException) {
      // fall through to the rebuild/copy-through default
    } catch (InvalidDataException) {
      // not an ext image we can parse in place; fall through
    }

    // Nothing could be trimmed in place. The volume is handed back as it is rather
    // than rebuilt: a rebuilt volume is smaller only by dropping the journal,
    // features, label, UUID and every file's mode, owner, times and links.
    input.Position = 0;
    output.Position = 0;
    output.SetLength(0);
    input.CopyTo(output);
  }

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Mode-aware ext2/3/4 defragmentor: planner-driven and in place
  /// (<see cref="DefragPlanner"/> + <see cref="ExtBlockMover"/>). Anything the planner
  /// cannot lay out in place is refused before a byte moves.
  /// </summary>
  /// <remarks>
  /// There is no rebuild fallback. Writing the volume afresh produced an ext2 volume
  /// of a different size with a new UUID and no label, journal, owners, modes, times,
  /// symlinks, hard links or extended attributes — a defragmentation that loses all
  /// of that is not one.
  /// </remarks>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    DefragSupport.Require(options, this.SupportedDefragFeatures, "ext");
    DefragmentWithPlanner(archive, options);
  }

  private void DefragmentWithPlanner(Stream archive, DefragOptions options) {
    archive.Position = 0;
    var mover = new ExtBlockMover();
    mover.Init(archive); // reads only SB + first BGD (~2 KB)

    // The map yields one run per block for a volume laid out block by block —
    // a few gigabytes at a kilobyte each is millions of them, and materialising
    // that list took longer than the rebuild it was meant to avoid. The planner
    // refuses anything near this many anyway, so stop counting there.
    // A file's pointer blocks travel with it, so a packed file comes out contiguous
    // the way e2fsck counts it. Relocating the groups' own tables is the exception:
    // that needs room to stage a whole inode table, and a plan that also carries
    // every block map along leaves none — there the maps stay where they are.
    var pinBlockMaps = options.MetadataZonePlacement != MetadataZone.Unchanged;
    var extents = ExtExtentMap.Enumerate(archive, pinBlockMaps).Take(MaxPlannerExtents + 1).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent("scanning", 0, 0, -1, archive.Length, extents, "Analysing layout"));

    // Each group's bitmaps and inode table are located by that group's
    // descriptor, so a metadata placement can gather them where it wants.
    var moves = DefragPlanner.PlanOrRefuse("ext", () => DefragPlanner.Plan(extents, mover.FirstDataByte, archive.Length, mover.BlockSize,
      options.Profile, options.Mode, holeSize: options.HoleSize, holeAt: options.HoleAt,
      metadataZone: options.MetadataZonePlacement, movableMetadata: mover.RelocatableMetadata,
      allowMemoryStaging: false));   // the mover does not take runs held outside the volume
    if (moves.Count == 0) {
      options.OnProgress?.Invoke(new DefragProgressEvent("complete", 1, -1, -1, archive.Length, extents, "Already defragmented"));
      return;
    }

    // SB/BGD don't change during defrag — no per-move re-init needed.
    DefragPlannerExecutor.Execute(archive, options, mover, moves, archive.Length,
      reinitAfterMove: null, metadataMover: mover);

    archive.Position = 0;
    var postExtents = ExtExtentMap.Enumerate(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent("complete", 1, -1, -1, archive.Length, postExtents, "Defragmentation complete"));
  }

  /// <summary>Extents past which the planner refuses; see <see cref="Compression.Core.Layout.DefragPlanner" />.</summary>
  private const int MaxPlannerExtents = 65536;

  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".ext2";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".ext2", ".ext3", ".ext4", ".img"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [new([0x53, 0xEF], 1080, 0.80f)]; // magic at superblock offset 1024 + field offset 56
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
  public string Description => "ext2/ext3/ext4 Linux filesystem image";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new ExtReader(stream);
    var entries = r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored", e.IsDirectory, false, e.LastModified,
      Kind: null, IsSymlink: e.IsSymlink, LinkTarget: e.LinkTarget
    )).ToList();
    return SymlinkResolver.Resolve(entries);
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
    var r = new ExtReader(archive);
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
    var w = new ExtWriter();
    foreach (var i in inputs) {
      // Folders are kept, empty ones included: the writer builds the tree from the paths.
      if (i.IsDirectory) {
        w.AddDirectory(i.ArchiveName);
        continue;
      }
      var info = i;
      // Only the length is needed to lay the volume out. Reading a large input
      // into a byte[] just to hand it over would cap the volume at 2 GB even
      // though the writer places file data by seek.
      var name = info.ArchiveName.Replace('\\', '/').TrimStart('/');
      if (info.InMemoryContent is { } bytes)
        w.AddFile(name, bytes);
      else
        w.AddStreamingFile(name, new FileInfo(info.FullPath).Length,
          () => File.OpenRead(info.FullPath));
    }

    // Resolve the schema-published knobs against the FormatCreateOptions bag,
    // falling back to the schema defaults if the caller didn't fill any in.
    var versionStr = options.GetOption("Version", "ext4");
    var version = versionStr switch {
      "ext2" => ExtWriter.ExtVersion.Ext2,
      "ext3" => ExtWriter.ExtVersion.Ext3,
      _ => ExtWriter.ExtVersion.Ext4,
    };
    // Block size: when the caller pinned one, honour it byte-for-byte; when it
    // was left unset, let the layout optimiser pick the legal block size that
    // minimises slack + metadata overhead for the actual file-set.
    var journal = options.GetOptionBool("Journal", true);
    var volumeLabel = options.GetOption("VolumeLabel", "");
    var inodeSize = options.GetOptionInt("InodeSize", 256);
    var blockSize = options.HasOption("BlockSize")
      ? options.GetOptionInt("BlockSize", 4096)
      : w.SelectOptimalBlockSize(inodeSize);

    // Size the volume to the payload. A fixed 4096-block image is ~16 MB at a
    // 4 KB block, so anything larger overran the buffer instead of growing.
    if (output.CanSeek)
      w.BuildToStreamingAutoSized(output, blockSize, version, journal, volumeLabel, inodeSize);
    else
      output.Write(w.BuildAutoSized(blockSize, version, journal, volumeLabel, inodeSize));
  }

  /// <summary>
  /// Two-pass streaming creation: pre-known per-input sizes drive ext block
  /// group sizing in pass 1; pass 2 emits superblock + BGD + bitmaps +
  /// inode table + directory blocks with file data blocks left zero, then
  /// streams each input's bytes from its
  /// <see cref="Compression.Registry.Streaming.StreamingArchiveInput.OpenStream"/>
  /// factory into its first allocated block via 64 KB chunks. Block tail
  /// past each entry's exact <c>Size</c> stays sparse-zero.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<Compression.Registry.Streaming.StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new ExtWriter();
    foreach (var input in inputs) {
      if (input.IsDirectory) {
        w.AddDirectory(input.Name);
        continue;
      }
      w.AddStreamingFile(input.Name, input.Size, input.OpenStream);
    }
    var versionStr = options.GetOption("Version", "ext4");
    var version = versionStr switch {
      "ext2" => ExtWriter.ExtVersion.Ext2,
      "ext3" => ExtWriter.ExtVersion.Ext3,
      _ => ExtWriter.ExtVersion.Ext4,
    };
    var journal = options.GetOptionBool("Journal", true);
    var volumeLabel = options.GetOption("VolumeLabel", "");
    var inodeSize = options.GetOptionInt("InodeSize", 256);
    var blockSize = options.HasOption("BlockSize")
      ? options.GetOptionInt("BlockSize", 4096)
      : w.SelectOptimalBlockSize(inodeSize);
    if (output.CanSeek) {
      // Auto-sized, not a fixed 4096 blocks: that is ~16 MB at a 4 KB block, so
      // any payload beyond it ran the allocator out of blocks.
      w.BuildToStreamingAutoSized(output, blockSize, version, journal, volumeLabel, inodeSize);
      return;
    }
    // Size the volume to the payload. A fixed 4096-block image is ~16 MB at a
    // 4 KB block, so anything larger overran the buffer instead of growing.
    output.Write(w.BuildAutoSized(blockSize, version, journal, volumeLabel, inodeSize));
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <remarks>Files that cannot be read are not written; they are reported once all others are.</remarks>
  /// <exception cref="InvalidDataException">The image is damaged.</exception>
  /// <exception cref="NotSupportedException">The image is sound, but a part of it is encrypted or holds no files.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var r = new ExtReader(stream);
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
      // Streamed, not buffered: an entry can be larger than any array.
      using var target = CreateEntryFile(outputDir, e.Name);
      r.ExtractTo(e, target);
    }

    // Somebody who asked for some files only hears of the rest of the image when it may be
    // the reason that one of them was not found.
    var concernsTree = files == null || selected.Count == 0;
    if (concernsTree && r.Damage is { } damage)
      throw new InvalidDataException($"ext: the image is damaged: {damage}. {Count(damagedCount)} not written.", damaged);
    if (damaged is not null)
      throw new InvalidDataException($"{damaged.Message} {Count(damagedCount)} not written.", damaged);
    if (concernsTree && r.Unsupported is { } part)
      throw new NotSupportedException($"ext: {part}. {Count(unsupportedCount)} not written.", unsupported);
    if (unsupported is not null)
      throw new NotSupportedException($"{unsupported.Message} {Count(unsupportedCount)} not written.", unsupported);

    static string Count(int count) => count == 1 ? "1 listed file was" : $"{count} listed files were";
  }

  /// <summary>
  /// Adds (or replaces by path) files inside an existing ext2/3/4 image, genuinely in
  /// place through <see cref="ExtModifier"/>: only the superblock, the touched group
  /// descriptors and bitmaps, the new inode, the parent directory's blocks and the
  /// file's own blocks are written. Missing folders are created.
  /// </summary>
  /// <remarks>
  /// A case the in-place editor cannot express — adding to a hashed (htree) folder,
  /// a folder whose block map it cannot grow — is refused as
  /// <see cref="NotSupportedException"/>. There is deliberately no rebuild fallback:
  /// re-creating the volume dropped its label, UUID, journal and features, and every
  /// file's mode, owner, times, links and extended attributes.
  /// </remarks>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    // Folders added on their own (empty ones too) are created in place as well.
    foreach (var folder in inputs.Where(static i => i.IsDirectory && !string.IsNullOrEmpty(i.ArchiveName))) {
      try {
        ExtModifier.AddDirectory(archive, folder.ArchiveName);
      } catch (ExtModifier.InPlaceUnsupportedException ex) {
        throw new NotSupportedException($"ext: folder '{folder.ArchiveName}' cannot be added in place ({ex.Message}).", ex);
      }
    }
    foreach (var (name, data) in FormatHelpers.FilesOnly(inputs)) {
      try {
        ExtModifier.AddFile(archive, name, data);
      } catch (ExtModifier.InPlaceUnsupportedException ex) {
        throw new NotSupportedException($"ext: '{name}' cannot be added in place ({ex.Message}).", ex);
      }
    }
  }

  /// <summary>
  /// Securely removes files — or folders with everything in them — from an existing
  /// ext2/3/4 image, in place. Data blocks are wiped so no forensic trace remains; a
  /// file with further hard links only loses the name.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) {
    foreach (var name in ExpandFolders(archive, entryNames)) {
      bool removed;
      try {
        removed = ExtModifier.RemoveFile(archive, name, wipeData: true);
      } catch (ExtModifier.InPlaceUnsupportedException ex) {
        throw new NotSupportedException($"ext: '{name}' cannot be removed in place ({ex.Message}).", ex);
      }
      if (!removed) throw new FileNotFoundException($"ext: '{name}' does not exist.", name);
    }
  }

  /// <summary>
  /// Replaces every name that is a folder by everything beneath it, deepest first,
  /// followed by the folder itself.
  /// </summary>
  private static List<string> ExpandFolders(Stream archive, string[] entryNames) {
    var result = new List<string>();
    List<(string Name, bool IsDirectory)>? listing = null;
    foreach (var raw in entryNames ?? []) {
      var name = raw.Replace('\\', '/').Trim('/');
      if (listing == null) {
        archive.Position = 0;
        listing = new ExtReader(archive, leaveOpen: true).Entries
          .Select(e => (e.Name.Replace('\\', '/').Trim('/'), e.IsDirectory)).ToList();
      }
      if (!listing.Any(e => e.IsDirectory && e.Item1 == name)) { result.Add(name); continue; }
      result.AddRange(listing
        .Where(e => e.Item1.StartsWith(name + "/", StringComparison.Ordinal))
        .OrderByDescending(e => e.Item1.Count(c => c == '/'))
        .ThenBy(e => e.IsDirectory)
        .Select(e => e.Item1));
      result.Add(name);
    }
    return result;
  }

  // ── ILayoutOptimizable ────────────────────────────────────────────────
  //
  // ext exposes a genuine per-file block allocation, so the block-size choice
  // materially changes file-tail slack. AnalyzeLayout reads only the superblock
  // (s_log_block_size at +24) plus the file-set sizes; RebuildStreaming re-emits
  // the volume at the target block size via the same auto-sizing path Create
  // uses. PatchInPlace handles the 16-byte volume label (superblock +120); a
  // block-size change is a structural rebuild, not an in-place patch.

  /// <inheritdoc />
  public LayoutAnalysis AnalyzeLayout(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (image.CanSeek) image.Position = 0;

    // s_log_block_size lives at superblock offset 1024 + 24; blockSize = 1024 << v.
    Span<byte> sb = stackalloc byte[28];
    image.Position = 1024;
    image.ReadExactly(sb);
    var logBlockSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sb[24..]);
    var current = 1024 << (int)logBlockSize;

    if (image.CanSeek) image.Position = 0;
    var reader = new ExtReader(image, leaveOpen: true);
    var fileSizes = reader.Entries.Where(e => !e.IsDirectory).Select(e => e.Size).ToList();

    int[] candidates = [1024, 2048, 4096];
    var optimal = Compression.Core.Layout.LayoutOptimizerAdapter.SelectAllocationUnit(
      candidates, fileSizes,
      fixedOverhead: bs => 4L * bs + (long)Math.Max(16, fileSizes.Count + 1) * 256);

    var currentSlack = Compression.Core.Layout.LayoutOptimizerAdapter.SlackAt(fileSizes, current);
    var optimalSlack = Compression.Core.Layout.LayoutOptimizerAdapter.SlackAt(fileSizes, optimal);
    return new LayoutAnalysis {
      ImageSize = image.CanSeek ? image.Length : 0,
      CurrentUnitSize = current,
      CurrentSlackBytes = currentSlack,
      OptimalUnitSize = optimal,
      OptimalSlackBytes = optimalSlack,
      InPlaceChanges = ["volume label"],
      RequiresRebuild = optimal != current ? ["block size"] : [],
      Notes = optimal == current
        ? ["Block size is already optimal for this file-set."]
        : [$"Rebuild at {optimal}-byte blocks saves {currentSlack - optimalSlack} slack bytes."],
    };
  }

  /// <inheritdoc />
  public void PatchInPlace(Stream image, LayoutPatch patch) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(patch);
    if (patch.VolumeLabel is { } label) {
      // s_volume_name: 16 bytes at superblock offset 1024 + 120.
      Span<byte> buf = stackalloc byte[16];
      var bytes = System.Text.Encoding.ASCII.GetBytes(label);
      bytes.AsSpan(0, Math.Min(bytes.Length, 16)).CopyTo(buf);
      image.Position = 1024 + 120;
      image.Write(buf);
    }
  }

  /// <summary>
  /// ext records an absent block as a zero pointer, so runs of zeros need not be
  /// allocated at all; and it counts the directory entries naming an inode, so
  /// identical files can share one copy under several names.
  /// </summary>
  public LayoutReclaim ReclaimSupport => LayoutReclaim.Sparse | LayoutReclaim.HardLinks;

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    if (source.CanSeek) source.Position = 0;
    var reader = new ExtReader(source, leaveOpen: true);
    if (reader.Damage is { } damage)
      throw new InvalidDataException($"ext: a damaged image is not rebuilt: {damage}.");
    if (reader.Unsupported is { } unsupported)
      throw new NotSupportedException($"ext: the image is not rebuilt: {unsupported}.");
    var w = new ExtWriter {
      MakeSparse = options.MakeSparse,
      DeduplicateWithLinks = options.DeduplicateWithLinks,
    };
    // Each entry is spilled to scratch and pulled back while the volume is laid
    // out, so neither the file nor the image is held in memory — building it in
    // an array refused any volume past the array limit.
    var spill = new List<string>();
    try {
      foreach (var e in reader.Entries) {
        if (e.IsDirectory) continue;
        var path = Path.GetTempFileName();
        spill.Add(path);
        File.WriteAllBytes(path, reader.Extract(e));
        var captured = path;
        w.AddStreamingFile(e.Name, new FileInfo(captured).Length, () => File.OpenRead(captured));
      }

      // UnitSize 0 = auto-select the slack-optimal block size; explicit wins.
      if (target.CanSeek) {
        w.BuildToStreamingAutoSized(target, options.UnitSize, ExtWriter.ExtVersion.Ext2,
          journal: false, volumeLabel: null!, inodeSize: 128);
      } else {
        target.Write(w.BuildAutoSized(options.UnitSize));
      }
      options.OnProgress?.Invoke(target.Length, target.Length);
    } finally {
      foreach (var path in spill)
        try { File.Delete(path); } catch { /* scratch file already gone */ }
    }
  }
  /// <summary>
  /// A writable scratch stream that is not bounded by what a byte[] can hold.
  /// Deleted on close.
  /// </summary>
  private static FileStream CreateScratchStream()
    => new(Path.Combine(Path.GetTempPath(), "cwb_ext_" + Guid.NewGuid().ToString("N") + ".tmp"),
           FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
           FileOptions.DeleteOnClose);



}
