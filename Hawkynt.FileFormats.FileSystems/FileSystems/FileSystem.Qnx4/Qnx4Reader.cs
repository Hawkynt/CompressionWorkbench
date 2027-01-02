#pragma warning disable CS1591
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

/// <summary>
/// Reads the files, folders and symbolic links of a QNX4 volume (QNX 4, 1991 to 2001, and the
/// <c>fs-qnx4</c> of QNX 6). The layout is in <c>docs/QNX4-ON-DISK.md</c>.
/// </summary>
public sealed class Qnx4Reader : IDisposable {
  private readonly Qnx4Tree _tree;
  private readonly List<Qnx4Entry> _entries;

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<Qnx4Entry> Entries => this._entries;

  /// <summary>
  /// Defines the block size constant value.
  /// </summary>
  public const int BlockSize = Qnx4Layout.BlockSize;

  /// <summary>
  /// Initializes a new instance of <see cref="Qnx4Reader"/>.
  /// </summary>
  public Qnx4Reader(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    this._tree = new Qnx4Tree(stream);
    this._entries = [.. this._tree.Entries.Select(e => {
      var (number, count) = e.Node.Inode.FirstExtent;
      return new Qnx4Entry {
        Name = e.Path, Size = Qnx4Tree.LengthOf(e.Node), IsDirectory = e.Node.IsFolder, Node = e.Node,
        FirstExtentBlock = number, ExtentBlockCount = count,
      };
    })];
  }

  /// <summary>
  /// Copies an entry's bytes into <paramref name="destination" /> a block at a
  /// time, so an entry larger than a byte[] can hold is extracted like any other.
  /// </summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public void ExtractTo(Qnx4Entry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    if (entry.Node is not { } node) throw new ArgumentException("The entry does not come from this reader.", nameof(entry));
    Qnx4Tree.RequireSound(entry.Name, node);
    this._tree.CopyTo(node, destination);
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(Qnx4Entry entry) {
    using var content = new MemoryStream();
    this.ExtractTo(entry, content);
    return content.ToArray();
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => this._tree.Dispose();
}
