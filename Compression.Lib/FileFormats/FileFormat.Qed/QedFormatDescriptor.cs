#pragma warning disable CS1591
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.Qed;

/// <summary>
/// QED (QEMU Enhanced Disk) image. Header (little-endian) after the 4-byte magic
/// <c>QED\0</c> (0x00444551): cluster_size (u32), table_size (u32, clusters),
/// header_size (u32, clusters), features (u64), compat_features (u64),
/// autoclear_features (u64), l1_table_offset (u64), image_size (u64),
/// backing_filename_offset (u32), backing_filename_size (u32).
///
/// <para>The disk is mapped by a two-level table: the L1 table holds offsets to
/// L2 tables, each L2 table holds offsets to data clusters. Unallocated entries
/// read back as zero. This descriptor surfaces <c>FULL.qed</c> verbatim, a
/// <c>metadata.ini</c> (virtual size, cluster/table geometry, backing file) and the
/// guest disk as <c>disk.raw</c>. Read-only. A damaged image is extracted as far as it
/// can be read, then reported as damaged. An image with a backing file holds only the
/// changes to that disk, so it gives no <c>disk.raw</c>.</para>
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://wiki.qemu.org/Features/QED</c> — QEMU wiki — QED feature page and specification</description></item>
///   <item><description><c>docs/interop/qed_spec.rst</c> in the QEMU source tree — on-disk layout</description></item>
/// </list>
/// </summary>
public sealed class QedFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations {
  private const string FullName = "FULL.qed";
  private const string MetadataName = "metadata.ini";
  private const string DiskName = "disk.raw";

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Qed";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "QEMU Enhanced Disk (QED)";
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
  public string DefaultExtension => ".qed";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".qed"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new([0x51, 0x45, 0x44, 0x00], Confidence: 0.95), // "QED\0"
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
    "QEMU Enhanced Disk (QED): two-level L1/L2 cluster-mapped sparse disk image; reconstructs disk.raw read-only.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var fullSize = SafeLength(stream);
    var entries = new List<ArchiveEntryInfo> {
      new(0, FullName, fullSize, fullSize, "Stored", false, false, null),
      new(1, MetadataName, 0, 0, "Stored", false, false, null),
    };
    if (TryOpen(stream, out _) is { BackingFile: null } image)
      entries.Add(new(2, DiskName, image.DiskLength, image.DiskLength, "Stored", false, false, null));
    return entries;
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="InvalidDataException">The image is damaged; what can be read is written all the same.</exception>
  /// <exception cref="NotSupportedException">The image holds no whole disk or uses an unknown feature; only <c>FULL.qed</c> and <c>metadata.ini</c> are written.</exception>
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
    if (!Wants(files, DiskName))
      return;
    if (image is null)
      ExceptionDispatchInfo.Throw(error!);

    if (image.BackingFile is { } backingFile) {
      if (image.Damage is { } overlayDamage)
        throw new InvalidDataException($"QED: the image is damaged: {overlayDamage}.");
      throw new NotSupportedException($"QED: this image holds only the changes to another disk image, \"{Printable(backingFile)}\", so there is no whole disk in it.");
    }

    using (var raw = CreateEntryFile(outputDir, DiskName))
      image.CopyTo(raw);
    if (image.Damage is { } damage)
      throw new InvalidDataException($"QED: the guest disk is written as far as it can be read; the image is damaged: {damage}.");
  }

  private static bool Wants(string[]? files, string name)
    => files == null || files.Length == 0 || MatchesFilter(name, files);

  private static QedImage? TryOpen(Stream stream, out Exception? error) {
    error = null;
    try {
      return new(stream);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      error = e;
      return null;
    }
  }

  private static string BuildMetadataIni(QedImage? image, Exception? error) {
    if (image is null)
      return $"[Qed]\nvalid=0\nreason={Printable(error!.Message)}\nparse_status=partial\n";

    var backingFile = image.BackingFile is { } name ? $"backing_file={Printable(name)}\n" : "";
    return string.Create(CultureInfo.InvariantCulture, $"""
      [Qed]
      valid=1
      cluster_size={image.ClusterSize}
      table_size_clusters={image.TableSize}
      header_size_clusters={image.HeaderSize}
      features=0x{image.Features:X}
      need_check={(image.NeedsCheck ? 1 : 0)}
      l1_table_offset={image.L1TableOffset}
      image_size={image.DiskLength}
      has_backing_file={(image.BackingFile is null ? 0 : 1)}
      {backingFile}parse_status={(image.Damage is null ? "ok" : "partial")}

      """).ReplaceLineEndings("\n");
  }

  private static string Printable(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));

  private static long SafeLength(Stream s) => s.CanSeek ? s.Length : 0;
}
