#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.Qnx4;

/// <summary>
/// R/W descriptor for volumes of QNX 4, which QNX 6 reads and writes too. There is no magic number: a
/// volume is known by the record of its root folder in block 1.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/blob/master/include/uapi/linux/qnx4_fs.h</c> — canonical on-disk structures</description></item>
///   <item><description><c>https://github.com/torvalds/linux/tree/master/fs/qnx4</c> — Linux reference implementation</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/QNX</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
/// <remarks>
/// Reads and edits volumes of any maker: folders, links, files in many pieces, names of up to 505
/// bytes. The layout and its evidence are in <c>docs/QNX4-ON-DISK.md</c>.
/// </remarks>
[FilesystemBlockMover(typeof(Qnx4BlockMover))]
public sealed class Qnx4FormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveDefragmentable, IArchiveModifiable, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {
  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Qnx4";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "QNX4 FS";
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
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".qnx4";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".qnx4", ".qnx"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    // QNX4 has no magic number. The Linux driver knows a volume by the first inode entry of block 1,
    // which is named "/" (fs/qnx4/inode.c, qnx4_checkroot). It also is a directory and in use.
    new(RootEntry(0x2F, 0x00, 0x40, 0x01), Offset: 0x200, Confidence: 0.80, Mask: RootEntry(0xFF, 0xFF, 0xF0, 0x01)),
  ];

  private static byte[] RootEntry(byte name, byte nameEnd, byte modeHigh, byte status) {
    var entry = new byte[Qnx4Layout.InodeSize];
    entry[Qnx4Layout.InName] = name;
    entry[Qnx4Layout.InName + 1] = nameEnd;
    entry[Qnx4Layout.InMode + 1] = modeHigh;
    entry[Qnx4Layout.InStatus] = status;
    return entry;
  }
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
  public string Description => "QNX 4 volume (1991-2001, QNX Software Systems): read, create and edit in place.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => Qnx4Operations.List(stream);

  /// <summary>
  /// Extracts files, folders, links (as files that hold their target) and devices (as empty files).
  /// Every whole file is written before damage is reported.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) => Qnx4Operations.Extract(stream, outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return Qnx4Operations.OpenEntry(archive, entryName);
  }

  /// <summary>
  /// Performs the extract entry to memory operation.
  /// </summary>
  public byte[] ExtractEntryToMemory(Stream archive, string entryName, string? password) {
    using var s = this.OpenEntry(archive, entryName, password);
    using var memoryStream = new MemoryStream();
    s.CopyTo(memoryStream);
    return memoryStream.ToArray();
  }

  /// <summary>
  /// Creates a volume as QNX lays it out, without a boot program. Folders come from the paths of the files.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new Qnx4Writer();
    foreach (var info in inputs) {
      if (info.IsDirectory) continue;
      // Only the length is needed to lay the volume out; reading a large input
      // into a byte[] would cap the volume at what an array can hold.
      if (info.InMemoryContent is { } bytes) w.AddFile(info.ArchiveName, bytes);
      else w.AddStreamingFile(info.ArchiveName, new FileInfo(info.FullPath).Length, () => File.OpenRead(info.FullPath));
    }
    w.WriteTo(output);
  }

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it, all or none. A full volume grows;
  /// where its bitmap cannot, it is laid out anew if it loses nothing by that.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => Qnx4Operations.Add(archive, [.. FormatHelpers.FilesOnly(inputs)]);

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it holds.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) => Qnx4Operations.Remove(archive, entryNames);

  /// <summary>
  /// Enumerates the extents.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    return Qnx4Operations.Layout(image);
  }

  /// <summary>
  /// Clears free blocks, what lies behind the end of files, and free records. Refused on damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => Qnx4Operations.Wipe(image, wipeClusterTips, wipeDeletedEntries);

  /// <inheritdoc />
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Moves the blocks of files where the volume lies, and keeps the result only if every file reads as before.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => Qnx4Operations.Defragment(archive, options);

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output) => Qnx4Operations.Shrink(input, output);

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options) => Qnx4Operations.Rebuild(source, target, options);
}
