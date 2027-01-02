using Compression.Core.DiskImage;
using Compression.Registry;

namespace FileSystem.SysV;

/// <summary>
/// Moves blocks of files and points to them anew. Which pointer names a block is read once; from
/// then on the moves themselves say it, because a run that is held outside the volume is still
/// named by a pointer to the place where another one may lie by now.
/// </summary>
/// <remarks>
/// While blocks move, the free list does not fit the files. <see cref="Finish"/> builds it anew.
/// </remarks>
internal sealed class S5Mover(S5Family family) : IFilesystemBlockMover {
  private readonly record struct Owner(long Pointer, int PointerSize, string File);

  private readonly Dictionary<long, Owner> _owners = [];
  private readonly List<(long Block, Owner Owner)> _held = [];
  private S5Geometry? _geometry;

  public int BlockSize => this._geometry?.BlockSize ?? 0;
  public long FirstDataByte => this._geometry?.FirstDataByte ?? 0;
  public bool RepointsRunsIndependently => true;
  public bool SupportsHeldRuns => true;

  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  public void Init(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    using var tree = new S5Tree(image, family);
    S5Editor.RequireChangeable(tree);
    this._geometry = tree.Geometry;
    this._owners.Clear();
    this._held.Clear();
    var seen = new HashSet<S5Node>();
    foreach (var (path, node) in tree.Entries) {
      if (node.IsFolder || !seen.Add(node)) continue;
      foreach (var run in node.Runs)
        for (var i = 0; i < run.Count; ++i)
          this._owners.Add(run.Block + i, new Owner(run.Pointer + (long)i * run.PointerSize, run.PointerSize, path));
    }
  }

  /// <summary>
  /// Makes the free list fit the files. The blocks that held it may hold files now, so that the
  /// old list is dropped before anything judges the volume by it.
  /// </summary>
  public void Finish(Stream image) {
    var g = this._geometry!;
    if (!g.IsLegacy) {
      // One entry that is no block for files: an empty list is a right one on some systems.
      var list = new byte[g.Fields.Free - g.Fields.FreeCount + 4];
      g.Write16(list, 1);
      g.Write32(list.AsSpan(^4..), 1);
      image.Position = g.Start + g.Fields.At + g.Fields.FreeCount;
      image.Write(list);
    }
    S5Editor.Edit(image, family, _ => true);
  }

  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    if (length <= 0 || srcOffset == dstOffset) return;
    ExtentCopy.Move(image, srcOffset, dstOffset, length);
    if (!zeroSource) return;
    // Where both places overlap, the moved bytes lie in the old one.
    if (dstOffset > srcOffset && dstOffset < srcOffset + length) length = dstOffset - srcOffset;
    else if (dstOffset < srcOffset && srcOffset < dstOffset + length) (srcOffset, length) = (dstOffset + length, srcOffset - dstOffset);
    ExtentCopy.Zero(image, srcOffset, length);
  }

  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
    => this.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length, releaseOldSpace: true);

  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length, bool releaseOldSpace) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(fileName);
    if (this._geometry == null) this.Init(image);
    var g = this._geometry!;
    if ((newOffset - g.Start) % g.BlockSize != 0 || (oldOffset - g.Start) % g.BlockSize != 0)
      throw new NotSupportedException($"{g.Name}: a block of {g.BlockSize} bytes cannot be moved from {oldOffset} to {newOffset}.");
    var (oldBlock, newBlock, count) = ((oldOffset - g.Start) / g.BlockSize, (newOffset - g.Start) / g.BlockSize, (length + g.BlockSize - 1) / g.BlockSize);
    if (oldBlock == newBlock || count == 0) return;
    if (newBlock < g.FirstDataBlock || newBlock + count > g.BlockCount)
      throw new NotSupportedException($"{g.Name}: {newOffset} is no place for files on this volume.");

    var moved = new Owner[count];
    for (var i = 0; i < count; ++i) moved[i] = this.Take(oldBlock + i, fileName, held: !releaseOldSpace);
    Span<byte> pointer = stackalloc byte[4];
    for (var i = 0; i < count; ++i) {
      // Whoever still has the place is held outside by now.
      if (this._owners.Remove(newBlock + i, out var displaced)) this._held.Add((newBlock + i, displaced));
      this._owners.Add(newBlock + i, moved[i]);
      if (moved[i].PointerSize == 3) g.Write24(pointer, (uint)(newBlock + i));
      else g.Write32(pointer, (uint)(newBlock + i));
      image.Position = moved[i].Pointer;
      image.Write(pointer[..moved[i].PointerSize]);
    }
    image.Flush();
  }

  private Owner Take(long block, string file, bool held) {
    if (held) {
      var at = this._held.FindIndex(h => h.Block == block && h.Owner.File.Equals(file, StringComparison.OrdinalIgnoreCase));
      if (at >= 0) {
        var owner = this._held[at].Owner;
        this._held.RemoveAt(at);
        return owner;
      }
    }
    if (this._owners.TryGetValue(block, out var current) && current.File.Equals(file, StringComparison.OrdinalIgnoreCase)) {
      this._owners.Remove(block);
      return current;
    }
    throw new InvalidOperationException($"{this._geometry!.Name}: block {block} does not belong to '{file}'.");
  }
}
