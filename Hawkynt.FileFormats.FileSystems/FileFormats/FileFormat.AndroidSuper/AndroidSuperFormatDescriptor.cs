#pragma warning disable CS1591
using Compression.Core.DiskImage;
using Compression.Registry;
using Compression.Registry.Streaming;
using FileFormat.AndroidSparse;

namespace FileFormat.AndroidSuper;

/// <summary>
/// Android logical partitions: the <c>super</c> partition of Android 10 and later. Each logical
/// partition is one entry, <c>name.img</c> as <c>lpunpack</c> names it; <c>metadata.ini</c> renders
/// the geometry, groups and attributes.
/// </summary>
/// <remarks>
/// <para>Contents are read and written in place, never through memory. Create equals AOSP's
/// <c>lpmake</c>, an added or replaced partition <c>lpadd</c>, byte for byte. A removed partition's
/// contents are wiped.</para>
/// <para>Specification: <c>docs/ANDROID-SUPER-ON-DISK.md</c>; AOSP <c>system/core/fs_mgr/liblp</c>
/// (Apache-2.0), converted.</para>
/// </remarks>
public sealed class AndroidSuperFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable,
    IArchiveModifiable, ISyntheticEntryNames {

  private const string SparseExtension = ".simg";

  private static readonly IReadOnlySet<string> Synthetic = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SuperIni.FileName };

  public string Id => "AndroidSuper";
  public string DisplayName => "Android logical partitions";
  public FormatCategory Category => FormatCategory.Archive;
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries;
  public string DefaultExtension => ".super";
  public IReadOnlyList<string> Extensions => [".super"];
  public IReadOnlyList<string> CompoundExtensions => [];

  /// <summary>The geometry's magic and struct size: behind the reserved 4 KiB, in its copy, or leading a super_empty.img.</summary>
  public IReadOnlyList<MagicSignature> MagicSignatures { get; } = [.. new[] {
    SuperGeometry.ReservedBytes, SuperGeometry.ReservedBytes + SuperGeometry.AreaSize, 0,
  }.Select(offset => new MagicSignature([.. "gDla"u8, SuperGeometry.StructSize, 0, 0, 0], Offset: offset, Confidence: 0.97))];

  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description => "Android super partition (dynamic partitions, liblp): system, vendor, product, ... as lpmake lays them out";
  public IReadOnlySet<string> SyntheticEntryNames => Synthetic;

  // ── read ─────────────────────────────────────────────────────────────

  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var image = SuperImage.Open(stream);
    var ini = SuperIni.Render(image).Length;
    return [
      new(0, SuperIni.FileName, ini, ini, "stored", false, false, null),
      .. image.Entries().Select((e, i) => new ArchiveEntryInfo(i + 1, e.Name, e.Partition.Size,
        e.Partition.Extents.Where(x => x.Type == SuperExtent.Linear).Sum(x => x.Sectors) * SuperMetadata.SectorSize,
        image.Unavailable(e) is null ? "stored" : "stored (unavailable)", false, false, null, Kind: "logical-partition")),
    ];
  }

  /// <summary>Extracts the partitions. One that cannot be read does not keep the others back; it is reported at the end.</summary>
  /// <exception cref="IOException">A wanted partition could not be read.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var image = SuperImage.Open(stream);
    if (Wanted(SuperIni.FileName))
      FormatHelpers.WriteFile(outputDir, SuperIni.FileName, SuperIni.Render(image));
    var unread = new List<string>();
    foreach (var entry in image.Entries().Where(e => Wanted(e.Name))) {
      if (image.Unavailable(entry) is { } reason) {
        unread.Add($"'{entry.Name[..^SuperImage.Extension.Length]}': {reason}");
        continue;
      }
      using var source = image.OpenPartition(entry);
      using var target = FormatHelpers.CreateEntryFile(outputDir, entry.Name);
      source.CopyTo(target, 1 << 20);
    }
    if (unread.Count > 0)
      throw new IOException("Android super: not extracted: partition " + string.Join("; partition ", unread) + ".");

    bool Wanted(string name) => files is not { Length: > 0 } || FormatHelpers.MatchesFilter(name, files);
  }

  /// <summary>Opens a partition in place.</summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
    var image = SuperImage.Open(archive);
    var name = entryName.Replace('\\', '/');
    if (name.Equals(SuperIni.FileName, StringComparison.OrdinalIgnoreCase))
      return new MemoryStream(SuperIni.Render(image), writable: false);
    return image.OpenPartition(image.Entries().Find(e => e.Name == name)
      ?? throw new FileNotFoundException($"Android super: there is no partition '{entryName}'."));
  }

  // ── create ───────────────────────────────────────────────────────────

  /// <summary>
  /// Builds an image from partition images named <c>name.img</c> and, optionally, a
  /// <c>metadata.ini</c> as extracted; without one, <c>lpmake</c>'s usual parameters and a device of
  /// the size its <c>--device-size auto</c> gives. Android sparse images are expanded, and may be named <c>name.simg</c>.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) => Create(output, Sources(inputs));

  public void CreateFromStreams(Stream target, IEnumerable<StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(inputs);
    Create(target, [.. inputs.Where(i => !i.IsDirectory).Select(i => (i.Name, FilePayload.FromStream(i.Size, i.OpenStream)))]);
  }

  private static void Create(Stream output, List<(string Name, FilePayload Data)> sources) {
    ArgumentNullException.ThrowIfNull(output);
    var ini = TakeSettings(sources);
    var parts = NamedParts(sources);
    var order = ini.PartitionNames.Distinct().Select((name, index) => (name, index)).ToDictionary(x => x.name, x => x.index);
    parts = [.. parts.OrderBy(p => order.GetValueOrDefault(p.Name, int.MaxValue))];

    var metadata = ini.NewMetadata([.. parts.Select(p => p.Data.Size)]);
    var placed = new List<(SuperPartition Partition, FilePayload Data)>();
    foreach (var (name, data) in parts) {
      var (attributes, group) = ini.PartitionSettings(name, metadata, 0, (0, 0));
      placed.Add((metadata.Allocate(name, attributes, group, data.Size), data));
    }

    // Sequential, so any output will do: new partitions lie in ascending order.
    var position = 0L;
    var geometry = metadata.Geometry;
    var tables = metadata.Serialize();
    Zeros(SuperGeometry.ReservedBytes);
    Bytes(geometry.Serialize());
    Bytes(geometry.Serialize());
    for (var copy = 0; copy < 2 * geometry.SlotCount; ++copy) {
      Bytes(tables);
      Zeros(geometry.MetadataMaxSize - tables.Length);
    }
    foreach (var (partition, data) in placed) {
      using var source = data.Open();
      foreach (var extent in partition.Extents) {
        Zeros(extent.FirstSector * SuperMetadata.SectorSize - position);
        position += CopyPadded(source, output, extent.Sectors * SuperMetadata.SectorSize);
      }
    }
    Zeros(metadata.Devices[0].Size - position);
    return;

    void Bytes(byte[] data) {
      output.Write(data);
      position += data.Length;
    }
    void Zeros(long count) => position += CopyPadded(Stream.Null, output, count);
  }

  // ── modify ───────────────────────────────────────────────────────────

  /// <summary>
  /// Adds partitions, or replaces those of the same name keeping their group and attributes. A
  /// <c>metadata.ini</c> among the inputs sets group and attributes of the partitions added with it.
  /// Android sparse images are expanded. Nothing is written unless everything fits and is sound.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    var (image, metadata) = OpenForEdit(archive);
    var sources = Sources(inputs);
    var ini = TakeSettings(sources);
    var parts = NamedParts(sources);
    if (parts.Count == 0)
      return;

    var freed = new List<SuperExtent>();
    var replaced = new Dictionary<string, SuperPartition>();
    foreach (var (name, _) in parts)
      if (metadata.Partitions.Find(p => SuperMetadata.EffectiveName(p, image.MainSlot) == name) is { } old) {
        metadata.Partitions.Remove(old);
        replaced.Add(name, old);
        freed.AddRange(old.Extents);
      }
    var placed = new List<(SuperPartition Partition, FilePayload Data)>();
    foreach (var (name, data) in parts) {
      var old = replaced.GetValueOrDefault(name);
      var (attributes, group) = ini.PartitionSettings(name, metadata, image.MainSlot, (old?.Attributes ?? 0, old?.Group ?? 0));
      placed.Add((metadata.Allocate(old?.Name ?? name, attributes, group, data.Size), data));
    }
    var tables = metadata.Serialize();

    foreach (var (partition, data) in placed) {
      using var source = data.Open();
      foreach (var extent in partition.Extents) {
        archive.Position = extent.FirstSector * SuperMetadata.SectorSize;
        CopyPadded(source, archive, extent.Sectors * SuperMetadata.SectorSize);
      }
    }
    archive.Flush();
    Commit(archive, metadata, tables, freed);
  }

  /// <summary>Removes partitions and wipes their contents; the groups stay.</summary>
  public void Remove(Stream archive, string[] entryNames) {
    ArgumentNullException.ThrowIfNull(entryNames);
    var (image, metadata) = OpenForEdit(archive);
    var names = entryNames.Select(PartitionName).ToHashSet();
    var removed = metadata.Partitions.FindAll(p => names.Contains(SuperMetadata.EffectiveName(p, image.MainSlot)));
    if (removed.Count == 0)
      return;
    metadata.Partitions.RemoveAll(removed.Contains);
    Commit(archive, metadata, metadata.Serialize(), removed.SelectMany(p => p.Extents));
  }

  /// <summary>Removes every partition; geometry, groups and device stay.</summary>
  public void Purge(Stream archive) => this.Remove(archive, [.. this.List(archive, null).Skip(1).Select(e => e.Name)]);

  private static (SuperImage Image, SuperMetadata Metadata) OpenForEdit(Stream archive) {
    ArgumentNullException.ThrowIfNull(archive);
    if (!archive.CanRead || !archive.CanWrite || !archive.CanSeek)
      throw new ArgumentException("Android super editing requires a readable, writable, seekable stream.", nameof(archive));
    var image = SuperImage.Open(archive);
    if (image.IsEmptyImage)
      throw new NotSupportedException("Android super: a super_empty.img holds definitions only; create an image to put contents in.");
    if (image.Main.Devices.Count > 1)
      throw new NotSupportedException("Android super: a set over several block devices is read-only.");
    var tables = image.Main.Serialize();
    if (image.Slots.Count != image.Geometry.SlotCount || image.Slots.Any(s => s is null || !s.Serialize().AsSpan().SequenceEqual(tables)))
      throw new NotSupportedException("Android super: the metadata slots differ (an update was installed, or one is damaged); an edit would have to give one of them up.");
    return (image, image.Main);
  }

  /// <summary>Writes the metadata to every slot, copies first, then wipes what no partition uses any more.</summary>
  private static void Commit(Stream archive, SuperMetadata metadata, byte[] tables, IEnumerable<SuperExtent> freed) {
    var area = new byte[metadata.Geometry.MetadataMaxSize];
    tables.CopyTo(area, 0);
    foreach (var copy in new[] { 1, 0 }) {
      for (var slot = 0; slot < metadata.Geometry.SlotCount; ++slot) {
        archive.Position = metadata.Geometry.MetadataOffset(slot, copy);
        archive.Write(area);
      }
      archive.Flush();
    }

    foreach (var extent in freed.Where(e => e.Type == SuperExtent.Linear)) {
      var start = extent.FirstSector;
      foreach (var used in metadata.LinearExtents(0).Append(new(0, SuperExtent.Linear, extent.End, 0))) {
        var end = Math.Min(used.FirstSector, extent.End);
        ExtentCopy.Zero(archive, start * SuperMetadata.SectorSize, (end - start) * SuperMetadata.SectorSize);
        start = Math.Max(start, used.End);
      }
    }
  }

  // ── inputs ───────────────────────────────────────────────────────────

  private static List<(string Name, FilePayload Data)> Sources(IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(inputs);
    return [.. inputs.Where(i => !i.IsDirectory).Select(i => (i.ArchiveName, i.InMemoryContent is { } content
      ? FilePayload.FromBytes(content)
      : FilePayload.FromStream(new FileInfo(i.FullPath).Length, () => File.OpenRead(i.FullPath))))];
  }

  /// <summary>Takes the <c>metadata.ini</c> out of the inputs.</summary>
  private static SuperIni TakeSettings(List<(string Name, FilePayload Data)> sources) {
    var index = sources.FindIndex(s => s.Name.Equals(SuperIni.FileName, StringComparison.OrdinalIgnoreCase));
    if (index < 0)
      return SuperIni.Parse([]);
    var data = sources[index].Data.ToArray();
    sources.RemoveAt(index);
    return SuperIni.Parse(data);
  }

  private static string PartitionName(string entryName) => PartitionName(entryName, SuperImage.Extension);

  private static string PartitionName(string entryName, string otherExtension)
    => new[] { SuperImage.Extension, otherExtension }.FirstOrDefault(e => entryName.EndsWith(e, StringComparison.OrdinalIgnoreCase)) is { } extension
      ? entryName[..^extension.Length]
      : entryName;

  /// <summary>The partitions the inputs make. A sparse image counts as the image it expands to, as for <c>lpmake</c> and <c>lpadd</c>.</summary>
  private static List<(string Name, FilePayload Data)> NamedParts(List<(string Name, FilePayload Data)> sources) {
    var parts = sources.ConvertAll(source => Expanded(source) is { } image
      ? (Name: SuperIni.CheckedName(PartitionName(source.Name, SparseExtension)), Data: image)
      : (Name: SuperIni.CheckedName(PartitionName(source.Name)), source.Data));
    return parts.GroupBy(p => p.Name).FirstOrDefault(g => g.Count() > 1) is { } twice
      ? throw new ArgumentException($"Android super: there are two inputs for partition '{twice.Key}'.")
      : parts;
  }

  private static FilePayload? Expanded((string Name, FilePayload Data) source) {
    try {
      return AndroidSparseImage.TryExpand(source.Data);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      throw new ArgumentException($"Android super: '{source.Name}' cannot be used. {e.Message}", e);
    }
  }

  /// <summary>Copies <paramref name="length"/> bytes; zeros follow where the source ends.</summary>
  private static long CopyPadded(Stream source, Stream target, long length) {
    var buffer = new byte[(int)Math.Min(1 << 20, Math.Max(0, length))];
    for (var left = length; left > 0;) {
      var chunk = buffer.AsSpan(0, (int)Math.Min(left, buffer.Length));
      chunk[source.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false)..].Clear();
      target.Write(chunk);
      left -= chunk.Length;
    }
    return Math.Max(0, length);
  }
}
