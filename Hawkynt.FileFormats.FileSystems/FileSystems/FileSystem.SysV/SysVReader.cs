#pragma warning disable CS1591
namespace FileSystem.SysV;

/// <summary>
/// Reads System V volumes. What is read, and how it is judged, is in <c>docs/SYSV-ON-DISK.md</c>.
/// </summary>
public sealed class SysVReader : IDisposable {
  private readonly S5Tree _tree;

  /// <summary>Every name on the volume, a folder before what it holds.</summary>
  public IReadOnlyList<SysVEntry> Entries { get; }

  /// <summary>The magic number of the format.</summary>
  public uint Magic => S5Geometry.SystemVMagic;

  /// <summary>Bytes of a block.</summary>
  public int BlockSize => this._tree.Geometry.BlockSize;

  /// <summary>Number of the first block for files, behind the inode table.</summary>
  public ushort IListBlocks => (ushort)this._tree.Geometry.FirstDataBlock;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage => this._tree.Damage;

  /// <exception cref="InvalidDataException">There is no volume, or nothing of it can be read.</exception>
  public SysVReader(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    this._tree = new S5Tree(stream, S5Family.SystemV);
    this.Entries = [.. this._tree.Entries.Select(e => new SysVEntry {
      Name = e.Path,
      Size = this._tree.LengthOf(e.Node),
      InodeNumber = (int)e.Node.Inode.Number,
      IsDirectory = e.Node.IsFolder,
      Node = e.Node,
    })];
  }

  /// <summary>Reads a file, or the target of a link.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(SysVEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory || entry.Node is not { } node ? [] : S5Operations.Read(this._tree, entry.Name, node);
  }

  public void Dispose() => this._tree.Dispose();
}
