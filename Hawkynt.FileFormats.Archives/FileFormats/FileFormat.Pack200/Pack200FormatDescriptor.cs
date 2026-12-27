#pragma warning disable CS1591
using Compression.Registry;

namespace FileFormat.Pack200;

/// <summary>
/// Format descriptor for Pack200 (JSR-200) archives — the compressed representation
/// of a set of Java <c>.class</c> files used by <c>pack200</c>/<c>unpack200</c>.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://docs.oracle.com/javase/8/docs/technotes/guides/pack200/pack-spec.html</c> — "Pack200: A Packed Class Deployment Format" (the JSR-200 band/coding spec)</description></item>
///   <item><description><c>https://jcp.org/en/jsr/detail?id=200</c> — JSR 200, "Network Transfer Format for Java Archives"</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/Pack200</c> — format overview (removed from the JDK in Java 14)</description></item>
/// </list>
/// </summary>
/// <remarks>
/// Class files come out as the format prescribes them, which is what <c>unpack200</c> writes and not
/// necessarily the bytes that were packed: the packer reorders constant pools. Resources are stored as
/// they were. Creating archives is not implemented.
/// </remarks>
public sealed class Pack200FormatDescriptor : IFormatDescriptor, IArchiveFormatOperations {

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Pack200";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "Pack200";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".pack";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".pack"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [".pack.gz"];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [new(Pack200Reader.Magic, Confidence: 0.95)];
  /// <summary>
  /// Gets the methods.
  /// </summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("pack200", "Pack200")];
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
  public string Description => "Pack200 Java class archive (JSR-200)";

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    try {
      return [.. new Pack200Reader().ReadFiles(stream).Select(static (file, i) => new ArchiveEntryInfo(
        i, file.Name, file.Data.Length, file.Data.Length, "pack200", file.IsDirectory, false, TimeOf(file),
        Kind: file.IsClass ? "class" : null))];
    } catch (InvalidDataException) {
      return [];
    }
  }

  /// <summary>
  /// Extracts the entries of the supplied container.
  /// </summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    foreach (var file in new Pack200Reader().ReadFiles(stream)) {
      if (files is { Length: > 0 } && !FormatHelpers.MatchesFilter(file.Name, files))
        continue;
      if (file.IsDirectory) {
        FormatHelpers.CreateEntryDirectory(outputDir, file.Name);
        continue;
      }

      string path;
      using (var target = FormatHelpers.CreateEntryFile(outputDir, file.Name)) {
        target.Write(file.Data.Span);
        path = target.Name;
      }

      FormatHelpers.ApplyEntryTime(path, TimeOf(file));
    }
  }

  private static DateTime? TimeOf(Pack200File file)
    => file.ModTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(file.ModTime).UtcDateTime : null;
}
