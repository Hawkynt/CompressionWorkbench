#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Nilfs2;

/// <summary>
/// NILFS2 descriptor (continuous-snapshot log-structured filesystem, Linux mainline
/// since 2.6.30). Magic 0x3434 sits at superblock+6 (file offset 1030).
///
/// <para>Volumes of Linux and of this library are read, and changed as the Linux driver changes
/// them: with a new checkpoint at the end of the log, see <see cref="Nilfs2InPlaceModifier"/>.
/// Linux mounts created and changed volumes, reads the same files and writes to them.</para>
///
/// <para>Defragmenting, shrinking and changing the block size write a volume anew. Only its files and
/// folders would be kept, so this is done only when no other driver has written to it.</para>
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://nilfs.sourceforge.io/</c> — NILFS project home</description></item>
///   <item><description><c>https://www.kernel.org/doc/html/latest/filesystems/nilfs2.html</c> — kernel documentation</description></item>
///   <item><description><c>https://github.com/torvalds/linux/blob/master/include/uapi/linux/nilfs2_ondisk.h</c> — canonical on-disk structures</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/NILFS</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
public sealed class Nilfs2FormatDescriptor : IFormatDescriptor, IArchiveFormatOperations,
    IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveDefragmentable, IFormatOptionsSchema, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {

  /// <summary>
  /// Creation knobs. <c>BlockSize</c> is the NILFS2 block size (power of two in
  /// [1024, 65536], recorded in <c>s_log_block_size</c>): leave it at "auto" (0)
  /// to let the layout optimiser pick the legal size that minimises wasted tail
  /// padding for the file-set, or pin a value. <c>VolumeLabel</c> fills the 16-byte
  /// superblock label slot.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new("BlockSize", "Block size", FormatOptionKind.Enum, "0",
      AllowedValues: ["0", "1024", "2048", "4096", "8192", "16384", "32768", "65536"],
      Description: "NILFS2 block size in bytes (0 = auto-optimise for least padding slack; spec allows 1024..65536)."),
    new("VolumeLabel", "Volume label", FormatOptionKind.String, "",
      Description: "Up to 16 ASCII characters written into the superblock volume-label slot."),
  ];
  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Nilfs2";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "NILFS2";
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
  public string DefaultExtension => ".nilfs2";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".nilfs2", ".nilfs"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    // NILFS_SUPER_MAGIC == 0x3434, little-endian at superblock+6 == file offset 1030.
    new([0x34, 0x34], Offset: 1030, Confidence: 0.85),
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
  public string Description => "NILFS2, the log-structured filesystem of Linux with continuous snapshots. Volumes of Linux and of this library are read from their newest checkpoint, every log checked. Files are added, replaced and removed as the Linux driver does it, with a new checkpoint at the end of the log, so earlier checkpoints and snapshots stay and Linux mounts, reads and writes the result; the volume grows only when no segment is free. Created volumes are mounted and filled by Linux. Defragmenting and shrinking write a volume anew and are refused on those another driver has written to. Snapshots are kept but not listed.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new Nilfs2Reader(stream);
    return r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored", e.IsDirectory, false, e.LastModified)).ToList();
  }

  /// <summary>
  /// Writes every file and folder that can be read whole, then names what is damaged or not
  /// supported. A link is written as a file that holds its target.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var r = new Nilfs2Reader(stream);
    r.Verify();
    var selected = files == null ? r.Entries : r.Entries.Where(e => MatchesFilter(e.Name, files)).ToList();
    InvalidDataException? damaged = null;
    var damagedCount = 0;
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
      }
      using var output = CreateEntryFile(outputDir, e.Name);
      r.ExtractTo(e, output);
    }

    // Somebody who asked for some files only hears of the rest of the volume when it may be
    // the reason that one of them was not found.
    var concernsTree = files == null || selected.Count == 0;
    var missing = damagedCount == 1 ? "1 listed file was" : $"{damagedCount} listed files were";
    if (concernsTree && r.Damage is { } damage)
      throw new InvalidDataException($"NILFS2: the volume is damaged: {damage}. {missing} not written.", damaged);
    if (damaged is not null)
      throw new InvalidDataException($"{damaged.Message.TrimEnd('.')}. {missing} not written.", damaged);
    if (concernsTree && r.Unsupported is { } unsupported)
      throw new NotSupportedException($"NILFS2: {unsupported}.");
  }

  /// <summary>Creates a volume that Linux can mount and write to.</summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var writer = new Nilfs2Writer();
    var sizes = new List<long>();
    foreach (var input in inputs) {
      if (input.IsDirectory) {
        if (input.ArchiveName.Trim('/', '\\').Length > 0) writer.AddDirectory(input.ArchiveName);
        continue;
      }
      if (input.InMemoryContent is { } bytes) {
        writer.AddFile(input.ArchiveName, bytes);
        sizes.Add(bytes.LongLength);
        continue;
      }
      var path = input.FullPath;
      var length = new FileInfo(path).Length;
      writer.AddStreamingFile(input.ArchiveName, length, () => File.OpenRead(path));
      sizes.Add(length);
    }

    var label = options.GetOption("VolumeLabel", "");
    var blockSize = options.GetOptionInt("BlockSize", 0);
    writer.Build(output, blockSize > 0 ? blockSize : ChooseBlockSize(sizes), string.IsNullOrEmpty(label) ? null : label);
  }

  // ── IArchiveModifiable ────────────────────────────────────────────────

  /// <summary>Stores files and folders with a new checkpoint. A file that is there already is replaced.</summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => Nilfs2InPlaceModifier.Add(archive, inputs);

  /// <summary>Takes names away with a new checkpoint. Earlier checkpoints still have the files.</summary>
  public void Remove(Stream archive, string[] entryNames) => Nilfs2InPlaceModifier.Remove(archive, entryNames);

  /// <summary>
  /// Writes a volume anew, as small as its files allow. One that another driver has written to, or
  /// that would not get smaller, is passed on as it is.
  /// </summary>
  public void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    using var smaller = RebuildVerb.CreateScratchStream();
    try {
      Nilfs2Writer.Rebuild(input, smaller);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      smaller.SetLength(0);
    }
    Stream chosen = smaller.Length > 0 && smaller.Length < input.Length ? smaller : input;
    chosen.Position = 0;
    output.Position = 0;
    output.SetLength(0);
    chosen.CopyTo(output);
  }

  /// <summary>Writes a volume anew with every file in one piece and no earlier checkpoints, and keeps its length.</summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <inheritdoc cref="Defragment(Stream)"/>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    // The log begins at the front, and the driver goes on behind it, so the other modes end in the same layout.
    if (options.Mode is DefragMode.CarveHole)
      throw new NotSupportedException("NILFS2: a volume is written anew from the front, so no hole can be left in it.");

    options.OnProgress?.Invoke(new DefragProgressEvent("scanning", 0, 0, -1, archive.Length, this.EnumerateExtents(archive).ToList(), "Analysing layout"));
    RebuildInPlace(archive, options.CancellationToken.ThrowIfCancellationRequested);
    options.OnProgress?.Invoke(new DefragProgressEvent("complete", 1, -1, -1, archive.Length, this.EnumerateExtents(archive).ToList(), "Defragmentation complete"));
  }

  private static void RebuildInPlace(Stream archive, Action beforeWriting) {
    using var rebuilt = RebuildVerb.CreateScratchStream();
    Nilfs2Writer.Rebuild(archive, rebuilt, archive.Length);
    beforeWriting();
    rebuilt.Position = 0;
    archive.Position = 0;
    rebuilt.CopyTo(archive);
    archive.SetLength(rebuilt.Length);
    archive.Flush();
  }

  // ── ILayoutOptimizable ────────────────────────────────────────────────

  // Linux mounts no volume whose blocks are larger than a page.
  private static readonly int[] BlockCandidates = [1024, 2048, 4096];

  /// <summary>Small blocks waste less behind small files, but each takes an entry of 32 bytes in the address table and one in a map.</summary>
  private static int ChooseBlockSize(IReadOnlyList<long> fileSizes)
    => fileSizes.Sum() > 1 << 20 ? BlockCandidates[^1] : Compression.Core.Layout.LayoutOptimizerAdapter.SelectAllocationUnit(BlockCandidates, fileSizes);

  /// <inheritdoc />
  public LayoutAnalysis AnalyzeLayout(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (image.CanSeek) image.Position = 0;
    var reader = new Nilfs2Reader(image);
    var current = 1024 << (int)reader.LogBlockSize;
    var fileSizes = reader.Entries
      .Where(e => !e.IsDirectory && !e.IsSynthetic)
      .Select(e => e.Size).ToList();

    var optimal = ChooseBlockSize(fileSizes);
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
        : [$"Rebuild at {optimal}-byte blocks trims padding slack."],
    };
  }

  /// <inheritdoc />
  public void PatchInPlace(Stream image, LayoutPatch patch) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(patch);
    if (patch.VolumeLabel is { } label) {
      // Volume label lives at superblock + 0xA8 (the spec offset the encoder
      // writes and the reader parses). Editing it invalidates the superblock
      // CRC, so reseal s_sum afterwards over the first s_bytes with the stored
      // crc seed (Linux crc32_le).
      var sb = new byte[Nilfs2Superblock.Size];
      image.Position = 1024;
      if (image.Read(sb, 0, sb.Length) == sb.Length) {
        Array.Clear(sb, 0xA8, 16);
        var bytes = System.Text.Encoding.ASCII.GetBytes(label);
        bytes.AsSpan(0, Math.Min(bytes.Length, 16)).CopyTo(sb.AsSpan(0xA8));
        var seed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(0x0C));
        Nilfs2Superblock.FinalizeChecksum(sb, seed);
        image.Position = 1024;
        image.Write(sb, 0, sb.Length);
      }
    }
  }

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    int blockSize;
    using (var reader = new Nilfs2Reader(source))
      blockSize = options.UnitSize > 0 ? options.UnitSize : ChooseBlockSize([.. reader.Entries.Where(e => !e.IsDirectory && !e.IsSynthetic).Select(e => e.Size)]);
    Nilfs2Writer.Rebuild(source, target, blockSize: blockSize);
    options.OnProgress?.Invoke(target.Length, target.Length);
  }

  // ── IFilesystemExtentMap / IWipeEmpty ──────────────────────────────────

  /// <summary>
  /// Files, and everything else in use: superblocks, maps and tables, and what belongs to earlier
  /// checkpoints and snapshots.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    var result = new List<DefragBlockInfo>();
    try {
      if (image.CanSeek) image.Position = 0;
      using var reader = new Nilfs2Reader(image);
      if (reader.IsReadFromLog) return reader.Layout();
      foreach (var (offset, length) in reader.MetadataRegions)
        if (length > 0)
          result.Add(new DefragBlockInfo(offset, length, DefragBlockKind.MetadataReserved));
      var live = new HashSet<string>(StringComparer.Ordinal);
      foreach (var e in reader.Entries
                 .Where(x => x.Offset >= 0 && x.Size > 0 && !x.IsSynthetic)) {
        result.Add(new DefragBlockInfo(e.Offset, e.Size, DefragBlockKind.Used, e.Name));
        live.Add(e.Name);
      }
      // The checkpoint's copy of an embedded file counts as that file's bytes
      // only while the file is live; once it is gone, so is its claim on them.
      foreach (var (offset, length, name) in reader.LogFileRegions)
        if (live.Contains(name))
          result.Add(new DefragBlockInfo(offset, length, DefragBlockKind.Used, name));
      if (result.Count == 0 && image.Length > 0)
        result.Add(new DefragBlockInfo(0, Math.Min(4096, image.Length), DefragBlockKind.MetadataReserved));
    } catch {
      // An image we cannot parse claims nothing, and a wipe of it would zero
      // every byte — so say it has no known extents and let the caller decide.
      return [];
    }
    return result;
  }

  /// <summary>
  /// Zero-fills what no file and no checkpoint has a claim to. A volume that is damaged is refused:
  /// there the count of what is in use may be wrong. Earlier checkpoints keep what was deleted after
  /// them; on a volume that only this library has written to they are given up for that.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true) {
    ArgumentNullException.ThrowIfNull(image);
    var given = 0L;
    bool isRebuilt;
    using (var reader = new Nilfs2Reader(image)) {
      if (reader.FindWipeObstacle() is { } obstacle)
        throw new NotSupportedException($"NILFS2: the volume was left unchanged: {obstacle}.");
      // Where the directory of this library leads, the log still has what was removed, and Linux needs all of it.
      isRebuilt = reader.HasOwnDirectory || wipeDeletedEntries && reader is { CanBeRebuilt: true, Volume.Checkpoint: > 1 };
    }
    if (isRebuilt) {
      given = this.EnumerateExtents(image).Sum(e => e.Length);
      RebuildInPlace(image, () => { });
      given = Math.Max(0, given - this.EnumerateExtents(image).Sum(e => e.Length));
    }
    var extents = this.EnumerateExtents(image).ToList();
    if (extents.Count == 0) return 0; // or everything would be wiped
    return given + UnusedSpaceWiper.Wipe(image, extents, image.Length,
      wipeClusterTips: false, fileSizeLookup: null);
  }

}
