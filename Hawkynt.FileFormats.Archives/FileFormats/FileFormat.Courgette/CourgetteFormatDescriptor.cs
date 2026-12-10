using System.Globalization;
using System.Text;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.Courgette;

/// <summary>
/// Courgette ensemble patches (Chromium's binary-update format). A patch is not an archive
/// of files: listing shows <c>metadata.ini</c> with the header and the element
/// transformations. Applying a patch needs the old file and is done through
/// <see cref="CourgettePatch.Apply"/>.
/// </summary>
public sealed class CourgetteFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations {
  /// <summary>Gets the id.</summary>
  public string Id => "Courgette";
  /// <summary>Gets the display name.</summary>
  public string DisplayName => "Courgette patch (Chromium)";
  /// <summary>Gets the category.</summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>Gets the capabilities.</summary>
  public FormatCapabilities Capabilities => FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest;
  /// <summary>Gets the default extension.</summary>
  public string DefaultExtension => ".courgette";
  /// <summary>Gets the extensions.</summary>
  public IReadOnlyList<string> Extensions => [".courgette"];
  /// <summary>Gets the compound extensions.</summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>Gets the magic signatures: the varint-coded magic "Cou" and version 20110216.</summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [new([0xC3, 0xDE, 0xD5, 0x03, 0x88, 0xB7, 0xCB, 0x09], 0, 0.95)];
  /// <summary>Gets the methods.</summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("courgette", "Courgette ensemble patch")];
  /// <summary>Gets the tar compression format id.</summary>
  public string? TarCompressionFormatId => null;
  /// <summary>Gets the family.</summary>
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  /// <summary>Gets the description.</summary>
  public string Description => "Chromium Courgette binary patch: header and element transformations listed; applied with CourgettePatch.Apply";

  /// <summary>Lists <c>metadata.ini</c>.</summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var data = Metadata(stream);
    return [new ArchiveEntryInfo(0, "metadata.ini", data.LongLength, data.LongLength, "stored", false, false, null)];
  }

  /// <summary>Writes <c>metadata.ini</c>.</summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    if (files is { Length: > 0 } && !MatchesFilter("metadata.ini", files))
      return;
    WriteFile(outputDir, "metadata.ini", Metadata(stream));
  }

  private static byte[] Metadata(Stream stream) {
    using var ms = new MemoryStream();
    stream.CopyTo(ms);
    var patch = ms.ToArray();
    var sb = new StringBuilder();
    sb.Append("[courgette]\n");
    try {
      var header = CourgettePatch.ReadHeader(patch);
      sb.Append(CultureInfo.InvariantCulture, $"version = {CourgettePatch.Version}\n");
      sb.Append(CultureInfo.InvariantCulture, $"source_checksum = 0x{header.SourceChecksum:X8}\n");
      sb.Append(CultureInfo.InvariantCulture, $"target_checksum = 0x{header.TargetChecksum:X8}\n");
      sb.Append(CultureInfo.InvariantCulture, $"final_patch_input_size = {header.FinalPatchInputSize}\n");
      var elements = CourgettePatch.ReadElements(patch);
      sb.Append(CultureInfo.InvariantCulture, $"element_count = {elements.Count}\n");
      foreach (var e in elements) {
        var kind = e.Kind switch { 1 => "win32-x86", 2 => "elf32-x86", 4 => "win32-x64", _ => e.Kind.ToString(CultureInfo.InvariantCulture) };
        sb.Append(CultureInfo.InvariantCulture, $"element = {kind} offset=0x{e.BaseOffset:X} length=0x{e.BaseLength:X}\n");
      }
      sb.Append("parse_status = full\n");
    } catch (InvalidDataException ex) {
      sb.Append(CultureInfo.InvariantCulture, $"parse_status = partial\nerror = {ex.Message}\n");
    }
    return Encoding.UTF8.GetBytes(sb.ToString());
  }
}
