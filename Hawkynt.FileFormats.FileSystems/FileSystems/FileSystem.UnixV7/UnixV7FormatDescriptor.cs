#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.SysV;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.UnixV7;

/// <summary>
/// Seventh Edition UNIX file system (PDP-11, 1979): read, create and edit in place.
/// <para>
/// The volume has no magic number, so it is never claimed by content sniffing:
/// it is found by its <c>.v7</c> extension or selected by id. Devices are listed as
/// empty files. Volumes of the port to the 8086, which is little-endian, are read and edited too.
/// The layout and its evidence are in <c>docs/SYSV-ON-DISK.md</c>.
/// </para>
/// <para>References:</para>
/// <list type="bullet">
///   <item><description>V7 <c>sys/h/filsys.h</c>, <c>ino.h</c>, <c>dir.h</c>, <c>fblk.h</c> and <c>cmd/mkfs.c</c> (The Unix Heritage Society archive)</description></item>
///   <item><description>Linux <c>fs/sysv</c> (<c>v7</c> file-system type) — the oracle the writer is checked against</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Version_7_Unix</c></description></item>
/// </list>
/// </summary>
[FilesystemBlockMover(typeof(UnixV7BlockMover))]
public sealed class UnixV7FormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveWriteConstraints, IArchiveShrinkable, IArchiveDefragmentable, IArchiveModifiable, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {

  public string Id => "UnixV7";
  public string DisplayName => "UNIX V7 file system";
  public FormatCategory Category => FormatCategory.Archive;
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  public string DefaultExtension => ".v7";
  public IReadOnlyList<string> Extensions => [".v7"];
  public IReadOnlyList<string> CompoundExtensions => [];
  public IReadOnlyList<MagicSignature> MagicSignatures => [];
  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description => "Seventh Edition UNIX (PDP-11) volume: read, create and edit in place";

  public long? MaxTotalArchiveSize => (long)UnixV7Layout.MaxVolumeBlocks * UnixV7Layout.BlockSize;
  public long? MinTotalArchiveSize => null;
  public string AcceptedInputsDescription => "Files and directories with path components of 1–14 bytes in UTF-8.";

  public bool CanAccept(ArchiveInputInfo input, out string? reason) {
    ArgumentNullException.ThrowIfNull(input);
    foreach (var part in input.ArchiveName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
      if (UnixV7Writer.Reject(part) is { } why) { reason = why; return false; }
    reason = null;
    return true;
  }

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => S5Operations.List(stream, S5Family.V7);

  /// <summary>
  /// Extracts files, folders, links (as files that hold their target) and devices (as empty files).
  /// Every whole file is written before damage is reported.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files)
    => S5Operations.Extract(stream, S5Family.V7, outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return S5Operations.OpenEntry(archive, S5Family.V7, entryName);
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

  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new UnixV7Writer();
    foreach (var i in inputs) {
      if (i.IsDirectory) w.AddDirectory(i.ArchiveName, i.Metadata?.LastWriteTimeUtc?.UtcDateTime);
      else w.AddFile(i.ArchiveName, i.ReadContent(), i.Metadata?.LastWriteTimeUtc?.UtcDateTime ?? LastWrite(i));
    }
    output.Write(w.Build());
  }

  private static DateTime? LastWrite(ArchiveInputInfo input)
    => input.InMemoryContent == null && File.Exists(input.FullPath) ? File.GetLastWriteTimeUtc(input.FullPath) : null;

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it. A full volume grows;
  /// it is laid out anew only when its inodes are used up and it has nothing that would be lost.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) => S5Operations.Add(archive, S5Family.V7, inputs);

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it holds.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) => S5Operations.Remove(archive, S5Family.V7, entryNames);

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Moves the blocks of files where the volume lies, builds the free list anew, and keeps the
  /// result only if every file reads as before.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => S5Operations.Defragment(archive, S5Family.V7, options);

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output) => S5Operations.Shrink(this, S5Family.V7, input, output);

  /// <summary>
  /// A block pointer of zero names no block, so a run of zeros need not be
  /// allocated; and the inode counts the names pointing at it, so identical
  /// files can share one copy under several of them.
  /// </summary>
  public LayoutReclaim ReclaimSupport => LayoutReclaim.Sparse | LayoutReclaim.HardLinks;

  /// <inheritdoc />
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options)
    => S5Operations.Rebuild(source, target, S5Family.V7, options);

  /// <summary>
  /// Enumerates the extents.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) => UnixV7ExtentMap.Enumerate(image);

  /// <summary>
  /// Clears free blocks but those that hold the free list, what lies behind the end of files, and
  /// free inodes and names. Refused on damaged volumes.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => S5Operations.Wipe(image, S5Family.V7, wipeClusterTips, wipeDeletedEntries);
}
