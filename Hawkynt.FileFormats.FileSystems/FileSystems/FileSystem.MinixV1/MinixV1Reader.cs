#pragma warning disable CS1591
using FileSystem.MinixFs;

namespace FileSystem.MinixV1;

/// <summary>
/// Reads original Minix v1 filesystem images (1987, Tanenbaum's
/// "Operating Systems: Design and Implementation"). The v1 layout uses
/// 16-bit zone numbers, 16-bit inode counts, 32-byte inodes (7 direct +
/// 1 indirect + 1 double-indirect zone pointer), and 1024-byte blocks.
/// Two magic flavors: 0x137F (14-byte directory names) and 0x138F
/// (30-byte directory names — Coherent / Minix patched variant).
/// </summary>
public sealed class MinixV1Reader : IDisposable {
  private const int BlockSize = 1024;

  private readonly MinixTree _tree;

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<MinixV1Entry> Entries { get; }

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage => this._tree.Damage;

  /// <summary>
  /// Gets the magic.
  /// </summary>
  public ushort Magic => this._tree.Geometry.Magic;

  /// <summary>
  /// Gets the name length.
  /// </summary>
  public int NameLength => this._tree.Geometry.NameLength;

  /// <summary>Blocks the inode bitmap occupies, from the superblock.</summary>
  public ushort InodeBitmapBlocks => this._tree.Geometry.InodeBitmapBlocks;

  /// <summary>Blocks the zone bitmap occupies, from the superblock.</summary>
  public ushort ZoneBitmapBlocks => this._tree.Geometry.ZoneBitmapBlocks;

  /// <summary>Bytes per block, which is also a zone at this zone size.</summary>
  public static int ZoneSize => BlockSize;

  /// <summary>Byte offset of the zone bitmap.</summary>
  public long ZoneBitmapOffset => this._tree.Geometry.ZoneBitmapOffset;

  /// <summary>Byte offset where the inode table starts.</summary>
  public long InodeTableStart => this._tree.Geometry.InodeTableOffset;

  /// <summary>First zone that may hold file data: the one past the inode table.</summary>
  public long FirstDataZoneOffset => (long)this._tree.Geometry.FirstDataZone * BlockSize;

  /// <summary>
  /// Initializes a new instance of <see cref="MinixV1Reader"/>.
  /// </summary>
  public MinixV1Reader(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    this._tree = MinixOperations.Open(stream, MinixMountedVersion.V1);
    this.Entries = [.. this._tree.Entries.Select(e => new MinixV1Entry {
      Name = e.Path,
      Size = this._tree.LengthOf(e.Node),
      InodeNumber = checked((int)e.Node.Inode.Number),
      IsDirectory = e.Node.IsDirectory,
      Node = e.Node,
    })];
  }

  /// <summary>
  /// Where on disk <paramref name="entry" />'s bytes actually sit, as runs of whole zones in the
  /// order of the file, along with the byte offset of the first pointer that names each run. A
  /// run ends where the zones, the file or the pointers do not go on one behind the other.
  /// </summary>
  public IEnumerable<(long Offset, long Length, long PointerOffset)> EnumerateDataExtents(MinixV1Entry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory || entry.Node is not { } node ? []
      : node.Runs.Select(r => ((long)r.Zone * BlockSize, (long)r.Count * BlockSize, r.Pointer));
  }

  /// <summary>Reads a file, or the target of a link.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(MinixV1Entry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory || entry.Node is not { } node ? [] : MinixOperations.Read(this._tree, entry.Name, node);
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => this._tree.Dispose();
}
