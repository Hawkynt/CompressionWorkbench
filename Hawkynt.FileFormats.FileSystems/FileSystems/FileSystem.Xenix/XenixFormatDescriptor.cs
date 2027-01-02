#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.SysV;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Xenix;

/// <summary>
/// Descriptor for Microsoft/SCO Xenix System V filesystem images.
/// Magic <c>0x002B5544</c> at byte 2040 of the volume. Reads, creates and edits volumes with
/// blocks of 1024 bytes. The layout and its evidence are in <c>docs/SYSV-ON-DISK.md</c>.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/tree/v6.6/fs/sysv</c> — Linux sysv driver matching the Xenix magic (v6.6 LTS tree; removed from later kernels)</description></item>
///   <item><description>SCO "XENIX System V" development and operations documentation (vendor manuals)</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Xenix</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
[FilesystemBlockMover(typeof(XenixBlockMover))]
public sealed class XenixFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveDefragmentable, IArchiveModifiable, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {
  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Xenix";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Xenix FS";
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
  public string DefaultExtension => ".xnx";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".xnx", ".family"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new([0x44, 0x55, 0x2B, 0x00], Offset: 2040, Confidence: 0.70),
    new([0x00, 0x2B, 0x55, 0x44], Offset: 2040, Confidence: 0.70),  // big-endian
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
  public string Description => "Microsoft/SCO Xenix volume: read, create and edit in place.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => S5Operations.List(stream, S5Family.Xenix);

  /// <summary>
  /// Extracts files, folders, links (as files that hold their target) and devices (as empty files).
  /// Every whole file is written before damage is reported.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files)
    => S5Operations.Extract(stream, S5Family.Xenix, outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return S5Operations.OpenEntry(archive, S5Family.Xenix, entryName);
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
  /// Creates a Xenix volume with blocks of 1024 bytes. Folders come from the paths of the files.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    using var w = new XenixWriter(output, leaveOpen: true);
    foreach (var (name, data) in FilesOnly(inputs)) w.AddFile(name, data);
    w.Finish();
  }

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it. A full volume grows;
  /// it is laid out anew only when its inodes are used up and it has nothing that would be lost.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => S5Operations.Add(archive, S5Family.Xenix, inputs);

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it holds.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) => S5Operations.Remove(archive, S5Family.Xenix, entryNames);

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Moves the blocks of files where the volume lies, builds the free list anew, and keeps the
  /// result only if every file reads as before.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => S5Operations.Defragment(archive, S5Family.Xenix, options);

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output) => S5Operations.Shrink(this, S5Family.Xenix, input, output);

  /// <summary>
  /// A block pointer of zero names no block, so a run of zeros need not be
  /// allocated; and the inode counts the names pointing at it, so identical
  /// files can share one copy under several of them.
  /// </summary>
  public LayoutReclaim ReclaimSupport => LayoutReclaim.Sparse | LayoutReclaim.HardLinks;

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options)
    => S5Operations.Rebuild(source, target, S5Family.Xenix, options);

  /// <summary>
  /// Enumerates the extents.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) => XenixExtentMap.Enumerate(image);

  /// <summary>
  /// Clears free blocks but those that hold the free list, what lies behind the end of files, and
  /// free inodes and names. Refused on damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => S5Operations.Wipe(image, S5Family.Xenix, wipeClusterTips, wipeDeletedEntries);
}
