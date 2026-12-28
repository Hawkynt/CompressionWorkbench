#pragma warning disable CS1591
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Compression.Core.DiskImage;
using Compression.Registry;
using Compression.Registry.Streaming;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.AndroidSparse;

/// <summary>
/// Android sparse image (<c>.simg</c> / <c>.img</c>), the on-disk form emitted by
/// <c>img2simg</c> and consumed by <c>simg2img</c> / <c>fastboot</c>. A 28-byte file
/// header (magic <c>0x3AFF26ED</c>, versions, header/chunk-header sizes, block size,
/// block/chunk counts, image checksum) precedes <c>total_chunks</c> chunk records;
/// each record's 12-byte header (<c>chunk_type</c>, reserved, <c>chunk_sz</c> in
/// blocks, <c>total_sz</c> in bytes) is followed by RAW literal data, a 4-byte FILL
/// pattern, or nothing for DONT_CARE / CRC32.
///
/// <para><see cref="List"/> / <see cref="Extract"/> expand the container to a single
/// <c>image.raw</c> plus a <c>metadata.ini</c> describing the geometry.
/// <see cref="Create(Stream, IReadOnlyList{ArchiveInputInfo}, FormatCreateOptions)"/> equals <c>img2simg</c> byte for byte. Contents are streamed, so
/// neither side is limited by memory. A damaged image gives what lies before the damage
/// and <c>parse_status=partial</c>, contents that a CRC32 chunk contradicts are extracted whole;
/// either is then reported.</para>
///
/// <para>Specification: <c>docs/ANDROID-SUPER-ON-DISK.md</c>, "Android sparse images".</para>
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://android.googlesource.com/platform/system/core/+/refs/heads/main/libsparse/</c> — AOSP libsparse, the reference implementation (img2simg/simg2img)</description></item>
///   <item><description><c>sparse_format.h</c> in that directory — the defining header for the 28-byte file header and chunk records</description></item>
/// </list>
/// </summary>
public sealed class AndroidSparseFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable {
  private const string MetadataName = "metadata.ini", ImageName = "image.raw";

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "AndroidSparse";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Android Sparse Image";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".simg";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".simg", ".sparse"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [new([0x3A, 0xFF, 0x26, 0xED], Confidence: 0.95)];
  /// <summary>
  /// Gets the methods.
  /// </summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("sparse", "Android Sparse")];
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
    "Android sparse image (img2simg/simg2img): 28-byte header + RAW/FILL/DONT_CARE/CRC32 chunks. " +
    "Expands to image.raw + metadata.ini; Create packs a raw image as img2simg does.";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var image = TryOpen(stream);
    var metadata = RenderMetadata(image).Length;
    List<ArchiveEntryInfo> entries = [new(0, MetadataName, metadata, metadata, "sparse", false, false, null, Kind: "Tag")];
    if (image is not null)
      entries.Add(new(1, ImageName, image.Length, stream.Length, "sparse", false, false, null, Kind: "Track"));
    return entries;
  }

  /// <summary>
  /// Expands the image.
  /// </summary>
  /// <exception cref="InvalidDataException">The image is damaged or a CRC32 chunk does not match; what can be read is written all the same.</exception>
  /// <exception cref="NotSupportedException">The image is of a major version we do not know; only <c>metadata.ini</c> is written.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var image = TryOpen(stream, out var error);
    if (Wants(files, MetadataName))
      WriteFile(outputDir, MetadataName, RenderMetadata(image));
    if (!Wants(files, ImageName))
      return;
    if (image is null) {
      ExceptionDispatchInfo.Throw(error!);
      return;
    }
    using var target = CreateEntryFile(outputDir, ImageName);
    var sound = image.CopyTo(target);
    if (image.Damage is { } damage)
      throw new InvalidDataException($"Android sparse: {ImageName} is written as far as it can be read; the image is damaged: {damage}.");
    if (!sound)
      throw new InvalidDataException($"Android sparse: {ImageName} is written, but its contents do not match the image's CRC-32; a part of them is damaged.");
  }

  /// <summary>Opens an entry in place; the expanded image is a seekable view of the container. Damage is not reported and CRC32 chunks are not checked.</summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
    var image = TryOpen(archive);
    if (entryName.Equals(MetadataName, StringComparison.OrdinalIgnoreCase))
      return new MemoryStream(RenderMetadata(image), writable: false);
    return image is not null && entryName.Equals(ImageName, StringComparison.OrdinalIgnoreCase)
      ? image.OpenImage()
      : throw new FileNotFoundException($"Android sparse: there is no entry '{entryName}'.");
  }

  /// <summary>
  /// Packs the first file as the raw image; a sparse image holds exactly one. The block size
  /// comes from a <c>metadata.ini</c> as extracted, else it is 4096.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(inputs);
    Create(output, inputs.Where(i => !i.IsDirectory).Select(i => (i.ArchiveName, i.InMemoryContent is { } content
      ? FilePayload.FromBytes(content)
      : FilePayload.FromStream(new FileInfo(i.FullPath).Length, () => File.OpenRead(i.FullPath)))));
  }

  /// <summary>Packs an image of any size without holding it in memory.</summary>
  public void CreateFromStreams(Stream target, IEnumerable<StreamingArchiveInput> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(inputs);
    Create(target, inputs.Where(i => !i.IsDirectory).Select(i => (i.Name, FilePayload.FromStream(i.Size, i.OpenStream))));
  }

  private static void Create(Stream output, IEnumerable<(string Name, FilePayload Data)> inputs) {
    var blockSize = AndroidSparseConstants.DefaultBlockSize;
    FilePayload? raw = null;
    foreach (var (name, data) in inputs)
      if (name.Equals(MetadataName, StringComparison.OrdinalIgnoreCase))
        blockSize = ReadBlockSize(Encoding.UTF8.GetString(data.ToArray())) ?? blockSize;
      else
        raw ??= data;
    AndroidSparseWriter.Write(output, raw ?? FilePayload.Empty, blockSize);
  }

  private static uint? ReadBlockSize(string metadata) {
    const string key = "block_size=";
    foreach (var line in metadata.Split('\n', StringSplitOptions.TrimEntries))
      if (line.StartsWith(key, StringComparison.Ordinal))
        return uint.TryParse(line.AsSpan(key.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
          ? size
          : throw new ArgumentException($"Android sparse: '{line}' in {MetadataName} is not a block size.");
    return null;
  }

  private static AndroidSparseImage? TryOpen(Stream stream) => TryOpen(stream, out _);

  private static AndroidSparseImage? TryOpen(Stream stream, out Exception? error) {
    error = null;
    try {
      return new(stream);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      error = e;
      return null;
    }
  }

  private static byte[] RenderMetadata(AndroidSparseImage? image) {
    if (image is null)
      return "[AndroidSparse]\nvalid=0\nparse_status=partial\n"u8.ToArray();
    var h = image.Header;
    return Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"""
      [AndroidSparse]
      valid=1
      major_version={h.MajorVersion}
      minor_version={h.MinorVersion}
      block_size={h.BlockSize}
      total_blocks={h.TotalBlocks}
      total_chunks={h.TotalChunks}
      image_checksum={h.ImageChecksum}
      expanded_length={image.Length}
      parse_status={(image.Damage is null ? "ok" : "partial")}

      """).ReplaceLineEndings("\n"));
  }

  private static bool Wants(string[]? files, string name)
    => files == null || files.Length == 0 || MatchesFilter(name, files);
}
