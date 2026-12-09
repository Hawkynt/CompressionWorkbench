#pragma warning disable CS1591
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.StuffItX;

/// <summary>
/// StuffIt X (.sitx) archive (Aladdin Systems / Smith Micro): read, and written stored, Deflate-, Brimstone-, Darkhorse-, Cyanide-, Blend-, Obscured- or Iron-coded,
/// optionally behind the English or x86 preprocessor.
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/MacPaw/XADMaster</c> — XADMaster (The Unarchiver), the reader this one is converted from</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/StuffIt</c> — Wikipedia — covers StuffIt X</description></item>
/// </list>
/// </summary>
public sealed class StuffItXFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable {

  public string Id => "StuffItX";
  public string DisplayName => "StuffIt X";
  public FormatCategory Category => FormatCategory.Archive;
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  public string DefaultExtension => ".sitx";
  public IReadOnlyList<string> Extensions => [".sitx"];
  public IReadOnlyList<string> CompoundExtensions => [];
  public IReadOnlyList<MagicSignature> MagicSignatures => [new("StuffIt!"u8.ToArray(), Confidence: 0.90)];
  public IReadOnlyList<FormatMethodInfo> Methods => [
    new("deflate", "Deflate (method 3)"), new("brimstone", "Brimstone (method 0, PPMd)"),
    new("darkhorse", "Darkhorse (method 2, LZ77)"), new("cyanide", "Cyanide (method 1, BWT)"),
    new("blend", "Blend (method 4, per-segment choice)"), new("obscured", "Obscured (method 5, RC4)"),
    new("iron", "Iron (method 6, BWT)"),
    new("store", "Stored"),
  ];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description =>
    "StuffIt X archive (Aladdin/Smith Micro): files, folders and resource forks (as .rsrc) from " +
    "Brimstone, Cyanide, Darkhorse, Deflate, Blend, Iron and stored streams, also behind the English " +
    "and x86 preprocessors and behind AES, Blowfish, DES or RC4 encryption, each checked against its CRC-32; " +
    "written stored, Deflate-, Brimstone-, Darkhorse-, Cyanide-, Blend-, Obscured- or Iron-coded, optionally " +
    "behind the English or x86 preprocessor, and with a password behind AES-256, Blowfish, DES or RC4. Method 7 (JPEG recompression) restores the original JPEG file.";

  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    using var r = new StuffItXReader(stream, leaveOpen: true, password);
    return r.Entries.Select((e, i) => new ArchiveEntryInfo(i, e.FullPath, e.OriginalSize,
      e.CompressedSize, e.Method, e.IsDirectory, e.IsEncrypted, e.LastModified)).ToList();
  }

  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var r = new StuffItXReader(stream, leaveOpen: true, password);
    foreach (var e in r.Entries) {
      if (e.IsDirectory) continue;
      if (files != null && !MatchesFilter(e.FullPath, files)) continue;
      WriteFile(outputDir, e.FullPath, r.Extract(e));
    }
  }

  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(inputs);
    var cipher = (options.EncryptionMethod ?? "aes").Trim().ToLowerInvariant() switch {
      "" or "aes" or "aes256" or "aes-256" => StuffItXCipher.Aes256,
      "blowfish" => StuffItXCipher.Blowfish,
      "des" => StuffItXCipher.Des,
      "rc4" => StuffItXCipher.Rc4,
      var c => throw new NotSupportedException($"StuffIt X cipher '{c}' is not written (aes, blowfish, des, rc4)."),
    };
    var name = (options.MethodName ?? "deflate").Trim().ToLowerInvariant();
    var preprocess = StuffItXPreprocess.None;
    if (name.EndsWith("+x86", StringComparison.Ordinal)) {
      preprocess = StuffItXPreprocess.X86;
      name = name[..^4];
    } else if (name.EndsWith("+english", StringComparison.Ordinal)) {
      preprocess = StuffItXPreprocess.English;
      name = name[..^8];
    }
    var compression = name switch {
      "" or "deflate" or "sitx" => StuffItXCompression.Deflate,
      "store" or "stored" => StuffItXCompression.Store,
      "brimstone" or "ppmd" => StuffItXCompression.Brimstone,
      "darkhorse" => StuffItXCompression.Darkhorse,
      "cyanide" => StuffItXCompression.Cyanide,
      "blend" => StuffItXCompression.Blend,
      "obscured" or "rc4" => StuffItXCompression.Obscured,
      "iron" => StuffItXCompression.Iron,
      var m => throw new NotSupportedException($"StuffIt X method '{m}' is not written (deflate, brimstone, darkhorse, cyanide, blend, obscured, iron, store; append +english or +x86 for a preprocessor)."),
    };
    StuffItXWriter.Write(output, inputs.Select(i => new StuffItXWriter.Input(i.ArchiveName, i.IsDirectory ? null : i.ReadContent(),
      i.Metadata?.LastWriteTimeUtc?.UtcDateTime)), compression, preprocess,
      string.IsNullOrEmpty(options.Password) ? null : options.Password, cipher);
  }
}
