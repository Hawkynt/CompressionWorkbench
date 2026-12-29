#pragma warning disable CS1591
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Compression.Core.DiskImage;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.BochsDisk;

/// <summary>
/// Bochs "Redolog" disk image: a 512-byte header, a catalog with one u32 per guest extent
/// (<c>0xFFFFFFFF</c> = not allocated), then the extents, each behind a bitmap that marks which
/// of its sectors were ever written. All numbers are little-endian.
///
/// <para>This descriptor surfaces a verbatim <c>FULL.redolog</c>, a <c>metadata.ini</c>, the
/// guest disk of a "Growing" image as <c>disk.raw</c> and the files in its partitions.
/// Read-only. A damaged image is extracted as far as it can be read, then reported as damaged.
/// "Undoable" and "Volatile" images hold only the changes to another disk image, so they give
/// no <c>disk.raw</c>.</para>
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/bochs-emu/Bochs</c> — canonical Bochs source — <c>iodev/hdimage/hdimage.h</c> defines the redolog header</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Bochs</c> — background</description></item>
/// </list>
/// </summary>
public sealed class BochsDiskFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations {
  private const string FullName = "FULL.redolog";
  private const string MetadataName = "metadata.ini";
  private const string DiskName = "disk.raw";

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "BochsDisk";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Bochs Redolog Disk";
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
  public string DefaultExtension => ".redolog";
  // Generic extensions (.img) would collide; rely on the strong leading magic.
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".redolog"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new("Bochs Virtual HD Image"u8.ToArray(), Confidence: 0.97),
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
    "Bochs Redolog growing disk: catalog + per-extent bitmap; reconstructs disk.raw read-only.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var fullSize = SafeLength(stream);
    var entries = new List<ArchiveEntryInfo> {
      new(0, FullName, fullSize, fullSize, "Stored", false, false, null),
      new(1, MetadataName, 0, 0, "Stored", false, false, null),
    };

    // Route the reconstructed guest disk through the partition-aware lister so
    // its MBR/GPT/APM partitions and inner filesystems browse — exactly like the
    // VHD descriptor. The lazy catalog-backed stream avoids materialising the disk.
    if (TryOpen(stream, out _) is { } image) {
      using (var guest = new BochsGuestDiskStream(stream, image)) {
        entries.Add(new ArchiveEntryInfo(entries.Count, DiskName, guest.Length, guest.Length,
          "Stored", false, false, null));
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
  /// <exception cref="NotSupportedException">The image holds no whole disk or is of a version we do not know; only <c>FULL.redolog</c> and <c>metadata.ini</c> are written.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    if (Wants(files, FullName)) {
      using var full = CreateEntryFile(outputDir, FullName);
      stream.Position = 0;
      stream.CopyTo(full);
    }

    var image = TryOpen(stream, out var error);
    if (Wants(files, MetadataName))
      WriteFile(outputDir, MetadataName, Encoding.UTF8.GetBytes(BuildMetadataIni(image, error)));

    // The views above need no guest disk, so a defect of it is no reason to refuse them.
    var isDiskWanted = files is not { Length: > 0 } || files.Any(f => !MatchesFilter(FullName, [f]) && !MatchesFilter(MetadataName, [f]));
    if (image is null) {
      if (isDiskWanted)
        ExceptionDispatchInfo.Throw(error!);
      return;
    }

    using var guest = new BochsGuestDiskStream(stream, image);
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
      throw new InvalidDataException($"Bochs: the guest disk is written as far as it can be read; the image is damaged: {damage}.");
  }

  private static bool Wants(string[]? files, string name)
    => files == null || files.Length == 0 || MatchesFilter(name, files);

  private static BochsImage? TryOpen(Stream stream, out Exception? error) {
    error = null;
    try {
      return new(stream);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      error = e;
      return null;
    }
  }

  private static string BuildMetadataIni(BochsImage? image, Exception? error)
    => image is null
      ? $"[BochsDisk]\nvalid=0\nreason={string.Concat(error!.Message.Select(c => char.IsControl(c) ? ' ' : c))}\nparse_status=partial\n"
      : string.Create(CultureInfo.InvariantCulture, $"""
        [BochsDisk]
        valid=1
        type={image.Type}
        subtype={image.Subtype}
        version=0x{image.Version:X8}
        catalog_entries={image.CatalogEntries}
        bitmap_bytes={image.BitmapBytes}
        extent_bytes={image.ExtentBytes}
        disk_size={image.DiskLength}
        extents_in_use={image.ExtentsInUse}
        parse_status={(image.Damage is null ? "ok" : "partial")}

        """).ReplaceLineEndings("\n");

  private static long SafeLength(Stream s) => s.CanSeek ? s.Length : 0;
}
