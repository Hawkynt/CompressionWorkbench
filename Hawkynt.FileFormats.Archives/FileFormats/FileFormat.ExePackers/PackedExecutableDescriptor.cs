using System.Globalization;
using System.Text;
using Compression.Core.ExecutableUnpacking;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.ExePackers;

/// <summary>
/// Pseudo-archive view of an executable packed by a packer that has an
/// <see cref="IExecutablePackerHandler"/>: listing runs the handler and shows what it
/// recovered (decompressed payload, sections, memory image, rebuilt executable) plus
/// <c>metadata.ini</c> with the level reached and every diagnostic. Packed executables are
/// never written.
/// </summary>
/// <remarks>
/// A file the handler does not recognise is not this format and is refused with
/// <see cref="InvalidDataException"/>; a recognised file always lists, even when unpacking
/// stops early (the metadata then says how far it got).
/// </remarks>
public abstract class PackedExecutableDescriptor : IFormatDescriptor, IArchiveFormatOperations {
  /// <summary>The handler whose results are listed.</summary>
  protected abstract IExecutablePackerHandler Handler { get; }

  /// <summary>Gets the id.</summary>
  public abstract string Id { get; }
  /// <summary>Gets the display name.</summary>
  public abstract string DisplayName { get; }
  /// <summary>Gets the description.</summary>
  public abstract string Description { get; }

  /// <summary>Gets the category.</summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>Gets the capabilities: listing and extracting what the handler recovers.</summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest | FormatCapabilities.SupportsMultipleEntries;
  /// <summary>Gets the default extension.</summary>
  public string DefaultExtension => ".exe";
  /// <summary>Gets the extensions: none, since <c>.exe</c> belongs to plain executables.</summary>
  public IReadOnlyList<string> Extensions => [];
  /// <summary>Gets the compound extensions.</summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>Gets the magic signatures: none, detection is the handler's.</summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [];
  /// <summary>Gets the methods.</summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];
  /// <summary>Gets the tar compression format id.</summary>
  public string? TarCompressionFormatId => null;
  /// <summary>Gets the family.</summary>
  public AlgorithmFamily Family => AlgorithmFamily.Archive;

  /// <summary>Lists what the handler recovers.</summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) =>
    this.BuildEntries(stream)
      .Select((e, i) => new ArchiveEntryInfo(i, e.Name, e.Data.LongLength, e.Data.LongLength, "stored", false, false, null))
      .ToList();

  /// <summary>Writes what the handler recovers.</summary>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    foreach (var (name, data) in this.BuildEntries(stream))
      if (files is not { Length: > 0 } || MatchesFilter(name, files))
        WriteFile(outputDir, name, data);
  }

  private List<(string Name, byte[] Data)> BuildEntries(Stream stream) {
    using var ms = new MemoryStream();
    stream.CopyTo(ms);
    var bytes = ms.ToArray();

    var handler = this.Handler;
    var detection = handler.Detect(bytes);
    if (!detection.IsMatch)
      throw new InvalidDataException($"{this.DisplayName}: {detection.Diagnostics.FirstOrDefault()?.Message ?? "not recognised"}");

    UnpackResult? result = null;
    string? failure = null;
    try {
      result = handler.Unpack(handler.Parse(bytes, detection), new());
    } catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException) {
      failure = ex.Message;
    }

    var entries = new List<(string Name, byte[] Data)> { ("metadata.ini", this.BuildMetadata(detection, result, failure)) };
    if (result is not null)
      foreach (var artifact in result.Artifacts)
        if (artifact.Name is not ("original_packed.bin" or "metadata.json" or "diagnostics.json"))
          entries.Add((artifact.Name, artifact.Data));
    return entries;
  }

  private byte[] BuildMetadata(DetectionResult detection, UnpackResult? result, string? failure) {
    var sb = new StringBuilder();
    sb.Append(CultureInfo.InvariantCulture, $"[{this.Id.ToLowerInvariant()}]\n");
    sb.Append(CultureInfo.InvariantCulture, $"handler = {this.Handler.Id}\n");
    sb.Append(CultureInfo.InvariantCulture, $"confidence = {detection.Confidence.ToString("0.00", CultureInfo.InvariantCulture)}\n");
    sb.Append(CultureInfo.InvariantCulture, $"level = {result?.Level.ToString() ?? "DetectionOnly"}\n");
    sb.Append(CultureInfo.InvariantCulture, $"parse_status = {(result is not null && result.Level >= ExecutableUnpackLevel.PayloadDecompressed ? "full" : "partial")}\n");
    if (failure is not null)
      sb.Append(CultureInfo.InvariantCulture, $"error = {failure}\n");
    if (result is not null)
      foreach (var d in result.Diagnostics)
        sb.Append(CultureInfo.InvariantCulture, $"diagnostic = {d.Code}: {d.Message.Replace('\n', ' ')}\n");
    return Encoding.UTF8.GetBytes(sb.ToString());
  }
}

