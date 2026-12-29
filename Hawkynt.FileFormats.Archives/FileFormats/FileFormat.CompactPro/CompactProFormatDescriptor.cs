#pragma warning disable CS1591
using System.Buffers.Binary;
using Compression.Core.Checksums;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.CompactPro;

/// <summary>
/// Compact Pro (Bill Goodman / Cyclos, 1990-1995), the classic Mac archiver. Each file's forks are
/// RLE-coded, optionally LZH-compressed below that. A resource fork is exposed as "name.rsrc".
///
/// References:
/// <list type="bullet">
///   <item><description><c>https://github.com/MacPaw/XADMaster</c> — The Unarchiver's XADCompactProParser and fork handles (LGPL-2.1), converted for the reader</description></item>
///   <item><description><c>https://github.com/uzTools/MacExtract</c> — MacExtract's Compact Pro cipher (0BSD), converted for reading encrypted entries; decryption verified against MacExtract (rev 4b507c2…) only; no real Compact Pro-encrypted sample</description></item>
///   <item><description><c>http://justsolve.archiveteam.org/wiki/Compact_Pro</c> — format overview</description></item>
/// </list>
/// </summary>
public sealed class CompactProFormatDescriptor : IFormatDescriptor, IHeaderConfirmation, IArchiveFormatOperations, IArchiveCreatable, IArchiveModifiable, IArchiveLayoutMap {

  /// <summary>Suffix naming a resource-fork entry.</summary>
  public const string ResourceSuffix = ".rsrc";

  /// <inheritdoc />
  public IEnumerable<DefragBlockInfo> EnumerateLayout(Stream archive) {
    archive.Position = 0;
    var r = new CompactProReader(archive);
    foreach (var e in r.Entries) {
      if (e.ResourceForkCompressedSize > 0)
        yield return new DefragBlockInfo(e.ResourceOffset, e.ResourceForkCompressedSize, DefragBlockKind.Used, FileName: e.FileName + ResourceSuffix);
      if (e.DataForkCompressedSize > 0)
        yield return new DefragBlockInfo(e.DataOffset, e.DataForkCompressedSize, DefragBlockKind.Used, FileName: e.FileName);
    }
  }

  public string Id => "CompactPro";
  public string DisplayName => "Compact Pro";
  public FormatCategory Category => FormatCategory.Archive;
  // R/W: create writes RLE-coded archives The Unarchiver extracts; edits use the verified
  // extract -> edit -> re-create rebuild (default IArchiveModifiable).
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate |
    FormatCapabilities.CanModify | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  public string DefaultExtension => ".cpt";
  public IReadOnlyList<string> Extensions => [".cpt"];
  public IReadOnlyList<string> CompoundExtensions => [];
  public IReadOnlyList<MagicSignature> MagicSignatures => [new([0x01], Confidence: 0.20)];

  /// <summary>
  /// The directory's CRC-32 decides when the directory lies inside <paramref name="header"/>. It is at
  /// the end of the archive, so for a longer file only volume 1 and a plausible directory offset are left.
  /// </summary>
  public bool ConfirmsHeader(ReadOnlySpan<byte> header, long? fileLength) {
    if (header.Length < 8 || header[0] != 1) return false;
    var offset = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
    if (offset < 8 || offset + 7L > (fileLength ?? long.MaxValue)) return false;

    if (header.Length < (fileLength ?? long.MaxValue))
      return header[1] == 1 && offset < 1 << 24;

    // Some bytes may follow the directory (padding of a transfer), so its end is where the sum fits.
    var directory = header[(int)offset..];
    var stored = ~BinaryPrimitives.ReadUInt32BigEndian(directory);
    const int shortestDirectory = 3; // entry count and an empty comment
    var crc = new Crc32();
    for (var i = 4; i < directory.Length; ++i) {
      crc.Update(directory[i]);
      if (i >= 4 + shortestDirectory - 1 && crc.Value == stored) return true;
    }
    return false;
  }
  public IReadOnlyList<FormatMethodInfo> Methods => [new("rle", "RLE")];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description => "Macintosh Compact Pro archive (RLE and LZH+RLE forks; resource forks as name.rsrc; encrypted entries read with their password)";

