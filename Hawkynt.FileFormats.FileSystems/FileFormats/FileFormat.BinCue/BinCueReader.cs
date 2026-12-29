using System.Text;
using System.Text.RegularExpressions;

namespace FileFormat.BinCue;

/// <summary>
/// Reads the ISO 9660 file system embedded in a BIN/CUE CD-ROM disc image.
/// Supports raw 2352-byte sectors (Mode 1 and Mode 2 Form 1), 2336-byte sectors,
/// and plain 2048-byte ISO sector streams.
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

  /// <summary>Gets all file and directory entries found in the ISO 9660 file system.</summary>
  public IReadOnlyList<BinCueEntry> Entries { get; }

  /// <summary>
  /// Initializes a new <see cref="BinCueReader"/> from a BIN stream.
  /// </summary>
  /// <param name="stream">The stream containing BIN sector data.</param>
  /// <param name="leaveOpen">Whether to leave the stream open on dispose.</param>
  public BinCueReader(Stream stream, bool leaveOpen = false) {
    this._stream = stream ?? throw new ArgumentNullException(nameof(stream));
    this._leaveOpen = leaveOpen;

    (this._sectorSize, this._dataOffset) = DetectSectorGeometry(stream);

    var entries = new List<BinCueEntry>();
    TryParseIso9660(entries);
    this.Entries = entries;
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
  public byte[] Extract(BinCueEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.IsDirectory)
      throw new ArgumentException("Cannot extract a directory entry.", nameof(entry));
    if (entry.Size == 0)
      return [];

    return ReadFileData(entry.StartLba, (int)entry.Size);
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

  // -------------------------------------------------------------------------
  // ISO 9660 parsing
  // -------------------------------------------------------------------------

  private void TryParseIso9660(List<BinCueEntry> entries) {
    // Read PVD at LBA 16
    var pvd = ReadSector(PvdLba);
    if (pvd == null)
      return;

    // Validate PVD signature: type=1, "CD001"
    if (pvd[0] != 1 ||
        pvd[1] != (byte)'C' || pvd[2] != (byte)'D' ||
        pvd[3] != (byte)'0' || pvd[4] != (byte)'0' || pvd[5] != (byte)'1')
      return;

    // Root directory record at PVD offset 156 (34 bytes)
    var rootLba = (int)ReadUInt32LE(pvd, 156 + 2);
    var rootSize = (int)ReadUInt32LE(pvd, 156 + 10);

    WalkDirectory(rootLba, rootSize, "", entries);
  }

  private void WalkDirectory(int dirLba, int dirSize, string parentPath, List<BinCueEntry> entries) {
    if (dirLba <= 0 || dirSize <= 0)
      return;

    var bytesRead = 0;
    var currentLba = dirLba;
    var bufOffset = 0;
    byte[]? sector = null;

    while (bytesRead < dirSize) {
      if (sector == null || bufOffset >= Iso9660SectorSize) {
        sector = ReadSector(currentLba);
        if (sector == null)
          return;
        currentLba++;
        bufOffset = 0;
      }

      var recordLen = sector[bufOffset];

      // Zero-length record signals end of directory records in this sector
      if (recordLen == 0) {
        // Advance to next sector
        var remaining = Iso9660SectorSize - bufOffset;
        bytesRead += remaining;
        bufOffset = Iso9660SectorSize;
        continue;
      }

      if (bufOffset + recordLen > Iso9660SectorSize) {
        // Record spans sector boundary — advance to next sector
        var remaining = Iso9660SectorSize - bufOffset;
        bytesRead += remaining;
        bufOffset = Iso9660SectorSize;
        continue;
      }

      var record = sector.AsSpan(bufOffset, recordLen);
      ParseDirectoryRecord(record, parentPath, entries);

      bytesRead += recordLen;
      bufOffset += recordLen;
    }
  }

  private void ParseDirectoryRecord(ReadOnlySpan<byte> record, string parentPath, List<BinCueEntry> entries) {
    if (record.Length < 34)
      return;

    var dataLba = (int)ReadUInt32LE(record, 2);
    var dataLen = (int)ReadUInt32LE(record, 10);
    var flags = record[25];
    var idLen = record[32];

    if (idLen == 0 || record.Length < 33 + idLen)
      return;

    // Skip dot (.) and dotdot (..) entries
    if (idLen == 1 && (record[33] == 0x00 || record[33] == 0x01))
      return;

    var isDirectory = (flags & 0x02) != 0;

    // ISO 9660 file identifiers may contain ";1" version suffix — strip it
    var rawName = Encoding.ASCII.GetString(record.Slice(33, idLen));
    var name = StripVersionSuffix(rawName);

    if (string.IsNullOrEmpty(name))
      return;

    var fullPath = parentPath.Length > 0 ? parentPath + "/" + name : name;

    entries.Add(new BinCueEntry {
      Name = name,
      FullPath = fullPath,
      IsDirectory = isDirectory,
      Size = isDirectory ? 0 : dataLen,
      StartLba = dataLba,
    });

    if (isDirectory)
      WalkDirectory(dataLba, dataLen, fullPath, entries);
  }

  // -------------------------------------------------------------------------
  // Data extraction
  // -------------------------------------------------------------------------

  private byte[] ReadFileData(int startLba, int size) {
    var result = new byte[size];
    var written = 0;
    var lba = startLba;

    while (written < size) {
      var sector = ReadSector(lba);
      if (sector == null)
        break;

      var toCopy = Math.Min(Iso9660SectorSize, size - written);
      sector.AsSpan(0, toCopy).CopyTo(result.AsSpan(written));
      written += toCopy;
      lba++;
    }

    return result;
  }

  /// <summary>
  /// Reads the user-data portion of a single sector at the given LBA.
  /// Returns null if the read fails or the LBA is out of range.
  /// </summary>
  private byte[]? ReadSector(int lba) {
    var sectorStart = (long)lba * this._sectorSize;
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

  // -------------------------------------------------------------------------
  // Helpers
  // -------------------------------------------------------------------------

  private static uint ReadUInt32LE(ReadOnlySpan<byte> data, int offset) =>
    (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

  private static string StripVersionSuffix(string name) {
    var semi = name.IndexOf(';');
    return semi >= 0 ? name[..semi] : name;
  }

  /// <inheritdoc />
  public void Dispose() {
    if (!this._disposed) {
      this._disposed = true;
      if (!this._leaveOpen)
        this._stream.Dispose();
    }
  }
}
