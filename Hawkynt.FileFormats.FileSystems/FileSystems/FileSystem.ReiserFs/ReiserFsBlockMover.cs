#pragma warning disable CS1591
using System.Buffers.Binary;
using Compression.Core.DiskImage;
using Compression.Registry;

namespace FileSystem.ReiserFs;

/// <summary>
/// Moves blocks of files inside a ReiserFS volume, points to them anew and keeps the block maps
/// with them. Log, maps and tree stay where they are.
/// </summary>
/// <remarks>
/// One instance serves the moves of one plan, in their order. Which pointer names a block is read
/// once; from then on the moves themselves say it, because a run that is held outside the volume is
/// still named by a pointer to the place where another one may lie by now.
/// </remarks>
public sealed class ReiserFsBlockMover : IFilesystemBlockMover {
  private readonly record struct Owner(long Pointer, string File);

  private readonly Dictionary<long, Owner> _owners = [];
  private readonly List<(long Block, Owner Owner)> _held = [];
  private long _blockCount;

  /// <summary>Reads which pointer names which block.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged, or was not unmounted.</exception>
  public void Init(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    using var volume = new ReiserFsVolume(image);
    ReiserFsOperations.RequireChangeable(volume);
    (this.BlockSize, this._blockCount) = (volume.BlockSize, volume.BlockCount);
    this.FirstDataByte = volume.MapBlock(0) * volume.BlockSize + volume.BlockSize;
    this._owners.Clear();
    this._held.Clear();
    foreach (var (item, path) in volume.Paths())
      foreach (var run in item.Runs)
        for (var i = 0; i < run.Count; ++i) this._owners.Add(run.Block + i, new(run.Pointer + i * 4L, path));
  }

  /// <summary>Block size in bytes, as the superblock records it.</summary>
  public int BlockSize { get; private set; }

  /// <summary>First byte behind the superblock and the first block map.</summary>
  public long FirstDataByte { get; private set; }

  /// <summary>Each call changes the pointers of the run it is given and nothing else.</summary>
  public bool RepointsRunsIndependently => true;

  /// <summary>A run may be held outside the volume while others move, so that a full volume can be arranged too.</summary>
  public bool SupportsHeldRuns => true;

  /// <summary>Copies the bytes of a run, and clears what it leaves behind if asked to.</summary>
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
    if (this.BlockSize == 0) this.Init(image);
    if (oldOffset % this.BlockSize != 0 || newOffset % this.BlockSize != 0)
      throw new NotSupportedException($"ReiserFS: a block of {this.BlockSize} bytes cannot be moved from {oldOffset} to {newOffset}.");
    var (from, to, count) = (oldOffset / this.BlockSize, newOffset / this.BlockSize, (length + this.BlockSize - 1) / this.BlockSize);
    if (from == to || count == 0) return;
    if (newOffset < this.FirstDataByte || to + count > this._blockCount) throw new NotSupportedException($"ReiserFS: {newOffset} is no place for files on this volume.");

    var moved = new Owner[count];
    for (var i = 0; i < count; ++i) moved[i] = this.Take(from + i, fileName, held: !releaseOldSpace);
    for (var i = 0; i < count; ++i)
      if (!this._owners.ContainsKey(from + i)) this.Mark(image, from + i, used: false);

    Span<byte> pointer = stackalloc byte[4];
    for (var i = 0; i < count; ++i) {
      // Whoever still has the place is held outside by now.
      if (this._owners.Remove(to + i, out var displaced)) this._held.Add((to + i, displaced));
      this._owners.Add(to + i, moved[i]);
      this.Mark(image, to + i, used: true);
      BinaryPrimitives.WriteUInt32LittleEndian(pointer, (uint)(to + i));
      image.Position = moved[i].Pointer;
      image.Write(pointer);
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
    throw new InvalidOperationException($"ReiserFS: block {block} does not belong to '{file}'.");
  }

  private void Mark(Stream image, long block, bool used) {
    var perMap = this.BlockSize * 8L;
    var at = (block < perMap ? this.FirstDataByte - this.BlockSize : block / perMap * perMap * this.BlockSize) + block % perMap / 8;
    image.Position = at;
    var value = image.ReadByte();
    var mask = 1 << (int)(block % 8);
    image.Position = at;
    image.WriteByte((byte)(used ? value | mask : value & ~mask));
  }
}
