#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.MinixFs;

/// <summary>
/// R/W descriptor for Minix filesystem images (v1/v2/v3 superblock magics) —
/// the ext-family ancestor used by the Minix teaching OS and early Linux.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/blob/master/include/uapi/linux/minix_fs.h</c> — canonical on-disk structures for all versions</description></item>
///   <item><description><c>https://github.com/torvalds/linux/tree/master/fs/minix</c> — Linux reference implementation</description></item>
///   <item><description>Tanenbaum &amp; Woodhull, "Operating Systems: Design and Implementation" — the original Minix FS design</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Minix_file_system</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
public sealed class MinixFsFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveDefragmentable, ILayoutOptimizable, IFilesystemExtentMap, IFilesystemBlockMover, IWipeEmpty {
  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "MinixFs";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Minix FS";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".minix";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".minix", ".img"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new([0x5A, 0x4D], Offset: 1048, Confidence: 0.80f),  // v3: magic 0x4D5A at sb+24
    new([0x7F, 0x13], Offset: 1040, Confidence: 0.80f),  // v1 14-char names
    new([0x8F, 0x13], Offset: 1040, Confidence: 0.80f),  // v1 30-char names
    new([0x68, 0x24], Offset: 1040, Confidence: 0.80f),  // v2 14-char names
    new([0x78, 0x24], Offset: 1040, Confidence: 0.80f),  // v2 30-char names
  ];
  /// <summary>
  /// Gets the methods.
  /// </summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("minixfs", "Minix FS")];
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
  public string Description => "Minix file system image";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => MinixOperations.List(MinixOperations.Open(stream));

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link
  /// is written as a file that holds its target, a device as an empty one.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files)
    => MinixOperations.Extract(MinixOperations.Open(stream), outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return MinixOperations.OpenEntry(MinixOperations.Open(archive), entryName);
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
    using var w = new MinixFsWriter(output, leaveOpen: true);
    foreach (var (name, data) in FilesOnly(inputs))
      w.AddFile(name, data);
    w.Finish();
  }

  /// <summary>
  /// Two-pass streaming creation: pre-known per-input sizes drive the Minix v3
  /// zone allocation in pass 1; pass 2 writes the metadata image with each
  /// file's data zones left zero, then streams each input's bytes from its
  /// <see cref="Compression.Registry.Streaming.StreamingArchiveInput.OpenStream"/>
  /// factory into its first allocated zone via 64 KB chunks. The output is
  /// byte-identical to <see cref="Create"/> for the same inputs (Minix has no
  /// data checksums). Falls back to the buffered default when the target stream
  /// is not seekable. Note: Minix v3 caps a file at 7 direct zones (7168 bytes),
  /// so large-file streaming is bounded by that ceiling.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<Compression.Registry.Streaming.StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);

    var inputList = inputs.ToList();
    if (!output.CanSeek) {
      ((IArchiveCreatable)this).CreateFromStreams(output, inputList, options);
      return;
    }

    using var w = new MinixFsWriter(output, leaveOpen: true);
    foreach (var input in inputList) {
      if (input.IsDirectory) continue;
      w.AddStreamingFile(input.Name, input.Size, input.OpenStream);
    }
    w.Finish();
  }

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it. A full volume grows;
  /// it is laid out anew only when its tables are full and it has nothing that would be lost.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => MinixOperations.Add(archive, inputs, Builder(archive));

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it holds.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) => MinixOperations.Remove(archive, entryNames);

  private static Func<IReadOnlyList<(string Name, byte[] Data)>, byte[]> Builder(Stream volume) {
    var version = MinixMountedGeometry.Parse(volume, requireWhole: false);
    return files => {
      if (version.Version != MinixMountedVersion.V3)
        throw new NotSupportedException($"MINIX: the volume was left unchanged: a volume of {version.VersionName} cannot be laid out anew as one of MINIX v3.");
      using var image = new MemoryStream();
      using var writer = new MinixFsWriter(image, leaveOpen: true);
      foreach (var (name, data) in files) writer.AddFile(name, data);
      writer.Finish();
      return image.ToArray();
    };
  }

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Moves the blocks of files and links where the volume lies, and keeps the result only if
  /// every one reads as before. Links, devices, owners and times are not touched.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => MinixOperations.Defragment(archive, options, Builder(archive));

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output) => MinixOperations.Shrink(this, input, output);

  /// <summary>
  /// A zone pointer of zero names no zone, so a run of zeros need not be
  /// allocated; and the inode counts the names pointing at it, so identical
  /// files can share one copy under several of them.
  /// </summary>
  public LayoutReclaim ReclaimSupport => LayoutReclaim.Sparse | LayoutReclaim.HardLinks;

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(options);
    using var writer = new MinixFsWriter(target, leaveOpen: true) {
      MakeSparse = options.MakeSparse,
      DeduplicateWithLinks = options.DeduplicateWithLinks,
    };
    MinixOperations.Rebuild(source, target, options, writer.AddFile, writer.Finish);
  }

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false)
    => new MinixFsBlockMover().MoveExtent(image, srcOffset, dstOffset, length, zeroSource);

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
    => new MinixFsBlockMover().UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length);

  /// <inheritdoc />
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image)
    => MinixFsExtentMap.Enumerate(image);

  /// <summary>
  /// Clears free blocks, what lies behind the end of files, and free inodes and names. Refused on
  /// damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => MinixOperations.Wipe(image, wipeClusterTips, wipeDeletedEntries);
}
