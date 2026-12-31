#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Jfs;

/// <summary>
/// Descriptor for IBM JFS1 aggregate images. The reader takes volumes of any
/// JFS driver, see <see cref="JfsReader"/>; edits are only made to volumes of
/// this library. Writer emits a complete WORM image with
/// FILESYSTEM_I → AIM → IAG → FSIT, dual superblocks, dmap+dmapctl with
/// canonical <c>ujfs_adjtree</c> buddy tree, both AIT/AIM copies, and an
/// inline-dtroot root directory with up to 8 user files. Validated clean
/// against real <c>fsck.jfs -n -f -v</c>.
/// <para>
/// State: <b>R/W (extended mutation past leaf-only)</b>.
/// <see cref="JfsMutator"/> implements:
/// <list type="bullet">
///   <item><b>arbitrary path depth</b> add/remove (descend by name through any
///   intermediate directory whose dtree is inline OR external/router);</item>
///   <item><b>long names via continuation slots</b> chained through the head
///   ldtentry's <c>next</c> byte (both insert and remove walk the chain);</item>
///   <item><b>external dtree leaf-page insert/delete</b> when the directory's
///   dtroot has been promoted to a router (in-place stbl shift + freelist
///   restore, with no split);</item>
///   <item><b>recursive subdirectory removal</b> — DFS the dtree, free every
///   child file's xtree extents + inode + dmap bits, free the dtree pages
///   themselves, then close out the entry in the parent;</item>
///   <item><b>multi-dmap allocation</b> — walks both dmap pages the writer
///   reserves before declaring the image full;</item>
///   <item><b>xtree extent allocate/free</b> with inline xad slots and dmap
///   binary-buddy <c>ujfs_adjtree</c> rerun for every modified dmap.</item>
/// </list>
/// Operations that genuinely need multi-week scope still throw
/// <see cref="NotSupportedException"/> with a SPECIFIC message naming what's
/// unsupported: inline dtroot leaf split, external dtree leaf split, xtree
/// root promotion to non-leaf, IAG full / FSIT extent growth.
/// </para>
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://jfs.sourceforge.net/project/pub/jfslayout.pdf</c> — "JFS Layout", the official on-disk format document (superblock, dmap/dmapctl, dtree/xtree, IAG)</description></item>
///   <item><description><c>https://github.com/torvalds/linux/tree/master/fs/jfs</c> — mainline kernel implementation; jfsutils' <c>fsck.jfs</c> is the conformance gate</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/JFS_(file_system)</c> — Wikipedia overview</description></item>
/// </list>
/// </summary>
[FilesystemBlockMover(typeof(JfsBlockMover))]
public sealed class JfsFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations,
                                          IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveWriteConstraints, IArchiveDefragmentable,
                                          IFormatOptionsSchema, ILayoutOptimizable , IFilesystemExtentMap, IWipeEmpty {
  /// <summary>
  /// JFS aggregate geometry (4 KiB blocks, single allocation group, fixed
  /// metadata layout) is not tunable, so the only honoured knob is the volume
  /// label stored in the superblock <c>s_label[16]</c> field (offset 152).
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor(
      Key: "VolumeLabel", DisplayName: "Volume Label", Kind: FormatOptionKind.String, Default: "",
      Description: "JFS volume label stored in s_label (max 16 ASCII chars)."),
  ];

  // WORM write constraints.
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
    "JFS1 filesystem image; single allocation group; long names supported via continuation slots.";
  /// <summary>
  /// Performs the can accept operation.
  /// </summary>
  public bool CanAccept(ArchiveInputInfo input, out string? reason) {
    // Long names are supported via continuation-slot chains; no leaf length cap.
    reason = null;
    return true;
  }

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Jfs";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "JFS";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate |
    FormatCapabilities.CanModify |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries |
    FormatCapabilities.SupportsDirectories;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".jfs";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".jfs"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [new("JFS1"u8.ToArray(), Offset: 32768, Confidence: 0.90)];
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
  public string Description => "IBM Journaled File System image (R/W: arbitrary-depth dtree mutation w/ long names + recursive subdir removal)";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new JfsReader(stream);
    return r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored", e.IsDirectory, false, e.LastModified
    )).ToList();
  }

  /// <summary>
  /// Writes every file and folder that can be read whole, then names what is damaged or not
  /// supported. A link is written as a file that holds its target.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var r = new JfsReader(stream);
    r.Verify();
    var selected = files == null ? r.Entries : r.Entries.Where(e => MatchesFilter(e.Name, files)).ToList();
    Exception? damaged = null, unsupported = null;
    int damagedCount = 0, unsupportedCount = 0;
    foreach (var e in selected) {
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
      using var output = CreateEntryFile(outputDir, e.Name);
      r.ExtractTo(e, output);
    }

    // Somebody who asked for some files only hears of the rest of the volume when it may be
    // the reason that one of them was not found.
    var concernsTree = files == null || selected.Count == 0;
    if (concernsTree && r.Damage is { } damage)
      throw new InvalidDataException($"JFS: the volume is damaged: {damage}. {Count(damagedCount)} not written.", damaged);
    if (damaged is not null)
      throw new InvalidDataException($"{damaged.Message.TrimEnd('.')}. {Count(damagedCount)} not written.", damaged);
    if (concernsTree && r.Unsupported is { } part)
      throw new NotSupportedException($"JFS: {part}. {Count(unsupportedCount)} not written.", unsupported);
    if (unsupported is not null)
      throw new NotSupportedException($"{unsupported.Message.TrimEnd('.')}. {Count(unsupportedCount)} not written.", unsupported);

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
    var r = new JfsReader(archive);
    foreach (var e in r.Entries) {
      if (e.IsDirectory) continue;
      if (!string.Equals(e.Name, entryName, StringComparison.OrdinalIgnoreCase)) continue;
      // Spilled to scratch that deletes itself on close, so an entry larger than
      // memory still opens as an ordinary stream.
      var scratch = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite,
        FileShare.None, 81920, FileOptions.DeleteOnClose);
      try {
        var written = r.ExtractTo(e, scratch);
        scratch.Position = 0;
        return new Compression.Registry.Streaming.BoundedEntryStream(scratch, written, leaveOpen: false);
      } catch {
        scratch.Dispose();
        throw;
      }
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
    var w = new JfsWriter();
    if (options.HasOption("VolumeLabel")) w.SetVolumeLabel(options.GetOption("VolumeLabel", ""));
    foreach (var i in inputs) {
      if (i.IsDirectory) continue;
      var info = i;
      // Only the length is needed to lay the aggregate out; reading a large
      // input into a byte[] would cap it at what an array can hold.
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
  /// Two-pass streaming creation. JFS carries NO data checksum and stores file
  /// bodies in dedicated xtree extents (directories are stored inline in the
  /// dinode, so they never reach the streaming path), which makes the format
  /// fully streamable: pass 1 builds every metadata structure with the file
  /// extents left zero; pass 2 seeks to each file's extent and copies its bytes
  /// from <see cref="Compression.Registry.Streaming.StreamingArchiveInput.OpenStream"/>
  /// in 64 KiB chunks. The output is byte-identical to <see cref="Create"/> for
  /// the same inputs. Falls back to the buffered default on a non-seekable
  /// target.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<Compression.Registry.Streaming.StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new JfsWriter();
    if (options.HasOption("VolumeLabel")) w.SetVolumeLabel(options.GetOption("VolumeLabel", ""));
    if (!output.CanSeek) {
      // Non-seekable target: buffer each entry once and emit the classic image.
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
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Mode-aware JFS1 defragmentor via read-extract-rebuild dispatch through
  /// <see cref="DefragRebuilder"/>. The writer always emits a fresh
  /// contiguous-from-start single-aggregate image with FILESYSTEM_I → AIM →
  /// IAG → FSIT, dual superblocks, dmap+dmapctl, and an inline-dtroot.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    RequireOwnVolume(archive);

    // Moving what is out of place beats writing the aggregate out again: a
    // file's bytes are addressed by the extent descriptors in its inode's
    // xtree, so a move is the copy plus eight bytes — and the allocation map
    // laid down once at the end.
    if (options.Mode is DefragMode.ConsolidateAtStart or DefragMode.ConsolidateAtEnd
        or DefragMode.FillHolesLazy or DefragMode.CarveHole) {
      var planned = false;
      // The in-place pass is kept only if every payload still reads back: it
      // can refuse partway, and a rebuild is the honest answer when it does.
      DefragContentGuard.RunOrRebuild(archive,
        readContents: stream => ReadEntries(stream).Select(e => e.Data).ToList(),
        inPlace: () => { DefragmentWithPlanner(archive, options); planned = true; },
        rebuild: () => planned = false);
      if (planned) return;
      archive.Position = 0;
    }

    // Buffering the rebuilt image would cap the aggregate at what a byte[] can
    // hold, so the packing modes stream: each entry is spilled to scratch and
    // the writer pulls it back while laying out the extents.
    // Every mode streams: end-pack and carve-hole order their entries from
    // scratch inside the rebuilder, so none of them has to fall back to the
    // buffered path that a volume past two gigabytes cannot use.
    {
      JfsWriter? writer = null;
      Stream? target = null;
      var spill = new List<string>();
      try {
        DefragRebuilder.RebuildStreaming(archive, options,
          readEntries: ReadEntries,
          beginWrite: s => { writer = new JfsWriter(); target = s; },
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

  // ── IArchiveModifiable (extended-scope in-place mutation) ──────────────
  // Routes Add/Remove through JfsMutator. The mutator now supports:
  //   • arbitrary path depth (descend by name through inline and external/router
  //     dtrees);
  //   • long names via continuation slots chained through the head ldtentry's
  //     `next` byte (both insert and remove);
  //   • external dtree leaf-page insert/delete when the dtroot has been
  //     promoted to a router (in-place stbl shift + freelist restore);
  //   • recursive subdirectory removal (DFS the dtree, free every child's
  //     xtree extents + inode + dmap bits, free the dtree pages themselves);
  //   • multi-dmap allocation across the two dmap pages the writer reserves;
  //   • xtree extent allocate/free + full ujfs_adjtree rerun.
  // Genuinely multi-week scope still falls back honestly: inline dtroot leaf
  // split, external dtree leaf split, xtree root promotion, IAG full, FSIT
  // extent growth — caller falls back to defragment-rebuild.

  /// <summary>
  /// Adds the supplied entry to the target container.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    // The in-place modifier walks the volume in memory, which a volume past two
    // gigabytes does not fit in, and knows only the places the structures have on
    // a small one. Above that the edit unpacks and relays it out.
    ArgumentNullException.ThrowIfNull(archive);
    if (!RequireOwnVolume(archive) || ModifyRebuilder.NeedsLargeVolumePath(archive)) {
      ModifyRebuilder.AddLargeVolume(archive, inputs, this, this);
      return;
    }

    ArgumentNullException.ThrowIfNull(inputs);
    var image = ReadAll(archive);
    foreach (var input in inputs) {
      if (input.IsDirectory) continue;
      var data = input.ReadContent();
      // Pass the archive-relative path through unchanged — the mutator
      // descends into intermediate directories by name.
      JfsMutator.AddRootFile(image, input.ArchiveName, data);
    }
    WriteAll(archive, image);
  }

  /// <summary>
  /// Removes the specified entry from the target container.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) {
    // See Add.
    ArgumentNullException.ThrowIfNull(archive);
    if (!RequireOwnVolume(archive) || ModifyRebuilder.NeedsLargeVolumePath(archive)) {
      ModifyRebuilder.RemoveLargeVolume(archive, entryNames, this, this);
      return;
    }

    ArgumentNullException.ThrowIfNull(entryNames);
    var image = ReadAll(archive);
    foreach (var name in entryNames) {
      // Pass the archive-relative path through unchanged so the mutator can
      // descend to nested directories before removing the leaf entry. Removing
      // a directory recursively frees its children + dtree pages.
      JfsMutator.RemoveRootEntry(image, name);
    }
    WriteAll(archive, image);
  }

  /// <summary>
  /// The editors, the block mover and the rebuild know only what <see cref="JfsWriter"/> writes:
  /// one inode group, no links, attributes, holes or folder indexes. Returns whether
  /// <see cref="JfsMutator"/> can edit the volume in place.
  /// </summary>
  private static bool RequireOwnVolume(Stream image) {
    using var reader = new JfsReader(image);
    if (reader.FindEditObstacle() is { } obstacle)
      throw new NotSupportedException($"JFS: the volume was left unchanged: {obstacle}.");
    return reader.HasFixedPlaces;
  }

  /// <summary>
  /// Rebuilds a volume of this library as small as its files allow. Any other is passed on as it
  /// is, because the writer knows neither links nor attributes.
  /// </summary>
  public void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    try {
      RequireOwnVolume(input);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      input.Position = 0;
      output.Position = 0;
      output.SetLength(0);
      input.CopyTo(output);
      return;
    }
    ((IArchiveShrinkable)this).ShrinkDefault(input, output);
  }

  private static byte[] ReadAll(Stream s) {
    if (s.CanSeek) s.Position = 0;
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return ms.ToArray();
  }

  private static void WriteAll(Stream s, byte[] data) {
    if (s.CanSeek) {
      s.Position = 0;
      s.Write(data);
      s.SetLength(data.Length);
    } else {
      s.Write(data);
    }
  }

  private static IEnumerable<(string Name, byte[] Data)> ReadEntries(Stream stream) {
    var r = new JfsReader(stream);
    return r.Entries.Where(e => !e.IsDirectory).Select(e => (e.Name, r.Extract(e)));
  }

  private static byte[] BuildImage(IReadOnlyList<(string Name, byte[] Data)> files) {
    var w = new JfsWriter();
    foreach (var (n, d) in files) w.AddFile(n, d);
    using var ms = new MemoryStream();
    w.WriteTo(ms);
    return ms.ToArray();
  }

  // ── IFilesystemExtentMap / IWipeEmpty ──────────────────────────────────

  /// <inheritdoc />
  /// <summary>Plans the moves the layout needs, commits them, and relays the map.</summary>
  private static void DefragmentWithPlanner(Stream archive, DefragOptions options) {
    archive.Position = 0;
    var mover = new JfsBlockMover();
    mover.Init(archive);

    var extents = JfsExtentMap.Enumerate(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      "scanning", 0, 0, -1, archive.Length, extents, "Analysing layout"));

    // What the volume needs for itself, as opposed to what its files hold. The
    // map already reports the two apart, and the allocation after the moves is
    // this plus wherever the files end up.
    var structural = extents
      .Where(e => e.Kind == DefragBlockKind.MetadataReserved)
      .Select(e => (e.Offset, e.Length))
      .ToList();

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
    var postExtents = JfsExtentMap.Enumerate(archive).ToList();

    // The map records a free count per page and a tree of free-buddy exponents
    // above it, so flipping bits would leave the summaries describing a volume
    // that no longer exists. Laying it down again from the new allocation is
    // exact, and it is what fsck.jfs checks.
    // The map describes the aggregate's usable blocks, not the whole image: the
    // fsck workspace and the log sit past them and are not in it.
    var usableBlocks = mover.UsableBlocks;
    var allocated = new bool[usableBlocks];
    void Claim(long offset, long length) {
      var first = offset / mover.BlockSize;
      var last = (offset + length + mover.BlockSize - 1) / mover.BlockSize;
      for (var block = first; block < last && block < usableBlocks; ++block)
        if (block >= 0) allocated[block] = true;
    }
    foreach (var (offset, length) in structural) Claim(offset, length);
    foreach (var extent in postExtents)
      if (extent.Kind == DefragBlockKind.Used) Claim(extent.Offset, extent.Length);

    JfsWriter.RewriteBlockMap(archive, usableBlocks, allocated);

    archive.Position = 0;
    var finalExtents = JfsExtentMap.Enumerate(archive).ToList();
    options.OnProgress?.Invoke(new DefragProgressEvent(
      "complete", 1, -1, -1, archive.Length, finalExtents, "Defragmentation complete"));
  }

  /// <summary>
  /// Enumerates the extents.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image)
    => JfsExtentMap.Enumerate(image);

  /// <summary>
  /// Zero-fills every block the allocation map reports as free — which is where
  /// a removed file's bytes stay until something else claims them. A volume that is damaged or was
  /// not unmounted cleanly is refused: there the map may be wrong.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true) {
    ArgumentNullException.ThrowIfNull(image);
    List<DefragBlockInfo> extents;
    using (var reader = new JfsReader(image)) {
      if (reader.FindWipeObstacle() is { } obstacle)
        throw new NotSupportedException($"JFS: the volume was left unchanged: {obstacle}.");
      extents = reader.Layout();
    }
    // The map is per block and says nothing about where a file ends inside its
    // last one, so there are no cluster tips to trim from it.
    image.Position = 0;
    return UnusedSpaceWiper.Wipe(image, extents, image.Length,
      wipeClusterTips: false, fileSizeLookup: null);
  }

}
