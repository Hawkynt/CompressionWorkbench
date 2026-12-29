using System.Text;
using System.Text.RegularExpressions;
using FileSystem.Iso;

namespace FileFormat.BinCue;

/// <summary>
/// Reads the ISO 9660 file system embedded in a BIN/CUE CD-ROM disc image.
/// Supports raw 2352-byte sectors (Mode 1 and Mode 2 Form 1), 2336-byte sectors,
/// and plain 2048-byte ISO sector streams.
/// The file system is read by the shared ISO 9660 reader, so Rock Ridge and Joliet
/// names, multi-extent and interleaved files read as they do in a plain ISO; a tree
/// that reader refuses falls back to a walk of the primary directory records, and
/// what such a walk finds past the end of the image is reported, not filled with zeros.
/// </summary>
public sealed partial class BinCueReader : IDisposable {
  // ISO 9660 constants
  private const int Iso9660SectorSize = 2048;
  private const int RawSectorSize = 2352;
  private const int SectorSize2336 = 2336;
  private const int PvdLba = 16;
  private const int Mode1DataOffset = 16;   // sync(12) + addr(3) + mode(1) = 16
  private const int Mode2Form1DataOffset = 24; // sync(12) + addr(3) + mode(1) + subheader(8) = 24

  /// <summary>The 12 bytes every raw 2352-byte CD-ROM sector starts with (ECMA-130, clause 14).</summary>
  private static ReadOnlySpan<byte> SectorSync => [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

  /// <summary>How much of a cue sheet is searched for its first FILE command.</summary>
  private const int CueSheetProbeBytes = 64 * 1024;

  private readonly Stream _stream;
  private readonly bool _leaveOpen;
  private bool _disposed;

  // Detected geometry
  private readonly int _sectorSize;
  private readonly int _dataOffset;
  private readonly IsoTrackView? _iso;
  private readonly IsoPrimaryTree? _primary;

  /// <summary>Gets all file and directory entries found in the ISO 9660 file system.</summary>
  public IReadOnlyList<BinCueEntry> Entries { get; }

  /// <summary>The folders that lie past the end of the image.</summary>
  internal IReadOnlyList<string> MissingFolders => this._primary?.MissingFolders ?? [];

  /// <summary>
  /// Initializes a new <see cref="BinCueReader"/> from a BIN stream.
  /// </summary>
  /// <param name="stream">The stream containing BIN sector data.</param>
  /// <param name="leaveOpen">Whether to leave the stream open on dispose.</param>
  public BinCueReader(Stream stream, bool leaveOpen = false) {
    this._stream = stream ?? throw new ArgumentNullException(nameof(stream));
    this._leaveOpen = leaveOpen;

    (this._sectorSize, this._dataOffset) = DetectSectorGeometry(stream);

    this._iso = IsoTrackView.TryOpen(this.ReadSector, stream.Length / this._sectorSize);
    if (this._iso != null) {
      this.Entries = [.. this._iso.Reader.Entries.Select(e => new BinCueEntry {
        Name = IsoTrackView.LeafName(e),
        FullPath = e.Name,
        IsDirectory = e.IsDirectory,
        Size = e.IsDirectory ? 0 : e.Size,
        StartLba = IsoTrackView.StartSector(e),
        Iso = e,
      })];
      return;
    }

    this._primary = new(this.ReadSector);
    this.Entries = [.. this._primary.Entries.Select(e => new BinCueEntry {
      Name = e.Name,
      FullPath = e.FullPath,
      IsDirectory = e.IsDirectory,
      Size = e.Size,
      StartLba = e.StartLba,
    })];
  }

  /// <summary>
  /// Tells whether the bytes prove a CD image: an ISO 9660 primary volume descriptor at sector 16 in one of the
  /// supported sector layouts, or a raw data sector's sync pattern at the start. A BIN file has no header, so
  /// a pure audio track cannot be told from any other data and is not recognised.
  /// </summary>
  /// <param name="stream">The seekable stream to look at. Its position is restored.</param>
  public static bool IsCdImage(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    var saved = stream.Position;
    try {
      return HasIso9660Volume(stream) || StartsWithSectorSync(stream);
    } finally {
      stream.Position = saved;
    }
  }

  /// <summary>
  /// Refuses a stream that holds no ISO 9660 volume, naming the reason, so that it is not taken for an empty disc.
  /// </summary>
  /// <exception cref="NotSupportedException">A cue sheet, or a CD image without an ISO 9660 volume.</exception>
  /// <exception cref="InvalidDataException">Neither of the two.</exception>
  internal static void RequireIso9660Volume(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (HasIso9660Volume(stream))
      return;
    if (StartsWithSectorSync(stream))
      throw new NotSupportedException("This CD image holds no ISO 9660 volume at sector 16; other disc layouts are not read.");
    if (CueSheetTarget(stream) is { } image)
      throw new NotSupportedException($"This is a cue sheet, which only describes a disc; open the image it names instead: {image}");
    throw new InvalidDataException("Not a CD image: no raw sector sync pattern and no ISO 9660 volume at sector 16.");
  }

  /// <summary>
  /// Extracts the raw data for a file entry.
  /// </summary>
  /// <param name="entry">The file entry to extract. Must not be a directory.</param>
  /// <returns>The file data bytes.</returns>
  /// <exception cref="InvalidDataException">Part of the file lies past the end of the image.</exception>
  public byte[] Extract(BinCueEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.IsDirectory)
      throw new ArgumentException("Cannot extract a directory entry.", nameof(entry));
    if (entry.Size == 0)
      return [];

    if (entry.Iso != null && this._iso != null)
      return this._iso.Extract(entry.Iso, "BIN/CUE");

    return (this._primary ?? new(this.ReadSector)).ReadFile(entry.FullPath, entry.StartLba, entry.Size, "BIN/CUE");
  }

