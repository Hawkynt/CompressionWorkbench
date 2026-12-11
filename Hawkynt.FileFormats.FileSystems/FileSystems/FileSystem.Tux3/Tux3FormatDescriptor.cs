#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Tux3;

/// <summary>
/// Native metadata descriptor for the linux-tux3 research filesystem.
/// </summary>
/// <remarks>
/// The descriptor recognises native linux-tux3 disk-format revisions, parses the packed big-endian
/// superblock, and uses the native inode tree, allocation-bitmap data tree, and replayable allocation
/// log records to prove free/allocated block runs. Active structural tree-log records deliberately
/// disable the in-volume allocation map until structural replay is implemented.
///
/// <para>New 2015-06-01 volumes are created by <see cref="Tux3Writer" />, laid out as the
/// linux-tux3 kernel lays out what it writes; existing ones are edited in place by
/// <see cref="Tux3Editor" />, which commits each edit as one more delta in the log. Both are
/// proven by that kernel mounting the result. Defragment remains withheld.</para>
/// </remarks>
public sealed class Tux3FormatDescriptor :
  IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveModifiable, IArchiveRenamable, ISyntheticEntryNames,
  IFilesystemExtentMap, IArchiveShrinkable {

  private static readonly HashSet<string> SyntheticNames =
    new(StringComparer.OrdinalIgnoreCase) { "FULL.tux3", "metadata.ini", "superblock.bin" };

  /// <inheritdoc />
  public IReadOnlySet<string> SyntheticEntryNames => SyntheticNames;

  /// <inheritdoc />
  public string Id => "Tux3";

  /// <inheritdoc />
  public string DisplayName => "TUX3";

  /// <inheritdoc />
  public FormatCategory Category => FormatCategory.Archive;

  /// <inheritdoc />
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest | FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;

  /// <inheritdoc />
  public string DefaultExtension => ".tux3";

  /// <inheritdoc />
  public IReadOnlyList<string> Extensions => [".tux3"];

  /// <inheritdoc />
  public IReadOnlyList<string> CompoundExtensions => [];

  /// <inheritdoc />
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new(Tux3Reader.Magic2015, Offset: Tux3Reader.SuperblockOffset, Confidence: 0.99),
    new(Tux3Reader.Magic, Offset: Tux3Reader.SuperblockOffset, Confidence: 0.99),
    new(Tux3Reader.Legacy2012Magic, Offset: Tux3Reader.SuperblockOffset, Confidence: 0.95),
  ];

  /// <inheritdoc />
  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];

  /// <inheritdoc />
  public string? TarCompressionFormatId => null;

  /// <inheritdoc />
  public AlgorithmFamily Family => AlgorithmFamily.Archive;

  /// <inheritdoc />
  public string Description =>
    "TUX3 version-tree research filesystem — 2015-06-01 volumes read whole (log replay, directories, files, symlinks) " +
    "created as the linux-tux3 kernel lays them out, and edited in place as one more logged delta; " +
    "older revisions: superblock, allocation-tree and journal parsing.";

  /// <inheritdoc />
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    using var reader = new Tux3Reader(stream);
    return reader.Entries.Select((entry, index) => new ArchiveEntryInfo(
      index, entry.Name, entry.Size, entry.Size, "Stored", entry.IsDirectory, false,
      entry.Node is { } node ? DateTime.UnixEpoch.AddTicks(node.ModifiedNanoseconds / 100) : null,
      IsSymlink: entry.Node?.IsSymlink ?? false, LinkTarget: entry.Node?.LinkTarget)).ToList();
  }

  /// <inheritdoc />
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    var writer = new Tux3Writer();
    if (inputs is not null)
      foreach (var input in inputs) {
        var name = input.ArchiveName.Replace('\\', '/').Trim('/');
        if (name.Length == 0) continue;
        var metadata = ToMetadata(input.Metadata);
        if (input.IsDirectory) writer.AddDirectory(name, metadata);
        else writer.AddFile(name, input.InMemoryContent ?? File.ReadAllBytes(input.FullPath), metadata);
      }
    writer.Write(output);
  }

  /// <inheritdoc />
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(inputs);
    Edit(archive, editor => {
      foreach (var input in inputs) {
        var name = input.ArchiveName.Replace('\\', '/').Trim('/');
        if (name.Length == 0) continue;
        var metadata = ToMetadata(input.Metadata);
        if (input.IsDirectory) editor.AddDirectory(name, metadata);
        else editor.AddFile(name, input.InMemoryContent ?? File.ReadAllBytes(input.FullPath), metadata);
      }
    });
  }

  /// <inheritdoc />
  public void Remove(Stream archive, string[] entryNames) {
    ArgumentNullException.ThrowIfNull(entryNames);
    Edit(archive, editor => {
      var removed = new List<string>();
      foreach (var raw in entryNames.Select(static n => n.Replace('\\', '/').Trim('/')).Where(static n => n.Length > 0).OrderBy(static n => n.Length)) {
        // A name below a directory already removed went with it.
        if (removed.Any(r => raw.StartsWith(r + "/", StringComparison.Ordinal))) continue;
        // A name nothing has is passed over, as every editing descriptor does.
        if (editor.Remove(raw)) removed.Add(raw);
      }
    });
  }

  /// <inheritdoc />
  public void Rename(Stream source, Stream destination, IReadOnlyList<ArchiveRename> renames) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(destination);
    ArgumentNullException.ThrowIfNull(renames);
    source.Position = 0;
    List<string> names;
    using (var reader = new Tux3Reader(source)) names = [.. reader.Entries.Select(static e => e.Name)];
    var map = ArchiveRenames.Resolve(renames, names);
    source.Position = 0;
    destination.Position = 0;
    destination.SetLength(0);
    source.CopyTo(destination);
    // Only the outermost moved name is renamed; what lies below a moved directory moves with it.
    var outermost = map.Where(m => !map.Keys.Any(k => m.Key.StartsWith(k + "/", StringComparison.Ordinal))).ToList();
    Edit(destination, editor => {
      foreach (var (from, to) in outermost) editor.Rename(from, to);
    });
  }

  /// <summary>
  /// One edit as one delta. The volume is read back afterwards; should it not read, the previous
  /// superblock is put back, which returns the volume to its state before the edit (everything the
  /// edit wrote went to blocks that were free).
  /// </summary>
  private static void Edit(Stream archive, Action<Tux3Editor> edit) {
    ArgumentNullException.ThrowIfNull(archive);
    var before = new byte[Tux3Reader.SuperblockOffset];
    archive.Position = Tux3Reader.SuperblockOffset;
    archive.ReadExactly(before);
    var editor = new Tux3Editor(archive);
    edit(editor);
    editor.Commit();
    try {
      archive.Position = 0;
      using var check = new Tux3Reader(archive);
      _ = check.Entries.Count;
    } catch (Exception ex) when (ex is InvalidDataException or IOException) {
      archive.Position = Tux3Reader.SuperblockOffset;
      archive.Write(before);
      archive.Flush();
      throw new InvalidDataException("Tux3: the edited volume did not read back; the edit was rolled back.", ex);
    }
  }

  private static Tux3Writer.Metadata? ToMetadata(ArchiveEntryMetadata? metadata) {
    if (metadata is null) return null;
    long? mtime = metadata.LastWriteTimeUtc is { } t ? (t.ToUnixTimeMilliseconds() * 1_000_000 + t.Ticks % TimeSpan.TicksPerMillisecond * 100) : null;
    return new Tux3Writer.Metadata(metadata.UnixMode is { } mode ? mode & 0xFFF : null, metadata.UnixUserId ?? 0, metadata.UnixGroupId ?? 0, mtime);
  }

  /// <inheritdoc />
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var reader = new Tux3Reader(stream);
    foreach (var entry in reader.Entries) {
      if (entry.IsDirectory) continue;
      if (files is { Length: > 0 } && !MatchesFilter(entry.Name, files)) continue;

      var target = Path.Combine(outputDir, entry.Name.Replace('/', Path.DirectorySeparatorChar));
      Directory.CreateDirectory(Path.GetDirectoryName(target) ?? outputDir);
      using var output = File.Create(target);
      reader.ExtractTo(entry, output);
    }
  }

  /// <summary>
  /// Enumerates only byte ranges proven by native metadata. When the allocation bitmap and active
  /// allocation-only journal records are trustworthy, allocated runs stay metadata-reserved and
  /// unallocated runs are exposed as Free. Otherwise the declared volume remains reserved wholesale.
  /// Bytes physically appended beyond the declared TUX3 volume are always outside the filesystem.
  /// Invalid, unrepresentable, or truncated volume metadata reserves the complete physical image.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanRead || !image.CanSeek)
      return [];

    var imageLength = image.Length;
    try {
      using var reader = new Tux3Reader(image);
      if (!TryGetDeclaredVolumeLength(reader, out var volumeLength))
        return ReserveWholeImage(imageLength);

      // A volume declaring more blocks than the image physically holds is truncated. Its allocation
      // map describes blocks that are not there, so nothing inside it is provable and the complete
      // physical image stays reserved. An exactly-sized volume is healthy and keeps the map path.
      if (volumeLength > imageLength)
        return ReserveWholeImage(imageLength);

      var extents = new List<DefragBlockInfo>();
      // A 2015-06-01 volume: the allocation the next mount's replay arrives at, which is what the
      // editor allocates from (structural log records included).
      if (reader.Revision == "2015-06-01" && Tux3Editor.AllocationRuns(image) is { } replayed) {
        var blockSize = 1L << reader.BlockBits;
        foreach (var (start, count, used) in replayed)
          extents.Add(new DefragBlockInfo(checked((long)start * blockSize), checked((long)count * blockSize),
            used ? DefragBlockKind.MetadataReserved : DefragBlockKind.Free,
            used ? "TUX3 allocated blocks (bitmap + replayed log)" : "TUX3 free blocks (bitmap + replayed log)"));
      } else if (reader.AllocationMapValid && reader.AllocationRuns.Count > 0) {
        var blockSize = 1UL << reader.BlockBits;
        foreach (var run in reader.AllocationRuns) {
          if (run.BlockCount == 0 || run.StartBlock > (ulong)long.MaxValue / blockSize ||
              run.BlockCount > (ulong)long.MaxValue / blockSize)
            return ReserveWholeImage(imageLength);

          var offset = run.StartBlock * blockSize;
          var length = run.BlockCount * blockSize;
          if (offset > (ulong)volumeLength || length > (ulong)volumeLength - offset)
            return ReserveWholeImage(imageLength);

          extents.Add(new DefragBlockInfo(
            (long)offset,
            (long)length,
            run.IsAllocated ? DefragBlockKind.MetadataReserved : DefragBlockKind.Free,
            run.IsAllocated
              ? "TUX3 allocated blocks (ownership unresolved)"
              : "TUX3 free blocks (bitmap + journal)"));
        }
      } else if (volumeLength > 0) {
        extents.Add(new DefragBlockInfo(
          0,
          volumeLength,
          DefragBlockKind.MetadataReserved,
          "TUX3 volume (allocation map unresolved)"));
      }

      if (volumeLength < imageLength)
        extents.Add(new DefragBlockInfo(
          volumeLength,
          imageLength - volumeLength,
          DefragBlockKind.Free,
          "Trailing bytes outside TUX3 volume"));

      return extents;
    } catch (InvalidDataException) {
      return ReserveWholeImage(imageLength);
    } catch (IOException) {
      return ReserveWholeImage(imageLength);
    }
  }

  /// <summary>
  /// Removes only bytes beyond the volume size declared by <c>volblocks * blocksize</c>.
  /// Malformed, truncated, or arithmetically invalid images are copied through unchanged.
  /// </summary>
  public void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    if (!input.CanRead || !input.CanSeek)
      throw new ArgumentException("TUX3 shrink requires a readable, seekable input stream.", nameof(input));
    if (!output.CanWrite || !output.CanSeek)
      throw new ArgumentException("TUX3 shrink requires a writable, seekable output stream.", nameof(output));
    if (ReferenceEquals(input, output))
      throw new ArgumentException("TUX3 shrink requires distinct input and output streams.", nameof(output));

    var copyLength = input.Length;
    try {
      using var reader = new Tux3Reader(input);
      if (TryGetDeclaredVolumeLength(reader, out var volumeLength) && volumeLength <= input.Length)
        copyLength = volumeLength;
    } catch (InvalidDataException) {
      // Total operation: malformed input is copied through unchanged.
    } catch (IOException) {
      // Total operation: an unreadable metadata surface is copied through unchanged.
    }

    input.Position = 0;
    output.Position = 0;
    output.SetLength(0);
    CopyPrefix(input, output, copyLength);
  }

  private static bool TryGetDeclaredVolumeLength(Tux3Reader reader, out long length) {
    length = 0;
    // The reference format reserves a 4 KiB superblock area as the maximum block size.
    // Treat larger shifts as corrupt rather than trusting them for destructive maintenance.
    if (!reader.ValidSuperblock || reader.VolBlocks == 0 || reader.BlockBits > 12)
      return false;

    var blockSize = 1UL << reader.BlockBits;
    if (reader.VolBlocks > (ulong)long.MaxValue / blockSize)
      return false;

    var declared = reader.VolBlocks * blockSize;
    if (declared < Tux3Reader.SuperblockOffset + Tux3Reader.DiskSuperSize)
      return false;

    length = (long)declared;
    return true;
  }

  private static IEnumerable<DefragBlockInfo> ReserveWholeImage(long imageLength)
    => imageLength == 0
      ? []
      : [new DefragBlockInfo(0, imageLength, DefragBlockKind.MetadataReserved, "TUX3 image (volume boundary unresolved)")];

  private static void CopyPrefix(Stream input, Stream output, long count) {
    var buffer = new byte[128 * 1024];
    while (count > 0) {
      var requested = (int)Math.Min(buffer.Length, count);
      var read = input.Read(buffer, 0, requested);
      if (read <= 0)
        throw new EndOfStreamException("TUX3 input ended before the expected image boundary.");
      output.Write(buffer, 0, read);
      count -= read;
    }
  }
}