  private static IEnumerable<(string Name, CompactProEntry Entry, bool Resource)> Items(CompactProReader r) {
    foreach (var e in r.Entries) {
      if (e.IsDirectory) {
        yield return (e.FileName, e, false);
        continue;
      }
      if (e.ResourceForkSize > 0)
        yield return (e.FileName + ResourceSuffix, e, true);
      if (e.DataForkSize > 0 || e.ResourceForkSize == 0)
        yield return (e.FileName, e, false);
    }
  }

  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var r = new CompactProReader(stream);
    var i = 0;
    return Items(r).Select(x => new ArchiveEntryInfo(i++, x.Name,
      x.Resource ? x.Entry.ResourceForkSize : x.Entry.DataForkSize,
      x.Resource ? x.Entry.ResourceForkCompressedSize : x.Entry.DataForkCompressedSize,
      x.Entry.IsDirectory ? "dir" : (x.Resource ? x.Entry.ResourceForkLzh : x.Entry.DataForkLzh) ? "LZH+RLE" : "RLE",
      x.Entry.IsDirectory, x.Entry.IsEncrypted, x.Entry.IsDirectory ? null : x.Entry.ModifiedDate)).ToList();
  }

  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var r = new CompactProReader(stream);
    foreach (var (name, entry, resource) in Items(r)) {
      if (files != null && !MatchesFilter(name, files)) continue;
      if (entry.IsDirectory) {
        Directory.CreateDirectory(Path.Combine(outputDir, name));
        continue;
      }
      var (data, rsrc) = r.ExtractForks(entry, password);
      WriteFile(outputDir, name, resource ? rsrc : data);
    }
  }

  public byte[] ExtractEntryToMemory(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    archive.Position = 0;
    var r = new CompactProReader(archive);
    foreach (var (name, entry, resource) in Items(r)) {
      if (entry.IsDirectory || !string.Equals(name, entryName, StringComparison.OrdinalIgnoreCase)) continue;
      var (data, rsrc) = r.ExtractForks(entry, password);
      return resource ? rsrc : data;
    }
    throw new FileNotFoundException($"No entry '{entryName}' in the Compact Pro archive.");
  }

  /// <summary>
  /// Creates an archive. An input named "x.rsrc" becomes the resource fork of "x" when "x" is also an
  /// input (or has no data fork of its own); everything else is a data fork.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    var w = new CompactProWriter();
    var byName = inputs.Where(i => !i.IsDirectory).ToDictionary(i => i.ArchiveName.Replace('\\', '/'), StringComparer.Ordinal);
    foreach (var input in inputs) {
      var name = input.ArchiveName.Replace('\\', '/');
      if (input.IsDirectory) {
        w.AddFolder(name);
        continue;
      }
      if (name.EndsWith(ResourceSuffix, StringComparison.Ordinal) && name.Length > ResourceSuffix.Length) {
        var owner = name[..^ResourceSuffix.Length];
        if (byName.ContainsKey(owner))
          continue; // attached to its data fork below
        w.AddFile(owner, [], input.ReadContent(), modified: Modified(input));
        continue;
      }
      var resource = byName.TryGetValue(name + ResourceSuffix, out var r) ? r.ReadContent() : null;
      w.AddFile(name, input.ReadContent(), resource, modified: Modified(input));
    }
    w.WriteTo(output);
  }

  private static DateTime? Modified(ArchiveInputInfo i)
    => i.Metadata?.LastWriteTimeUtc?.UtcDateTime
       ?? (i.InMemoryContent == null && File.Exists(i.FullPath) ? File.GetLastWriteTimeUtc(i.FullPath) : null);
}