  // -------------------------------------------------------------------------
  // Sector geometry detection
  // -------------------------------------------------------------------------

  private static bool HasIso9660Volume(Stream stream)
    => TryProbe(stream, RawSectorSize, Mode1DataOffset)
       || TryProbe(stream, RawSectorSize, Mode2Form1DataOffset)
       || TryProbe(stream, SectorSize2336, 8)
       || TryProbe(stream, Iso9660SectorSize, 0);

  private static bool StartsWithSectorSync(Stream stream) {
    if (stream.Length < RawSectorSize)
      return false;

    Span<byte> head = stackalloc byte[12];
    stream.Position = 0;
    return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.SequenceEqual(SectorSync);
  }

  /// <summary>The file named by the first FILE command of a cue sheet, or null when there is none.</summary>
  private static string? CueSheetTarget(Stream stream) {
    var buffer = new byte[(int)Math.Min(CueSheetProbeBytes, stream.Length)];
    stream.Position = 0;
    var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    var match = CueFileCommand().Match(Encoding.UTF8.GetString(buffer, 0, read));
    return match.Success ? match.Groups["name"].Value : null;
  }

  [GeneratedRegex("""^\uFEFF?[ \t]*FILE[ \t]+(?:"(?<name>[^"\r\n]+)"|(?<name>\S+))[ \t]+(?:BINARY|MOTOROLA|WAVE|AIFF|MP3|FLAC)[ \t]*\r?$""",
    RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex CueFileCommand();

  private static (int SectorSize, int DataOffset) DetectSectorGeometry(Stream stream) {
    // Try 2352-byte raw sectors first: look for CD001 at LBA 16, Mode 1 offset 16
    if (TryProbe(stream, RawSectorSize, Mode1DataOffset))
      return (RawSectorSize, Mode1DataOffset);

    // Try 2352-byte raw sectors, Mode 2 Form 1 offset 24
    if (TryProbe(stream, RawSectorSize, Mode2Form1DataOffset))
      return (RawSectorSize, Mode2Form1DataOffset);

    // Try 2336-byte sectors (sync stripped, data at offset 8 = addr+mode+subheader)
    if (TryProbe(stream, SectorSize2336, 8))
      return (SectorSize2336, 8);

    // Try plain 2048-byte ISO sectors (cooked)
    if (TryProbe(stream, Iso9660SectorSize, 0))
      return (Iso9660SectorSize, 0);

    // Fall back to raw 2352 / Mode 1 even if probe failed (image may still be valid)
    return (RawSectorSize, Mode1DataOffset);
  }

  private static bool TryProbe(Stream stream, int sectorSize, int dataOffset) {
    var pvdSectorOffset = (long)PvdLba * sectorSize;
    if (pvdSectorOffset + dataOffset + 6 > stream.Length)
      return false;

    Span<byte> sig = stackalloc byte[6];
    stream.Position = pvdSectorOffset + dataOffset;
    var read = stream.Read(sig);
    if (read < 6)
      return false;

    // PVD type byte == 1, then "CD001"
    return sig[0] == 1 &&
           sig[1] == (byte)'C' &&
           sig[2] == (byte)'D' &&
           sig[3] == (byte)'0' &&
           sig[4] == (byte)'0' &&
           sig[5] == (byte)'1';
  }

  /// <summary>
  /// Reads the user-data portion of a single sector at the given LBA.
  /// Returns null if the read fails or the LBA is out of range.
  /// </summary>
  private byte[]? ReadSector(long lba) {
    var sectorStart = lba * this._sectorSize;
    var dataStart = sectorStart + this._dataOffset;

    if (dataStart + Iso9660SectorSize > this._stream.Length)
      return null;

    this._stream.Position = dataStart;
    var buf = new byte[Iso9660SectorSize];
    var totalRead = 0;
    while (totalRead < buf.Length) {
      var read = this._stream.Read(buf, totalRead, buf.Length - totalRead);
      if (read == 0)
        return null;
      totalRead += read;
    }

    return buf;
  }

  /// <inheritdoc />
  public void Dispose() {
    if (!this._disposed) {
      this._disposed = true;
      this._iso?.Dispose();
      if (!this._leaveOpen)
        this._stream.Dispose();
    }
  }
}
