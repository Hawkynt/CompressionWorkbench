#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.MinixFs;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.MinixV1;

/// <summary>
/// Read-only descriptor for the original Minix v1 filesystem (1987,
/// Tanenbaum). 1024-byte blocks, 16-bit zone numbers, 32-byte inodes
/// (7 direct + 1 indirect + 1 double-indirect), magic 0x137F (14-byte
/// names) or 0x138F (30-byte names — Coherent variant). Predecessor to
/// Linux's ext filesystem family.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/blob/master/include/uapi/linux/minix_fs.h</c> — canonical on-disk structures (v1 layout + 0x137F/0x138F magics)</description></item>
///   <item><description>Tanenbaum &amp; Woodhull, "Operating Systems: Design and Implementation" — the original Minix FS design</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Minix_file_system</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
[FilesystemBlockMover(typeof(MinixV1BlockMover))]
public sealed class MinixV1FormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveDefragmentable, IFormatOptionsSchema, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {
  /// <summary>
  /// Minix v1 geometry (1024-byte blocks, 32-byte inodes) is fixed, but the
  /// on-disk directory-name width is a genuine format variant the writer
  /// honours: 14-byte names (magic 0x137F) or 30-byte names (magic 0x138F).
  /// Selecting "30" changes both the superblock magic and every directory
  /// entry's size.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new FormatOptionDescriptor(
      Key: "NameLength", DisplayName: "Directory Name Length", Kind: FormatOptionKind.Enum, Default: "14",
      AllowedValues: ["14", "30"],
      Description: "Directory-entry name width: 14 bytes (magic 0x137F) or 30 bytes (magic 0x138F)."),
  ];

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "MinixV1";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Minix V1 FS";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanModify | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".minix1";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".minix1"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    // V1 magic at superblock+16 == file offset 1040
    new([0x7F, 0x13], Offset: 1040, Confidence: 0.85),  // 0x137F: 14-char names
    new([0x8F, 0x13], Offset: 1040, Confidence: 0.85),  // 0x138F: 30-char names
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
  public string Description => "Minix v1 filesystem image (1987) — read-only.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => MinixOperations.List(MinixOperations.Open(stream, MinixMountedVersion.V1));

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link
  /// is written as a file that holds its target, a device as an empty one.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files)
    => MinixOperations.Extract(MinixOperations.Open(stream, MinixMountedVersion.V1), outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return MinixOperations.OpenEntry(MinixOperations.Open(archive, MinixMountedVersion.V1), entryName);
  }

  /// <summary>Native in-memory single-entry extraction routed through the bounded <see cref="OpenEntry"/>.</summary>
  public byte[] ExtractEntryToMemory(Stream archive, string entryName, string? password) {
    using var s = this.OpenEntry(archive, entryName, password);
    using var memoryStream = new MemoryStream();
    s.CopyTo(memoryStream);
    return memoryStream.ToArray();
  }

  /// <summary>
  /// Creates a fresh Minix v1 image holding the supplied inputs. Path
  /// separators in an input's archive name produce nested directory inodes,
  /// each with its own <c>"."</c>/<c>".."</c> entries.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    var longNames = options.GetOptionInt("NameLength", 14) == 30;
    using var w = new MinixV1Writer(output, leaveOpen: true, longNames: longNames);
    foreach (var (name, data) in FilesOnly(inputs))
      w.AddFile(name, data);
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
    var longNames = MinixOperations.NameLength(volume) == 30;
    return files => {
      using var image = new MemoryStream();
      using var writer = new MinixV1Writer(image, leaveOpen: true, longNames: longNames);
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
    using var writer = new MinixV1Writer(target, leaveOpen: true, longNames: MinixOperations.NameLength(source) == 30) {
      MakeSparse = options.MakeSparse,
      DeduplicateWithLinks = options.DeduplicateWithLinks,
    };
    MinixOperations.Rebuild(source, target, options, writer.AddFile, writer.Finish);
  }

  /// <inheritdoc />
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image)
    => MinixV1ExtentMap.Enumerate(image);

  /// <summary>
  /// Clears free blocks, what lies behind the end of files, and free inodes and names. Refused on
  /// damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => MinixOperations.Wipe(image, wipeClusterTips, wipeDeletedEntries);
}
