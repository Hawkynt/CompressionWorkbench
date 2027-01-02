#pragma warning disable CS1591
using Compression.Core.DiskImage;
using Compression.Registry;
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

/// <summary>
/// Moves blocks of files inside a QNX4 volume and writes their extents anew. Folders, extent
/// blocks and the files of the system stay where they are.
/// </summary>
/// <remarks>
/// One instance serves the moves of one plan, in their order. Whose block is where is read once;
/// from then on the moves themselves say it, because a run that is held outside the volume is still
/// named by the place where another one may lie by now. The bitmap fits again after
/// <see cref="Finish"/>.
/// </remarks>
public sealed class Qnx4BlockMover : IFilesystemBlockMover {
  private sealed record Owner(Qnx4Node Node, string File, uint[] Blocks);

  private readonly Dictionary<uint, (Owner Owner, int Index)> _owners = [];
  private readonly List<(uint Block, Owner Owner, int Index)> _held = [];
  private HashSet<uint>? _reserved;
  private uint _first;
  private uint _end;

  /// <summary>Bytes of a block.</summary>
  public int BlockSize => Qnx4Layout.BlockSize;

  /// <summary>First byte a file may occupy: behind the boot block and the superblock.</summary>
  public long FirstDataByte => 2 * Qnx4Layout.BlockSize;

  /// <inheritdoc />
  public bool RepointsRunsIndependently => true;

  /// <inheritdoc />
  public bool SupportsHeldRuns => true;

  /// <summary>Reads which file has which block.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  public void Init(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    using var tree = new Qnx4Tree(image);
    Qnx4Editor.RequireChangeable(tree);
    if (tree.IsLegacy) throw new NotSupportedException("QNX4: an earlier version wrote this volume; it has to be laid out anew before its files can move.");
    this._owners.Clear();
    this._held.Clear();
    this._first = 2;
    this._end = tree.BlockCount;
    this._reserved = [];
    for (var block = 0u; block < this._end; ++block)
      if (tree.IsReserved(block)) this._reserved.Add(block);
    var seen = new HashSet<Qnx4Node>();
    foreach (var (path, node) in tree.Entries) {
      if (!Qnx4Tree.IsMovable(node) || !seen.Add(node)) continue;
      var owner = new Owner(node, path, [.. node.Runs.SelectMany(r => Enumerable.Range(0, (int)r.Count).Select(i => r.Block + (uint)i))]);
      for (var i = 0; i < owner.Blocks.Length; ++i) this._owners.Add(owner.Blocks[i], (owner, i));
    }
  }

  /// <summary>Makes the bitmap fit the files, once every move is done.</summary>
  public void Finish(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    HashSet<uint> reserved = this._reserved ?? [];
    var free = new HashSet<uint>();
    using (var tree = new Qnx4Tree(image)) {
      // What the old bitmap says of the places the files left is no longer so.
      for (var block = 0u; block < tree.BlockCount; ++block)
        if (tree.IsFree(block) || tree.IsReserved(block) && !reserved.Contains(block)) free.Add(block);
    }
    Qnx4Editor.Edit(image, editor => editor.SetUsed(block => !free.Contains(block)));
  }

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    if (length <= 0 || srcOffset == dstOffset) return;
    ExtentCopy.Move(image, srcOffset, dstOffset, length);
    if (!zeroSource) return;
    // Where both places overlap, the moved bytes lie in the old one.
    if (dstOffset > srcOffset && dstOffset < srcOffset + length) length = dstOffset - srcOffset;
    else if (dstOffset < srcOffset && srcOffset < dstOffset + length) (srcOffset, length) = (dstOffset + length, srcOffset - dstOffset);
    ExtentCopy.Zero(image, srcOffset, length);
  }

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
    => this.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length, releaseOldSpace: true);

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length, bool releaseOldSpace) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(fileName);
    if (this._reserved == null) this.Init(image);
    if (newOffset % this.BlockSize != 0 || oldOffset % this.BlockSize != 0)
      throw new NotSupportedException($"QNX4: a block of {this.BlockSize} bytes cannot be moved from {oldOffset} to {newOffset}.");
    var (oldBlock, newBlock, count) = ((uint)(oldOffset / this.BlockSize), (uint)(newOffset / this.BlockSize), (int)((length + this.BlockSize - 1) / this.BlockSize));
    if (oldBlock == newBlock || count == 0) return;
    if (newBlock < this._first || newBlock + (long)count > this._end) throw new NotSupportedException($"QNX4: {newOffset} is no place for files on this volume.");

    var moved = new (Owner Owner, int Index)[count];
    for (var i = 0; i < count; ++i) moved[i] = this.Take(oldBlock + (uint)i, fileName, held: !releaseOldSpace);
    for (var i = 0; i < count; ++i) {
      var block = newBlock + (uint)i;
      // Whoever still has the place is held outside by now.
      if (this._owners.Remove(block, out var displaced)) this._held.Add((block, displaced.Owner, displaced.Index));
      this._owners.Add(block, moved[i]);
      moved[i].Owner.Blocks[moved[i].Index] = block;
    }

    void Write(long at, byte[] bytes) {
      image.Position = at;
      image.Write(bytes, 0, bytes.Length);
    }
    foreach (var owner in moved.Select(m => m.Owner).Distinct()) {
      var runs = Qnx4Extents.Joined(owner.Blocks.Select(b => new Qnx4Run(b, 1)));
      if (Qnx4Extents.ChainLength(runs.Count) > owner.Node.Chain.Count)
        throw new NotSupportedException($"QNX4: '{owner.File}' would lie in more pieces than its extent blocks can hold.");
      Qnx4Extents.Write(owner.Node.Inode, runs, owner.Node.Chain, Write);
      Write(owner.Node.Inode.At, owner.Node.Inode.Bytes);
    }
    image.Flush();
  }

  private (Owner Owner, int Index) Take(uint block, string file, bool held) {
    if (held) {
      var at = this._held.FindIndex(h => h.Block == block && h.Owner.File.Equals(file, StringComparison.OrdinalIgnoreCase));
      if (at >= 0) {
        var (_, owner, index) = this._held[at];
        this._held.RemoveAt(at);
        return (owner, index);
      }
    }
    if (this._owners.TryGetValue(block, out var current) && current.Owner.File.Equals(file, StringComparison.OrdinalIgnoreCase)) {
      this._owners.Remove(block);
      return current;
    }
    throw new InvalidOperationException($"QNX4: block {block} does not belong to '{file}'.");
  }
}
