#pragma warning disable CS1591
using Compression.Core.Layout;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Ufs;

/// <summary>
/// Descriptor for the Berkeley Fast File System: UFS1 and UFS2 in either byte
/// order are listed and extracted. Little-endian volumes of both versions are
/// created (UFS1 at the <c>newfs -O1</c> layout; UFS2 formatted as <c>newfs -O2</c>
/// lays it out, then filled by the in-place editor) and edited in place: files and
/// folders are added and removed, the volume is defragmented and wiped, and blocks
/// are moved. Both byte orders are created and edited (option <c>ByteOrder</c>; NetBSD's
/// <c>newfs -B be</c> and <c>FFS_EI</c> kernels use big-endian volumes).
///
/// References:
/// <list type="bullet">
///   <item><description>McKusick, Joy, Leffler, Fabry — "A Fast File System for UNIX" (ACM TOCS, 1984), the defining FFS paper</description></item>
///   <item><description><c>https://github.com/freebsd/freebsd-src/tree/main/sys/ufs</c> — canonical implementation (<c>ffs/fs.h</c> on-disk superblock)</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Unix_File_System</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
public sealed class UfsFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations,
                                          IArchiveCreatable, IArchiveShrinkable, IArchiveWriteConstraints,
                                          IArchiveModifiable, IArchiveDefragmentable, IFilesystemExtentMap, IFilesystemBlockMover, IWipeEmpty,
                                          IFormatOptionsSchema, ILayoutOptimizable {

  /// <summary>UFS creation knobs: the version (UFS1 at the <c>newfs -O1</c> layout, or
  /// UFS2 at the <c>newfs -O2</c> one) and the volume label written to the superblock's
  /// <c>fs_volname</c> (the <c>tunefs -L</c> / <c>dumpfs</c> "volume name").</summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor("Version", "Version", FormatOptionKind.Enum, "UFS1", ["UFS1", "UFS2"],
      "UFS1 (8 KiB blocks, 32-bit pointers) or UFS2 (16 KiB blocks, 64-bit pointers and times)."),
    new FormatOptionDescriptor("ByteOrder", "Byte order", FormatOptionKind.Enum, "LittleEndian", ["LittleEndian", "BigEndian"],
      "The order of every multi-byte field: little-endian (x86, arm64 hosts) or big-endian (as NetBSD's newfs -B be writes)."),
    FilesystemSchemaPresets.VolumeLabel(maxChars: 31),
  ];

  /// <summary>
  /// Walks the UFS1 superblock, CG 0 inode table, and root directory tree;
  /// yields the actual on-disk byte layout — superblock + inode table as
  /// <see cref="DefragBlockKind.MetadataReserved"/>, every per-file direct-
  /// block run (coalesced into contiguous extents) as
  /// <see cref="DefragBlockKind.Used"/>. Indirect blocks are not followed
  /// (single-CG profile our writer emits doesn't use them).
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    var probe = UfsReader.Probe(image);
    image.Position = 0;
    return probe is { Version: 2 } or { BigEndian: true } ? UfsModifier.Extents(image) : UfsExtentMap.Enumerate(image);
  }

  /// <summary>
  /// Refuses an edit the in-place paths cannot make — a little-endian UFS1 superblock
  /// away from <c>SBLOCK_UFS1</c> — with the image left byte-identical, and returns
  /// <see langword="true"/> when the volume goes through <see cref="UfsModifier"/>'s
  /// version- and byte-order-independent editor (UFS2, and big-endian UFS1), or
  /// <see langword="false"/> for the little-endian UFS1 paths.
  /// </summary>
  internal static bool RequireEditable(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    var probe = UfsReader.Probe(image) ?? throw new InvalidDataException("UFS: no UFS1 or UFS2 superblock found.");
    image.Position = 0;
    if (probe.Version == 1 && !probe.BigEndian && probe.Offset != UfsWriter.SuperblockOffset)
      throw new NotSupportedException($"UFS: a UFS1 superblock at {probe.Offset} is read-only; only SBLOCK_UFS1 volumes are edited.");
    return probe.Version == 2 || probe.BigEndian;
  }

  /// <summary>
  /// Zeros all unused space in a UFS1 image: every block not claimed by the
  /// superblock, the CG inode table, a directory's data blocks, or a file's
  /// direct-block run. Driven by the generic <see cref="UnusedSpaceWiper"/>
  /// over the UFS extent map.
  ///
  /// <para>Cluster tips are wiped: each file's Used extent ends at its logical
  /// inode size (<c>di_size</c>), so the block/fragment padding between the
  /// file's last byte and the block boundary is left uncovered and zeroed as
  /// free space. A file-size lookup keyed on the entry name is also supplied so
  /// the wiper can trim the tail explicitly. Directory data blocks surface in
  /// the extent map with a trailing <c>"/"</c> in their <c>FileName</c> and so
  /// never match a file-size key — they (and all metadata) are preserved.</para>
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true) {
    // UFS2 and big-endian: the free maps say what is free; tips and dead directory records go too.
    if (RequireEditable(image)) return UfsModifier.Wipe(image, wipeClusterTips, wipeDeletedEntries);
    image.Position = 0;
    var imageSize = image.Length;

    Func<string, long>? fileSizeLookup = null;
    if (wipeClusterTips) {
      try {
        image.Position = 0;
        var reader = new UfsReader(image);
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
    var extents = UfsExtentMap.Enumerate(image);
    return UnusedSpaceWiper.Wipe(image, extents, imageSize, wipeClusterTips, fileSizeLookup);
  }

  /// <summary>
  /// Gets the max total archive size.
  /// </summary>
  public long? MaxTotalArchiveSize => null;
  /// <summary>
  /// Gets the min total archive size.
  /// </summary>
  public long? MinTotalArchiveSize => 16L * 1024 * 1024;
  /// <summary>
  /// Gets the accepted inputs description.
  /// </summary>
  public string AcceptedInputsDescription =>
    "UFS1 filesystem image (created little-endian); multiple cylinder groups, nested directories, " +
    "direct- plus single-indirect-block files (up to ~16 MB each).";
  /// <summary>
  /// Performs the can accept operation.
  /// </summary>
  public bool CanAccept(ArchiveInputInfo input, out string? reason) {
    reason = null;
    return true;
  }

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Ufs";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "UFS";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate |
    FormatCapabilities.CanModify | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".ufs";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".ufs"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [
      new([0x54, 0x19, 0x01, 0x00], Offset: 8192 + 1372, Confidence: 0.90),   // UFS1, little-endian
      new([0x00, 0x01, 0x19, 0x54], Offset: 8192 + 1372, Confidence: 0.90),   // UFS1, big-endian
      new([0x19, 0x01, 0x54, 0x19], Offset: 65536 + 1372, Confidence: 0.90),  // UFS2 at SBLOCK_UFS2, little-endian
      new([0x19, 0x54, 0x01, 0x19], Offset: 65536 + 1372, Confidence: 0.90),  // UFS2 at SBLOCK_UFS2, big-endian
      new([0x19, 0x01, 0x54, 0x19], Offset: 8192 + 1372, Confidence: 0.90),   // UFS2 at SBLOCK_UFS1 (makefs), little-endian
      new([0x19, 0x54, 0x01, 0x19], Offset: 8192 + 1372, Confidence: 0.90),   // UFS2 at SBLOCK_UFS1 (makefs), big-endian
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
  public string Description => "Unix File System (UFS1/UFS2) image";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new UfsReader(stream);
    var entries = r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored", e.IsDirectory, false, e.LastModified,
      Kind: null, IsSymlink: e.IsSymlink, LinkTarget: e.LinkTarget
    )).ToList();
    return SymlinkResolver.Resolve(entries);
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var r = new UfsReader(stream);
    foreach (var e in r.Entries) {
      if (e.IsDirectory) continue;
      if (files != null && !MatchesFilter(e.Name, files)) continue;
      WriteFile(outputDir, e.Name, r.Extract(e));
    }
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
    var r = new UfsReader(archive);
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
    if (IsUfs2(options)) {
      CreateUfs2(output, inputs.Where(i => !i.IsDirectory).Select(i => (i.ArchiveName, i.ReadContent())).ToList(),
        inputs.Where(i => i.IsDirectory).Select(i => i.ArchiveName).ToList(), options);
      return;
    }
    var w = new UfsWriter { VolumeLabel = options?.GetOption("VolumeLabel", "") ?? "", BigEndian = IsBigEndian(options) };
    foreach (var i in inputs) {
      if (i.IsDirectory) continue;
      var info = i;
      // Only the length is needed to lay the volume out; reading a large input
      // into a byte[] would cap the volume at what an array can hold.
      if (info.InMemoryContent is { } bytes)
        w.AddFile(info.ArchiveName, bytes);
      else
        w.AddStreamingFile(info.ArchiveName, new FileInfo(info.FullPath).Length,
                           () => File.OpenRead(info.FullPath));
    }
    if (output.CanSeek) w.BuildToStreaming(output);
    else w.WriteTo(output);
  }

  /// <summary>
  /// Two-pass streaming creation: pre-known per-input sizes drive the UFS1
  /// cylinder-group geometry in pass 1; pass 2 emits the disk image with each
  /// file's data fragments left zero, then streams each input's bytes from its
  /// <see cref="Compression.Registry.Streaming.StreamingArchiveInput.OpenStream"/>
  /// factory into its first allocated fragment via 64 KB chunks. The output is
  /// byte-identical to <see cref="Create"/> for the same inputs (the UFS cs
  /// records are free-space summaries, not content checksums). Falls back to the
  /// buffered default when the target stream is not seekable.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<Compression.Registry.Streaming.StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);

    var inputList = inputs.ToList();
    if (IsUfs2(options)) {
      ((IArchiveCreatable)this).CreateFromStreams(output, inputList, options);
      return;
    }
    if (!output.CanSeek) {
      ((IArchiveCreatable)this).CreateFromStreams(output, inputList, options);
      return;
    }

    var w = new UfsWriter { VolumeLabel = options?.GetOption("VolumeLabel", "") ?? "", BigEndian = IsBigEndian(options) };
    foreach (var input in inputList) {
      if (input.IsDirectory) continue;
      w.AddStreamingFile(input.Name, input.Size, input.OpenStream);
    }
    w.BuildToStreaming(output);
  }

  /// <summary>
  /// Adds (or replaces by name) files inside an existing UFS1 image. Uses
  /// <see cref="UfsModifier"/> for true O(touched bytes) random-access I/O —
  /// only the superblock, CG header (with bitmaps), the affected inode slot,
  /// the root dir block, and the file's data blocks are read or written.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    if (RequireEditable(archive)) {
      // The UFS2 editor pages the volume fragment by fragment, so size does not matter.
      foreach (var dir in inputs.Where(i => i.IsDirectory)) UfsModifier.AddDirectory(archive, dir.ArchiveName);
      foreach (var (name, data) in FilesOnly(inputs)) {
        UfsModifier.RemoveFile(archive, name, wipeData: true);
        UfsModifier.AddFile(archive, name, data);
      }
      return;
    }
    // The in-place modifier walks the volume in memory, which a volume past two
    // gigabytes does not fit in — and where it can still edit, it has no room
    // to grow a full volume. Above that the edit unpacks and relays it out.
    if (ModifyRebuilder.NeedsLargeVolumePath(archive)) {
      ModifyRebuilder.AddLargeVolume(archive, inputs, this, this);
      return;
    }

    foreach (var (name, data) in FilesOnly(inputs)) {
      // Replace-by-name semantics — drop any prior entry with the same name first.
      UfsModifier.RemoveFile(archive, name, wipeData: true);
      UfsModifier.AddFile(archive, name, data);
    }
  }

  /// <summary>
  /// Removes the named entries from an existing UFS1 image. Data blocks are
  /// wiped during removal so no forensic trace remains.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) {
    if (RequireEditable(archive)) {
      foreach (var name in entryNames) UfsModifier.RemoveFile(archive, name, wipeData: true);
      return;
    }
    // See Add: past two gigabytes the volume cannot be walked in memory.
    if (ModifyRebuilder.NeedsLargeVolumePath(archive)) {
      ModifyRebuilder.RemoveLargeVolume(archive, entryNames, this, this);
      return;
    }

    foreach (var name in entryNames)
      UfsModifier.RemoveFile(archive, name, wipeData: true);
  }

  // ── IFilesystemBlockMover delegation ───────────────────────────────────

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    if (RequireEditable(image)) {
      UfsModifier.MoveExtent(image, srcOffset, dstOffset, length, zeroSource);
      return;
    }
    var mover = new UfsBlockMover();
    mover.Init(image);
    mover.MoveExtent(image, srcOffset, dstOffset, length, zeroSource);
  }

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length) {
    if (RequireEditable(image)) {
      UfsModifier.Repoint(image, fileName, oldOffset, newOffset, length);
      return;
    }
    var mover = new UfsBlockMover();
    mover.Init(image);
    mover.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length);
  }

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Mode-aware UFS1 defragmentor. Tries planner-driven in-place path first,
  /// falls back to rebuild path on error. The planner path is streaming
  /// throughout — no whole-image snapshot is taken.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    if (RequireEditable(archive)) {
      DefragmentInPlace(archive, options);
      return;
    }

    if (options.Mode is DefragMode.ConsolidateAtStart or DefragMode.ConsolidateAtEnd or DefragMode.FillHolesLazy or DefragMode.CarveHole) {
      // The pass is kept only if every file reads back as before, and the volume goes back to
      // what it was ahead of a rebuild: a pass that stops midway leaves files half moved.
      var reason = "the files do not read back as before";
      DefragContentGuard.RunOrRebuild(archive,
        readContents: stream => {
          var reader = new UfsReader(stream);
          return [.. reader.Entries.Where(e => !e.IsDirectory)
            .Select(e => System.Security.Cryptography.SHA256.HashData(reader.Extract(e)))];
        },
        inPlace: () => {
          try {
            DefragmentWithPlanner(archive, options);
          } catch (Exception planFailure) {
            reason = $"{planFailure.GetType().Name}: {FirstLine(planFailure.Message)}";
            throw;
          }
        },
        rebuild: () => {
          // A silent fallback looks exactly like a successful in-place
          // defragmentation from outside, so the reason is reported.
          options.OnProgress?.Invoke(new DefragProgressEvent(
            "fallback", 0, -1, -1, archive.Length, null,
            $"In-place planning declined ({reason}); rebuilding instead"));
          archive.Position = 0;
          DefragmentWithRebuild(archive, options);
        });
      return;
    }

    DefragmentWithRebuild(archive, options);
  }

  private void DefragmentWithPlanner(Stream archive, DefragOptions options) {
    archive.Position = 0;
    var imageSize = archive.Length;

    var mover = new UfsBlockMover();
    mover.Init(archive);

    var extents = UfsExtentMap.Enumerate(archive).ToList();

    // The block mover relocates extents and rewrites the pointers that name them,
    // but only the ones in the inode. A file with an indirect tree also has
    // pointers inside its pointer blocks, which the mover would leave naming the
    // old locations — so hand those volumes to the rebuild path instead.
    if (extents.Any(e => e.FileName != null && e.FileName.StartsWith("Indirect: ", StringComparison.Ordinal)))
      throw new NotSupportedException(
        "UFS: the block mover does not rewrite pointers inside indirect blocks.");

    options.OnProgress?.Invoke(new DefragProgressEvent(
      Phase: "scanning", Fraction: 0, CurrentReadOffset: 0, CurrentWriteOffset: -1,
      ImageSize: imageSize, BlockMap: extents, Status: "Analysing layout"));

    var moves = Compression.Core.Layout.DefragPlanner.Plan(
      extents, mover.DataOrigin, imageSize, mover.BlockSize,
      options.Profile, options.Mode, holeSize: options.HoleSize, holeAt: options.HoleAt);

    if (moves.Count == 0) {
      options.OnProgress?.Invoke(new DefragProgressEvent(
        Phase: "complete", Fraction: 1, CurrentReadOffset: -1, CurrentWriteOffset: -1,
        ImageSize: imageSize, BlockMap: extents, Status: "Already defragmented"));
      return;
    }

    DefragPlannerExecutor.Execute(archive, options, mover, moves, imageSize, () => mover.Init(archive));

    var postExtents = UfsExtentMap.Enumerate(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      Phase: "complete", Fraction: 1, CurrentReadOffset: -1, CurrentWriteOffset: -1,
      ImageSize: imageSize, BlockMap: postExtents, Status: "Defragmentation complete"));
  }

  private void DefragmentWithRebuild(Stream archive, DefragOptions options) {
    // Buffering the rebuilt image would cap the volume at what a byte[] can
    // hold, so the packing modes stream: each entry is spilled to scratch and
    // the writer pulls it back while laying out the cylinder groups.
    // Every mode streams: end-pack and carve-hole order their entries from
    // scratch inside the rebuilder, so none of them has to fall back to the
    // buffered path that a volume past two gigabytes cannot use.
    {
      UfsWriter? writer = null;
      Stream? target = null;
      var spill = new List<string>();
      try {
        DefragRebuilder.RebuildStreaming(archive, options,
          readEntries: ReadRebuildEntries,
          beginWrite: s => { writer = new UfsWriter(); target = s; },
          writeEntry: (name, data) => {
            var path = Path.GetTempFileName();
            spill.Add(path);
            File.WriteAllBytes(path, data);
            writer!.AddStreamingFile(name, data.LongLength, () => File.OpenRead(path));
          },
          finishWrite: () => writer!.BuildToStreaming(target!));
      } finally {
        foreach (var path in spill)
          try { File.Delete(path); } catch { /* scratch file already gone */ }
      }
    }
  }

  /// <summary>
  /// UFS2 and big-endian volumes are defragmented in place, file by file, into single
  /// runs of free blocks: packing towards the start (which also leaves every file
  /// reading forwards) or towards the end. Filling holes lazily and carving a hole are
  /// refused.
  /// </summary>
  private static void DefragmentInPlace(Stream archive, DefragOptions options) {
    var atEnd = options.Mode switch {
      DefragMode.ConsolidateAtStart or DefragMode.AscendingOrder => false,
      DefragMode.ConsolidateAtEnd => true,
      _ => throw new NotSupportedException($"UFS: {options.Mode} is not offered for UFS2 or big-endian volumes; they pack towards the start or the end."),
    };
    var moved = UfsModifier.Defragment(archive, atEnd);
    options.OnProgress?.Invoke(new DefragProgressEvent(
      Phase: "complete", Fraction: 1, CurrentReadOffset: -1, CurrentWriteOffset: -1,
      ImageSize: archive.Length, BlockMap: UfsModifier.Extents(archive),
      Status: moved == 0 ? "Already defragmented" : $"Defragmentation complete ({moved} files moved)"));
  }

  private static IEnumerable<(string Name, byte[] Data)> ReadRebuildEntries(Stream stream) {
    var r = new UfsReader(stream);
    return r.Entries.Where(e => !e.IsDirectory).Select(e => (e.Name, r.Extract(e)));
  }

  /// <summary>The first line of a message, for a one-line progress note.</summary>
  private static string FirstLine(string message) {
    var end = message.IndexOf('\n');
    return end < 0 ? message : message[..end].TrimEnd('\r');
  }


  private static bool IsBigEndian(FormatCreateOptions? options)
    => string.Equals(options?.GetOption("ByteOrder", "LittleEndian") ?? "LittleEndian", "BigEndian", StringComparison.OrdinalIgnoreCase);

  private static bool IsUfs2(FormatCreateOptions? options)
    => string.Equals(options?.GetOption("Version", "UFS1") ?? "UFS1", "UFS2", StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// Formats a UFS2 volume sized to the inputs and fills it through the in-place
  /// editor, so a created volume and an edited one follow the same allocation rules.
  /// </summary>
  private static void CreateUfs2(Stream output, IReadOnlyList<(string Name, byte[] Data)> files, IReadOnlyList<string> directories, FormatCreateOptions? options) {
    const int block = Ufs2Formatter.BlockSize;
    long payload = files.Sum(f => (f.Data.LongLength + block - 1) / block * block + 2L * block);
    payload += (files.Count + directories.Count + 16) * 2048L;
    var size = Math.Max(Ufs2Formatter.MinimumBytes, (payload * 5 / 4 + (4L << 20) + (1L << 20) - 1) >> 20 << 20);
    var target = output.CanSeek && output.CanRead ? output : new MemoryStream();
    Ufs2Formatter.Format(target, size, options?.GetOption("VolumeLabel", "") ?? "", bigEndian: IsBigEndian(options));
    foreach (var dir in directories) UfsModifier.AddDirectory(target, dir);
    foreach (var (name, data) in files) UfsModifier.AddFile(target, name, data);
    if (!ReferenceEquals(target, output)) {
      target.Position = 0;
      target.CopyTo(output);
    }
  }
}
