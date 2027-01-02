#pragma warning disable CS1591
using FileSystem.SysV;

namespace FileSystem.UnixV7;

/// <summary>One file, directory or device of a V7 volume.</summary>
public sealed record UnixV7Entry(string Name, long Size, bool IsDirectory, DateTime? LastModified, int Inode, ushort Mode) {
  internal S5Node? Node { get; init; }
}

/// <summary>
/// Reads Seventh Edition UNIX volumes. There is no magic number, so a volume is recognised the way
/// Linux' <c>v7</c> driver recognises it: by a superblock and a root directory that make sense.
/// What is read, and how it is judged, is in <c>docs/SYSV-ON-DISK.md</c>.
/// </summary>
public sealed class UnixV7Reader : IDisposable {
  private readonly S5Tree _tree;
  private readonly Stream? _owned;

  /// <summary>Gets every name on the volume, a directory before what it holds.</summary>
  public IReadOnlyList<UnixV7Entry> Entries { get; }

  /// <summary>Size of the volume in blocks (<c>s_fsize</c>).</summary>
  public int VolumeBlocks => (int)this._tree.Geometry.BlockCount;

  /// <summary>First data block (<c>s_isize</c>).</summary>
  public int FirstDataBlock => (int)this._tree.Geometry.FirstDataBlock;

  /// <summary>Blocks that no file, directory or pointer block has. What the superblock says about them is not kept up by V7.</summary>
  public int FreeBlocks => (int)this._tree.UnusedBlocks;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage => this._tree.Damage;

  /// <exception cref="InvalidDataException">There is no volume, or nothing of it can be read.</exception>
  public UnixV7Reader(Stream stream, bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(stream);
    this._owned = leaveOpen ? null : stream;
    this._tree = new S5Tree(stream, S5Family.V7);
    this.Entries = [.. this._tree.Entries.Select(e => {
      var inode = e.Node.Inode;
      return new UnixV7Entry(e.Path, e.Node.IsFolder ? 0 : this._tree.LengthOf(e.Node), e.Node.IsFolder,
        inode.ModifyTime == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(inode.ModifyTime).UtcDateTime, (int)inode.Number, inode.Mode) { Node = e.Node };
    })];
  }

  /// <summary>Returns the contents of <paramref name="entry"/>.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(UnixV7Entry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory || entry.Node is not { } node ? [] : S5Operations.Read(this._tree, entry.Name, node);
  }

  public void Dispose() {
    this._tree.Dispose();
    this._owned?.Dispose();
  }
}
