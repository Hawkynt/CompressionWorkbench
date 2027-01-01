#pragma warning disable CS1591
namespace FileSystem.MinixFs;

/// <summary>
/// Reads MINIX v1/v2/v3 filesystem images. V1 uses 32-byte inodes with 16-bit
/// zone pointers; v2/v3 use 64-byte inodes with 32-bit zone pointers. All three
/// block-map depths defined by their respective on-disk inode layouts are read.
/// </summary>
public sealed class MinixFsReader : IDisposable {
  private readonly MinixTree _tree;

  public IReadOnlyList<MinixFsEntry> Entries { get; }

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage => this._tree.Damage;

  public MinixFsReader(Stream stream, bool leaveOpen = false) {
    ArgumentNullException.ThrowIfNull(stream);
    this._tree = new MinixTree(stream);
    this.Entries = [.. this._tree.Entries.Select(e => new MinixFsEntry {
      Name = e.Path,
      Size = this._tree.LengthOf(e.Node),
      InodeNumber = checked((int)e.Node.Inode.Number),
      IsDirectory = e.Node.IsDirectory,
      Node = e.Node,
    })];
  }

  /// <summary>Reads a file, or the target of a link.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(MinixFsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory || entry.Node is not { } node ? [] : MinixOperations.Read(this._tree, entry.Name, node);
  }

  public void Dispose() => this._tree.Dispose();
}
