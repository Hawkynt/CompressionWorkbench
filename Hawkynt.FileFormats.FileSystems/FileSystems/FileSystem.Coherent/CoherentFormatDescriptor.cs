#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.SysV;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.Coherent;

/// <summary>
/// R/W descriptor for volumes of Coherent, the UNIX-like system of Mark Williams Company.
/// It has no magic number: its usual names are what it is found by, and any other volume is read
/// when the format is asked for.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/tree/v6.8/fs/sysv</c> — Linux sysv driver; it looks for the names in the superblock, but then reads the boot block in its place</description></item>
///   <item><description>Mark Williams Company, "COHERENT Manual" — <c>filsys.h</c>, <c>ino.h</c>, <c>mkfs</c></description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Coherent_(operating_system)</c> — overview</description></item>
/// </list>
/// </summary>
/// <remarks>
/// The layout and its evidence are in <c>docs/SYSV-ON-DISK.md</c>.
/// </remarks>
[FilesystemBlockMover(typeof(CoherentBlockMover))]
public sealed class CoherentFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveDefragmentable, IArchiveModifiable, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {
  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Coherent";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Coherent FS";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".coh";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".coh", ".coherent"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    // There is no magic number. These are the names that mkfs gives a volume and its pack, and
    // those on the diskettes of Coherent 4.0, as far as Linux knows a volume by them too.
    new([.. "nonamenopack"u8], Offset: 512 + 484, Confidence: 0.85),
    new([.. "xxxxx xxxxx\n"u8], Offset: 512 + 484, Confidence: 0.85),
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
  public string Description => "Coherent volume of Mark Williams Company: read, create and edit in place.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => S5Operations.List(stream, S5Family.Coherent);

  /// <summary>
  /// Extracts files, folders, links (as files that hold their target) and devices (as empty files).
  /// Every whole file is written before damage is reported.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files)
    => S5Operations.Extract(stream, S5Family.Coherent, outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return S5Operations.OpenEntry(archive, S5Family.Coherent, entryName);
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
  /// Creates a Coherent volume with blocks of 512 bytes. Folders come from the paths of the files.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    using var w = new CoherentWriter(output, leaveOpen: true);
    foreach (var (name, data) in FilesOnly(inputs)) w.AddFile(name, data);
    w.Finish();
  }

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it. A full volume grows;
  /// it is laid out anew only when its inodes are used up and it has nothing that would be lost.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => S5Operations.Add(archive, S5Family.Coherent, inputs);

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it holds.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) => S5Operations.Remove(archive, S5Family.Coherent, entryNames);

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Moves the blocks of files where the volume lies, builds the free list anew, and keeps the
  /// result only if every file reads as before.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => S5Operations.Defragment(archive, S5Family.Coherent, options);

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output) => S5Operations.Shrink(this, S5Family.Coherent, input, output);

  /// <summary>
  /// A block pointer of zero names no block, so a run of zeros need not be
  /// allocated; and the inode counts the names pointing at it, so identical
  /// files can share one copy under several of them.
  /// </summary>
  public LayoutReclaim ReclaimSupport => LayoutReclaim.Sparse | LayoutReclaim.HardLinks;

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options)
    => S5Operations.Rebuild(source, target, S5Family.Coherent, options);

  /// <summary>
  /// Enumerates the extents.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) => CoherentExtentMap.Enumerate(image);

  /// <summary>
  /// Clears free blocks but those that hold the free list, what lies behind the end of files, and
  /// free inodes and names. Refused on damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => S5Operations.Wipe(image, S5Family.Coherent, wipeClusterTips, wipeDeletedEntries);
}
