#pragma warning disable CS1591
using FileSystem.SysV;

namespace FileSystem.Coherent;

/// <summary>
/// Reads Coherent volumes. What is read, and how it is judged, is in <c>docs/SYSV-ON-DISK.md</c>.
/// </summary>
public sealed class CoherentReader : IDisposable {
  private readonly S5Tree _tree;

  /// <summary>Every name on the volume, a folder before what it holds.</summary>
  public IReadOnlyList<CoherentEntry> Entries { get; }

  /// <summary>Always true: an image without a volume is refused when it is opened.</summary>
  public bool Valid => true;

  /// <summary>The name of the volume in its superblock. Where nobody gave one it is <c>noname</c> or <c>xxxxx</c>.</summary>
  public string VolumeName => this._tree.Label;

  /// <summary>Bytes of a block.</summary>
  public int BlockSize => this._tree.Geometry.BlockSize;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage => this._tree.Damage;

  /// <exception cref="InvalidDataException">There is no volume, or nothing of it can be read.</exception>
  public CoherentReader(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    this._tree = new S5Tree(stream, S5Family.Coherent);
    this.Entries = [.. this._tree.Entries.Select(e => new CoherentEntry {
      Name = e.Path,
      Size = this._tree.LengthOf(e.Node),
      InodeNumber = (int)e.Node.Inode.Number,
      IsDirectory = e.Node.IsFolder,
      Node = e.Node,
    })];
  }

  /// <summary>Reads a file, or the target of a link.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(CoherentEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory || entry.Node is not { } node ? [] : S5Operations.Read(this._tree, entry.Name, node);
  }

  public void Dispose() => this._tree.Dispose();
}
