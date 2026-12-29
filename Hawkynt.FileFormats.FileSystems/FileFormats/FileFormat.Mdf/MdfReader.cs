using FileSystem.Iso;

namespace FileFormat.Mdf;

/// <summary>
/// Reads the ISO 9660 file system embedded in an Alcohol 120% MDF disc image.
/// MDF files contain raw CD/DVD sector data, typically in 2352-byte raw sectors
/// (Mode 1 with user data at offset 16) or plain 2048-byte ISO sectors.
/// The accompanying MDS file describes track layout; this reader detects the
/// sector geometry heuristically by probing for the ISO 9660 PVD signature.
/// The file system is read by the shared ISO 9660 reader, so Rock Ridge and Joliet
/// names, multi-extent and interleaved files read as they do in a plain ISO; a tree
/// that reader refuses falls back to a walk of the primary directory records, and
/// what such a walk finds past the end of the image is reported, not filled with zeros.
/// </summary>
public sealed class MdfReader : IDisposable {
  // ISO 9660 constants
  private const int Iso9660SectorSize = 2048;
  private const int RawSectorSize = 2352;
  private const int SectorSize2336 = 2336;
  private const int PvdLba = 16;
  private const int Mode1DataOffset = 16;
  private const int Mode2Form1DataOffset = 24;

  private readonly Stream _stream;
  private readonly bool _leaveOpen;
  private bool _disposed;

  private readonly int _sectorSize;
  private readonly int _dataOffset;
  private readonly IsoTrackView? _iso;
  private readonly IsoPrimaryTree? _primary;

  /// <summary>Gets all file and directory entries found in the ISO 9660 file system.</summary>
  public IReadOnlyList<MdfEntry> Entries { get; }

  /// <summary>The folders that lie past the end of the image.</summary>
  internal IReadOnlyList<string> MissingFolders => this._primary?.MissingFolders ?? [];

  /// <summary>
  /// Initializes a new <see cref="MdfReader"/> from an MDF stream.
  /// </summary>
  /// <param name="stream">The stream containing MDF sector data.</param>
  /// <param name="leaveOpen">Whether to leave the stream open on dispose.</param>
  public MdfReader(Stream stream, bool leaveOpen = false) {
    this._stream = stream ?? throw new ArgumentNullException(nameof(stream));
    this._leaveOpen = leaveOpen;

    (this._sectorSize, this._dataOffset) = DetectSectorGeometry(stream);

    this._iso = IsoTrackView.TryOpen(this.ReadSector, stream.Length / this._sectorSize);
    if (this._iso != null) {
      this.Entries = [.. this._iso.Reader.Entries.Select(e => new MdfEntry {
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
    this.Entries = [.. this._primary.Entries.Select(e => new MdfEntry {
      Name = e.Name,
      FullPath = e.FullPath,
      IsDirectory = e.IsDirectory,
      Size = e.Size,
      StartLba = e.StartLba,
    })];
  }

  /// <summary>
  /// Extracts the raw data for a file entry.
  /// </summary>
  /// <param name="entry">The file entry to extract. Must not be a directory.</param>
  /// <returns>The file data bytes.</returns>
  /// <exception cref="InvalidDataException">Part of the file lies past the end of the image.</exception>
  public byte[] Extract(MdfEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.IsDirectory)
      throw new ArgumentException("Cannot extract a directory entry.", nameof(entry));
    if (entry.Size == 0)
      return [];
    if (entry.Iso != null && this._iso != null)
      return this._iso.Extract(entry.Iso, "MDF");

    return (this._primary ?? new(this.ReadSector)).ReadFile(entry.FullPath, entry.StartLba, entry.Size, "MDF");
  }

  // -------------------------------------------------------------------------
  // Sector geometry detection
  // -------------------------------------------------------------------------

  private static (int SectorSize, int DataOffset) DetectSectorGeometry(Stream stream) {
    if (TryProbe(stream, RawSectorSize, Mode1DataOffset))
      return (RawSectorSize, Mode1DataOffset);

    if (TryProbe(stream, RawSectorSize, Mode2Form1DataOffset))
      return (RawSectorSize, Mode2Form1DataOffset);

    if (TryProbe(stream, SectorSize2336, 8))
      return (SectorSize2336, 8);

    if (TryProbe(stream, Iso9660SectorSize, 0))
      return (Iso9660SectorSize, 0);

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

    return sig[0] == 1 &&
           sig[1] == (byte)'C' &&
           sig[2] == (byte)'D' &&
           sig[3] == (byte)'0' &&
           sig[4] == (byte)'0' &&
           sig[5] == (byte)'1';
  }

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
