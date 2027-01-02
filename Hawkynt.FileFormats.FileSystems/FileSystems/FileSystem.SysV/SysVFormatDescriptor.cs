#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.SysV;

/// <summary>
/// R/W descriptor for AT&amp;T UNIX System V (s5fs) filesystem images.
/// Magic <c>0xFD187E20</c> at byte 1016 of the volume.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/tree/v6.6/fs/sysv</c> — Linux sysv driver (v6.6 LTS tree; the driver was removed from later kernels)</description></item>
///   <item><description>Maurice J. Bach, "The Design of the UNIX Operating System" (Prentice Hall, 1986) — s5fs internals</description></item>
///   <item><description>AT&amp;T "System V Interface Definition"</description></item>
/// </list>
/// </summary>
/// <remarks>
/// Reads and edits volumes with blocks of 512, 1024 and 2048 bytes, of either byte order, with
/// either form of the superblock, and behind a boot track. New ones have blocks of 1024 bytes and
/// the superblock of System V for the 386. The layout and its evidence are in
/// <c>docs/SYSV-ON-DISK.md</c>.
/// </remarks>
[FilesystemBlockMover(typeof(SysVBlockMover))]
public sealed class SysVFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveDefragmentable, IArchiveModifiable, IFormatOptionsSchema, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {
  /// <summary>
  /// The one thing to choose is the name of the volume, in the superblock field <c>s_fname[6]</c>.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor(
      Key: "VolumeLabel", DisplayName: "Volume Label", Kind: FormatOptionKind.String, Default: "",
      Description: "s5fs volume name stored in s_fname (max 6 ASCII chars)."),
  ];

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "SysV";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "UNIX System V FS";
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
  public string DefaultExtension => ".s5";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".s5", ".sysv"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new([0x20, 0x7E, 0x18, 0xFD], Offset: 1016, Confidence: 0.90),
    new([0xFD, 0x18, 0x7E, 0x20], Offset: 1016, Confidence: 0.90),  // big-endian
    // Behind the boot track of a diskette with 9, 15 or 18 sectors.
    new([0x20, 0x7E, 0x18, 0xFD], Offset: 9 * 1024 + 1016, Confidence: 0.85),
    new([0x20, 0x7E, 0x18, 0xFD], Offset: 15 * 1024 + 1016, Confidence: 0.85),
    new([0x20, 0x7E, 0x18, 0xFD], Offset: 18 * 1024 + 1016, Confidence: 0.85),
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
  public string Description => "AT&T UNIX System V (s5fs) volume: read, create and edit in place.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => S5Operations.List(stream, S5Family.SystemV);

  /// <summary>
  /// Extracts files, folders, links (as files that hold their target) and devices (as empty files).
  /// Every whole file is written before damage is reported.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files)
    => S5Operations.Extract(stream, S5Family.SystemV, outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return S5Operations.OpenEntry(archive, S5Family.SystemV, entryName);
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
  /// Creates a System V volume with blocks of 1024 bytes. Folders come from the paths of the files.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    using var w = new SysVWriter(output, leaveOpen: true);
    if (options.HasOption("VolumeLabel")) w.SetVolumeLabel(options.GetOption("VolumeLabel", ""));
    foreach (var (name, data) in FilesOnly(inputs)) w.AddFile(name, data);
    w.Finish();
  }

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it. A full volume grows;
  /// it is laid out anew only when its inodes are used up and it has nothing that would be lost.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => S5Operations.Add(archive, S5Family.SystemV, inputs);

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it holds.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) => S5Operations.Remove(archive, S5Family.SystemV, entryNames);

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Moves the blocks of files where the volume lies, builds the free list anew, and keeps the
  /// result only if every file reads as before.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => S5Operations.Defragment(archive, S5Family.SystemV, options);

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output) => S5Operations.Shrink(this, S5Family.SystemV, input, output);

  /// <summary>
  /// A block pointer of zero names no block, so a run of zeros need not be
  /// allocated; and the inode counts the names pointing at it, so identical
  /// files can share one copy under several of them.
  /// </summary>
  public LayoutReclaim ReclaimSupport => LayoutReclaim.Sparse | LayoutReclaim.HardLinks;

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options)
    => S5Operations.Rebuild(source, target, S5Family.SystemV, options);

  /// <summary>
  /// Enumerates the extents.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) => SysVExtentMap.Enumerate(image);

  /// <summary>
  /// Clears free blocks but those that hold the free list, what lies behind the end of files, and
  /// free inodes and names. Refused on damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => S5Operations.Wipe(image, S5Family.SystemV, wipeClusterTips, wipeDeletedEntries);
}
