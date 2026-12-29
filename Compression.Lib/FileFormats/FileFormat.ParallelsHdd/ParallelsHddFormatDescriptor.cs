#pragma warning disable CS1591
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Compression.Core.DiskImage;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.ParallelsHdd;

/// <summary>
/// Parallels expandable disk image (<c>.hds</c> data file inside a <c>.hdd</c> bundle), both
/// kinds: <c>WithoutFreeSpace</c>, whose block allocation table (BAT) counts in sectors, and
/// <c>WithouFreSpacExt</c>, whose BAT counts in clusters. A BAT entry of 0 means the cluster is
/// not allocated and reads as zeros.
///
/// <para>This descriptor surfaces a verbatim <c>FULL.hds</c>, a <c>metadata.ini</c>
/// (geometry, cluster size, clusters in use), the guest disk as <c>disk.raw</c> and the files
/// in its partitions. Read-only. A damaged image is extracted as far as it can be read, then
/// reported as damaged.</para>
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/qemu/qemu/blob/master/docs/interop/parallels.rst</c> — QEMU's independent documentation of the Parallels expanding-disk layout</description></item>
///   <item><description><c>https://www.qemu.org</c> — QEMU — maintained implementation (parallels block driver)</description></item>
/// </list>
/// </summary>
public sealed class ParallelsHddFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations {
  private const string FullName = "FULL.hds";
  private const string MetadataName = "metadata.ini";
  private const string DiskName = "disk.raw";

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "ParallelsHdd";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Parallels Disk (HDS)";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".hds";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".hds"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new("WithoutFreeSpace"u8.ToArray(), Confidence: 0.9),
    new("WithouFreSpacExt"u8.ToArray(), Confidence: 0.9),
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
  public string Description =>
    "Parallels expandable disk (.hds): WithoutFreeSpace/WithouFreSpacExt header + geometry + BAT of " +
    "u32 offsets. Surfaces FULL.hds, metadata.ini and a BAT-reconstructed disk.raw. Read-only.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var fullSize = SafeLength(stream);
    var entries = new List<ArchiveEntryInfo> {
      new(0, FullName, fullSize, fullSize, "Stored", false, false, null, Kind: "Track"),
      new(1, MetadataName, 0, 0, "Stored", false, false, null, Kind: "Tag"),
    };

    // Route the reconstructed guest disk through the partition-aware lister so
    // its MBR/GPT/APM partitions and inner filesystems browse — exactly like the
    // VHD descriptor. The lazy BAT-backed stream avoids materialising the disk.
    if (TryOpen(stream, out _) is { } image) {
      using (var guest = new ParallelsGuestDiskStream(stream, image)) {
        entries.Add(new ArchiveEntryInfo(entries.Count, DiskName, guest.Length, guest.Length,
          "Stored", false, false, null, Kind: "Track"));
        try {
          guest.Position = 0;
          if (PartitionedDiskLister.List(guest, password) is { } partitioned)
            foreach (var e in partitioned)
              entries.Add(e with { Index = entries.Count });
        } catch {
          // Partition/inner-FS enumeration failed — the raw views above still stand.
        }
      }
    }
    return entries;
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="InvalidDataException">The image is damaged; what can be read is written all the same.</exception>
  /// <exception cref="NotSupportedException">The image is of a version we do not know; only <c>FULL.hds</c> and <c>metadata.ini</c> are written.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    if (Wants(files, FullName)) {
      using var full = CreateEntryFile(outputDir, FullName);
      stream.Position = 0;
      stream.CopyTo(full);
    }

    var image = TryOpen(stream, out var error);
    if (Wants(files, MetadataName))
      WriteFile(outputDir, MetadataName, Encoding.UTF8.GetBytes(BuildMetadataIni(image)));

    // The views above need no guest disk, so a defect of it is no reason to refuse them.
    var isDiskWanted = files is not { Length: > 0 } || files.Any(f => !MatchesFilter(FullName, [f]) && !MatchesFilter(MetadataName, [f]));
    if (image is null) {
      if (isDiskWanted)
        ExceptionDispatchInfo.Throw(error!);
      return;
    }

    using var guest = new ParallelsGuestDiskStream(stream, image);
    if (Wants(files, DiskName)) {
      using var raw = CreateEntryFile(outputDir, DiskName);
      guest.CopyTo(raw);
    }

    // Partition-aware extraction into PartitionN_/ subdirectories.
    try {
      guest.Position = 0;
      PartitionedDiskLister.Extract(guest, outputDir, password, files);
    } catch {
      // best effort — the raw views above are already written
    }

    if (isDiskWanted && image.Damage is { } damage)
      throw new InvalidDataException($"Parallels: the guest disk is written as far as it can be read; the image is damaged: {damage}.");
  }

  private static bool Wants(string[]? files, string name)
    => files == null || files.Length == 0 || MatchesFilter(name, files);

  private static ParallelsImage? TryOpen(Stream stream, out Exception? error) {
    error = null;
    try {
      return new(stream);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      error = e;
      return null;
    }
  }

  private static string BuildMetadataIni(ParallelsImage? image)
    => image is null
      ? "[ParallelsHdd]\nvalid=0\nparse_status=partial\n"
      : string.Create(CultureInfo.InvariantCulture, $"""
        [ParallelsHdd]
        valid=1
        magic={image.Magic}
        version={image.Version}
        heads={image.Heads}
        cylinders={image.Cylinders}
        block_size_sectors={image.ClusterSectors}
        image_size_sectors={image.DiskLength / ParallelsImage.SectorSize}
        bat_entries={image.BatEntries}
        data_start_sector={image.DataSector}
        flags=0x{image.Flags:X}
        left_open={(image.WasLeftOpen ? 1 : 0)}
        disk_size_bytes={image.DiskLength}
        blocks_in_use={image.ClustersInUse}
        parse_status={(image.Damage is null ? "ok" : "partial")}

        """).ReplaceLineEndings("\n");

  private static long SafeLength(Stream s) => s.CanSeek ? s.Length : 0;
}
