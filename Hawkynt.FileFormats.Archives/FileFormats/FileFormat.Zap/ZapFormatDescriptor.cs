#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.Zap;

/// <summary>
/// Amiga ZAP 1.41 disk archive (".zap", GREMLIN of MAYHEM, 1990): an 880 KiB floppy crunched in ten
/// blocks of eight cylinders. <c>disk.adf</c> is the floppy image, <c>banner.txt</c> the attached text
/// when present. Creation writes archives ZAP 1.41 unpacks; editing an archive is not offered.
///
/// References:
/// <list type="bullet">
///   <item><description><c>docs/ZAP-ON-DISK.md</c> — layout measured on ZAP 1.41 output</description></item>
///   <item><description>libxad's ZAP client (Stuart Caie, <c>libxad/amiga/source/clients/ZAP.c</c>)</description></item>
/// </list>
/// </summary>
public sealed class ZapFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable {
  private const string ImageName = "disk.adf";
  private const string BannerName = "banner.txt";

  public string Id => "Zap";
  public string DisplayName => "ZAP (Amiga)";
  public FormatCategory Category => FormatCategory.Archive;
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest | FormatCapabilities.CanCreate
    | FormatCapabilities.SupportsMultipleEntries;
  public string DefaultExtension => ".zap";
  public IReadOnlyList<string> Extensions => [".zap"];
  public IReadOnlyList<string> CompoundExtensions => [];
  public IReadOnlyList<MagicSignature> MagicSignatures => [new("ZAP V1.41"u8.ToArray(), Offset: 4, Confidence: 0.90)];
  public IReadOnlyList<FormatMethodInfo> Methods => [new("zap", "ZAP LZ77 + run-length")];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description => "Amiga ZAP floppy disk archive";

  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    try {
      var r = new ZapReader(stream);
      var entries = new List<ArchiveEntryInfo> {
        new(0, ImageName, ZapReader.Cylinders * ZapReader.CylinderSize, stream.CanSeek ? stream.Length : 0, "zap", false, false, null),
      };
      if (r.Banner is { } banner)
        entries.Add(new(1, BannerName, banner.Length, banner.Length, "zap", false, false, null));
      return entries;
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      var length = stream.CanSeek ? stream.Length : 0;
      return [new(0, "FULL.zap", length, length, "stored", false, false, null)];
    }
  }

  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var r = new ZapReader(stream);
    if (files is not { Length: > 0 } || MatchesFilter(ImageName, files))
      WriteFile(outputDir, ImageName, r.ExtractDisk());
    if (r.Banner is { } banner && (files is not { Length: > 0 } || MatchesFilter(BannerName, files)))
      WriteFile(outputDir, BannerName, banner);
  }

  /// <summary>
  /// Writes one 901,120-byte floppy image; an input named <c>banner.txt</c> becomes the attached text.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    var files = inputs.Where(i => !i.IsDirectory
      && !Path.GetFileName(i.ArchiveName).Equals("metadata.ini", StringComparison.OrdinalIgnoreCase)).ToArray();
    var banner = files.FirstOrDefault(i => Path.GetFileName(i.ArchiveName).Equals(BannerName, StringComparison.OrdinalIgnoreCase));
    var images = files.Where(i => !ReferenceEquals(i, banner)).ToArray();
    if (images.Length != 1)
      throw new ArgumentException("ZAP holds exactly one floppy image (plus an optional banner.txt).");
    var archive = ZapWriter.Write(images[0].ReadContent(), banner is null ? default : banner.ReadContent());
    output.Write(archive);
  }
}
