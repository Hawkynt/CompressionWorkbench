#pragma warning disable CS1591
using Compression.Core.DiskImage;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.ReiserFs;

/// <summary>
/// Descriptor for ReiserFS v3 filesystem images (superblock at offset 65536).
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/torvalds/linux/tree/v6.6/fs/reiserfs</c> — Linux reference implementation (v6.6 LTS tree; the driver was removed from later kernels)</description></item>
///   <item><description>reiserfsprogs (<c>mkreiserfs</c> / <c>debugreiserfs</c>) — canonical userspace tooling</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/ReiserFS</c> — Wikipedia article</description></item>
/// </list>
/// </summary>
[FilesystemBlockMover(typeof(ReiserFsBlockMover))]
public sealed class ReiserFsFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveWriteConstraints, IArchiveDefragmentable, IFormatOptionsSchema, ILayoutOptimizable, IFilesystemExtentMap, IWipeEmpty {

  // ── IFormatOptionsSchema ────────────────────────────────────────────────

  /// <summary>
  /// The one tunable the writer honours: the volume label written into the
  /// superblock <c>s_label</c> field (16 bytes) via <see cref="ReiserFsWriter.Label"/>
  /// and read back as <c>ReiserFsReader.Label</c>. The 4&#160;KB block size and
  /// R5 hash are fixed by the v3.6 layout, so they are not exposed.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    FilesystemSchemaPresets.VolumeLabel(maxChars: 16),
  ];

  // R/W write constraints — ReiserFS has no inherent ceiling; real mkfs.reiserfs minimum ≈ 128 MB.
  /// <summary>
  /// Gets the max total archive size.
  /// </summary>
  public long? MaxTotalArchiveSize => null;
  /// <summary>
  /// Gets the min total archive size.
  /// </summary>
  public long? MinTotalArchiveSize => 128L * 1024 * 1024;
  /// <summary>
  /// Gets the accepted inputs description.
  /// </summary>
  public string AcceptedInputsDescription => "ReiserFS v3.6 filesystem image; full multi-leaf S+tree with nested directories and INDIRECT-item file bodies.";
  /// <summary>
  /// Performs the can accept operation.
  /// </summary>
  public bool CanAccept(ArchiveInputInfo input, out string? reason) { reason = null; return true; }

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "ReiserFs";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "ReiserFS";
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
  public string DefaultExtension => ".reiserfs";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".reiserfs"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new("ReIsErFs"u8.ToArray(), Offset: 65536 + 52, Confidence: 0.95),
    new("ReIsEr2Fs"u8.ToArray(), Offset: 65536 + 52, Confidence: 0.95),
    new("ReIsEr3Fs"u8.ToArray(), Offset: 65536 + 52, Confidence: 0.95),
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
  /// Reads volumes of format 3.5 and 3.6 with any hash and block size, and changes them in place;
  /// makes volumes of format 3.6 with blocks of 4 KiB.
  /// </summary>
  public string Description => "ReiserFS v3 filesystem image";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) => ReiserFsOperations.List(stream);

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link
  /// is written as a file that holds its target, a device as an empty one.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) => ReiserFsOperations.Extract(stream, outputDir, files);

  /// <summary>
  /// Opens a file as a stream that ends where the file does. It is empty if there is no such file.
  /// The content is held in a scratch file that goes with the stream.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    return ReiserFsOperations.OpenEntry(archive, entryName);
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
    var w = new ReiserFsWriter();
    var label = options?.GetOption("VolumeLabel", "") ?? "";
    if (!string.IsNullOrEmpty(label))
      w.Label = label;
    foreach (var i in inputs) {
      if (i.IsDirectory) {
        w.AddDirectory(i.ArchiveName);
        continue;
      }
      w.AddFile(i.ArchiveName, i.ReadContent());
    }
    w.WriteTo(output);
  }

  /// <summary>
  /// Two-pass streaming creation. ReiserFS v3.6 has NO block checksums by
  /// design, so file bodies are fully streamable. Bodies above the writer's
  /// DIRECT/tail threshold (1 KiB) become INDIRECT items backed by dedicated
  /// data blocks: pass 1 builds the S+tree with those data-block runs left zero;
  /// pass 2 seeks to each run and copies its bytes from
  /// <see cref="Compression.Registry.Streaming.StreamingArchiveInput.OpenStream"/>
  /// in 64 KiB chunks. Tail-packed bodies ≤ 1 KiB live inside shared leaves, so
  /// the writer reads those small bodies up front (a bounded read). The output
  /// is byte-identical to <see cref="Create"/> for the same inputs. Falls back
  /// to the buffered default on a non-seekable target.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<Compression.Registry.Streaming.StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var w = new ReiserFsWriter();
    if (!output.CanSeek) {
      foreach (var input in inputs) {
        if (input.IsDirectory) {
          w.AddDirectory(input.Name);
          continue;
        }
        using var src = input.OpenStream();
        using var ms = new MemoryStream();
        src.CopyTo(ms);
        w.AddFile(input.Name, ms.ToArray());
      }
      w.WriteTo(output);
      return;
    }
    foreach (var input in inputs) {
      if (input.IsDirectory) {
        w.AddDirectory(input.Name);
        continue;
      }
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
  /// Moves the blocks of files where the volume lies, and keeps the result only if every file reads
  /// as before. Links, devices, owners, times and attributes are not touched. Refused on volumes
  /// that are damaged or were not unmounted.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) => ReiserFsOperations.Defragment(archive, options, Rebuild);

  private static void Rebuild(Stream archive, DefragOptions options) {
    ReiserFsWriter? writer = null;
    Stream? target = null;
    var spill = new List<string>();
    var (label, folders) = ReiserFsOperations.LabelAndFolders(archive);
    try {
      DefragRebuilder.RebuildStreaming(archive, options,
        readEntries: ReiserFsOperations.ReadFiles,
        beginWrite: s => {
          writer = new ReiserFsWriter { Label = label };
          folders.ForEach(writer.AddDirectory);
          target = s;
        },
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

  /// <summary>Makes a volume as small as its files allow. One that would lose something, or not become smaller, is passed on as it is.</summary>
  public void Shrink(Stream input, Stream output) => ReiserFsOperations.Shrink(this, input, output);

  /// <summary>Lays a volume out anew with its label, folders and files. Refused where anything else would be lost.</summary>
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    ReiserFsOperations.RequireRebuildable(source, "only its files would be kept");
    var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["VolumeLabel"] = ReiserFsOperations.LabelAndFolders(source).Label };
    foreach (var (key, value) in options.Parameters ?? new Dictionary<string, string>()) parameters[key] = value;
    RebuildVerb.RebuildToStream(source, target, this, this, parameters);
  }

  /// <summary>
  /// Adds (or replaces by name) files where the volume lies, whoever made it. A full volume grows.
  /// Refused on volumes that are damaged or were not unmounted.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(inputs);
    ReiserFsEditor.Edit(archive, editor => {
      foreach (var input in inputs)
        if (input.IsDirectory) editor.AddFolder(input.ArchiveName);
        else editor.Add(input.ArchiveName, input.ReadContent());
    });
  }

  /// <summary>
  /// Removes names where the volume lies. A file goes with its last name, a folder with all it
  /// holds; the blocks they had are cleared.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) {
    ArgumentNullException.ThrowIfNull(entryNames);
    ReiserFsEditor.Edit(archive, editor => {
      foreach (var name in entryNames) editor.Remove(name);
    });
  }

  // ── IFilesystemExtentMap / IWipeEmpty ──────────────────────────────────

  /// <summary>
  /// What every block holds: the files by their names, everything else as not movable, and what is
  /// free. A volume that cannot be read claims nothing.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    try {
      using var volume = new ReiserFsVolume(image);
      return volume.Layout();
    } catch (InvalidDataException) {
      return [];
    }
  }

  /// <summary>
  /// Clears free blocks, what lies behind the end of files, and old names and small files in the
  /// tree and in the log. Refused on volumes that are damaged or were not unmounted.
  /// </summary>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true, bool wipeDeletedEntries = true)
    => ReiserFsOperations.Wipe(image, wipeClusterTips, wipeDeletedEntries);
}
