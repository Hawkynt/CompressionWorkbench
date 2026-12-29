using System.Buffers.Binary;
using System.Text;

namespace FileSystem.Iso;

/// <summary>
/// The primary ISO 9660 directory tree of a disc image, read record by record. It is what remains readable
/// when <see cref="IsoReader"/> refuses a tree as a whole, for example because a folder lies past the end of
/// an image that was cut short.
/// </summary>
/// <remarks>
/// The caller supplies the 2 048-byte user data of each logical sector, or null for one the image does not
/// have. A folder on such a sector stays listed and is named in <see cref="MissingFolders"/>; a file on one
/// fails to read, so that zeros are never passed off as its contents.
/// </remarks>
internal sealed class IsoPrimaryTree {
  private const int SectorSize = 2048;
  private const int PvdLba = 16;
  private const int RecordHeaderSize = 33;

  /// <summary>A file or folder of the tree.</summary>
  internal readonly record struct Node(string Name, string FullPath, bool IsDirectory, long Size, int StartLba);

  private readonly Func<long, byte[]?> _readUserData;
  private readonly List<Node> _entries = [];
  private readonly List<string> _missingFolders = [];
  private readonly HashSet<long> _visited = [];

  /// <summary>Reads the tree; it is empty when sector 16 holds no primary volume descriptor.</summary>
  public IsoPrimaryTree(Func<long, byte[]?> readUserData) {
    ArgumentNullException.ThrowIfNull(readUserData);
    this._readUserData = readUserData;
    if (readUserData(PvdLba) is not { } pvd || pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8))
      return;

    this.Walk(BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158)), BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(166)), "");
  }

  /// <summary>Every file and folder found.</summary>
  public IReadOnlyList<Node> Entries => this._entries;

  /// <summary>The folders whose records are partly or wholly past the image's end; "/" is the root.</summary>
  public IReadOnlyList<string> MissingFolders => this._missingFolders;

  /// <summary>The <paramref name="size"/> bytes that start at a sector.</summary>
  /// <exception cref="InvalidDataException">The image does not hold all of them.</exception>
  public byte[] ReadFile(string path, int startLba, long size, string format) {
    if (size <= 0)
      return [];
    if (size > Array.MaxLength)
      throw new IOException($"{format}: '{path}' is {size:N0} bytes, past the array limit.");

    // The last sector is looked at first: a damaged length must not allocate memory for data that is not there.
    var last = startLba + (size - 1) / SectorSize;
    if (this._readUserData(last) == null)
      throw Missing(last);

    var result = new byte[size];
    for (long lba = startLba, written = 0; written < size; ++lba, written += SectorSize) {
      var sector = this._readUserData(lba) ?? throw Missing(lba);
      sector.AsSpan(0, (int)Math.Min(SectorSize, size - written)).CopyTo(result.AsSpan((int)written));
    }
    return result;

    InvalidDataException Missing(long lba)
      => new($"{format}: '{path}' needs sector {lba}, which lies past the end of the image.");
  }

  private void Walk(long firstLba, long size, string path) {
    if (firstLba <= 0 || size <= 0 || !this._visited.Add(firstLba))
      return;

    for (long lba = firstLba, read = 0; read < size; ++lba, read += SectorSize) {
      if (this._readUserData(lba) is not { } sector) {
        this._missingFolders.Add(path.Length == 0 ? "/" : path);
        return;
      }

      // A record never crosses a sector boundary; a zero length ends the records of a sector (ECMA-119, 6.8.1.1).
      var end = (int)Math.Min(SectorSize, size - read);
      for (var at = 0; at < end && sector[at] != 0 && at + sector[at] <= SectorSize; at += sector[at])
        this.Add(sector.AsSpan(at, sector[at]), path);
    }
  }

  private void Add(ReadOnlySpan<byte> record, string parent) {
    if (record.Length <= RecordHeaderSize)
      return;

    var idLength = record[32];
    if (idLength == 0 || record.Length < RecordHeaderSize + idLength)
      return;

    var id = record.Slice(RecordHeaderSize, idLength);
    if (id is [0x00] or [0x01]) // the folder itself and its parent
      return;

    var name = Encoding.ASCII.GetString(id);
    if (name.IndexOf(';') is >= 0 and var version)
      name = name[..version];
    if (name.Length == 0)
      return;

    var lba = BinaryPrimitives.ReadUInt32LittleEndian(record[2..]);
    var size = BinaryPrimitives.ReadUInt32LittleEndian(record[10..]);
    var isDirectory = (record[25] & 0x02) != 0;
    var path = parent.Length == 0 ? name : $"{parent}/{name}";
    this._entries.Add(new(name, path, isDirectory, isDirectory ? 0 : size, (int)Math.Min(int.MaxValue, lba)));
    if (isDirectory)
      this.Walk(lba, size, path);
  }
}