/// <summary>RLPack-packed Win32 executables; see <see cref="RlPackExecutablePackerHandler"/>.</summary>
public sealed class RlPackFormatDescriptor : PackedExecutableDescriptor {
  /// <inheritdoc/>
  protected override IExecutablePackerHandler Handler { get; } = new RlPackExecutablePackerHandler();
  /// <inheritdoc/>
  public override string Id => "RlPack";
  /// <inheritdoc/>
  public override string DisplayName => "RLPack (Win32 PE)";
  /// <inheritdoc/>
  public override string Description => "RLPack (ap0x) packed executable: the original sections, LZMA or aPLib per section, x86 filter reversed";
}

/// <summary>WinUpack (Upack)-packed Win32 executables; see <see cref="WinUpackExecutablePackerHandler"/>.</summary>
public sealed class WinUpackFormatDescriptor : PackedExecutableDescriptor {
  /// <inheritdoc/>
  protected override IExecutablePackerHandler Handler { get; } = new WinUpackExecutablePackerHandler();
  /// <inheritdoc/>
  public override string Id => "WinUpack";
  /// <inheritdoc/>
  public override string DisplayName => "WinUpack / Upack (Win32 PE)";
  /// <inheritdoc/>
  public override string Description => "WinUpack (Dwing) packed executable: the payload decoded with Upack's range coder, call/jump filter reversed";
}

/// <summary>BeRoEXEPacker-packed Win32 executables; see <see cref="BeRoExecutablePackerHandler"/>.</summary>
public sealed class BeRoExePackerFormatDescriptor : PackedExecutableDescriptor {
  /// <inheritdoc/>
  protected override IExecutablePackerHandler Handler { get; } = new BeRoExecutablePackerHandler();
  /// <inheritdoc/>
  public override string Id => "BeRoExePacker";
  /// <inheritdoc/>
  public override string DisplayName => "BeRoEXEPacker (Win32 PE)";
  /// <inheritdoc/>
  public override string Description => "BeRoEXEPacker (Benjamin Rosseaux) packed executable: LZMA or aPLib body decoded, E8/E9 filter reversed";
}

/// <summary>PECompact 2-packed Win32 executables; see <see cref="PeCompactExecutablePackerHandler"/>.</summary>
public sealed class PeCompactFormatDescriptor : PackedExecutableDescriptor {
  /// <inheritdoc/>
  protected override IExecutablePackerHandler Handler { get; } = new PeCompactExecutablePackerHandler();
  /// <inheritdoc/>
  public override string Id => "PeCompact";
  /// <inheritdoc/>
  public override string DisplayName => "PECompact 2 (Win32 PE)";
  /// <inheritdoc/>
  public override string Description => "PECompact 2 (Bitsum) packed executable: the LZMA payload decompressed and laid out at the section RVAs";
}
