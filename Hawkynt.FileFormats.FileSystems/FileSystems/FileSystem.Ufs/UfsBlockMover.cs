#pragma warning disable CS1591
using System.Buffers.Binary;
using Compression.Registry;

namespace FileSystem.Ufs;

/// <summary>
/// Moves a file's blocks inside a UFS1 volume for the defragmentation planner. The copy, the
/// pointers and the free maps are <see cref="UfsModifier"/>'s; this type knows the geometry
/// the planner asks for.
/// </summary>
public sealed class UfsBlockMover : IFilesystemBlockMover {

  private const int SuperblockOffset = UfsWriter.SuperblockOffset;
  private const int SuperblockSize = UfsWriter.SuperblockSize;
  private const int FsMagicOffset = SuperblockSize - 4;
  private const uint Ufs1Magic = (uint)UfsWriter.Ufs1Magic;
  private const int InodeSize = UfsWriter.InodeSize;

  private int _blockSize;
  private int _fragSize;
  private int _inodesPerGroup;
  private int _inodeTableFragNo;

  /// <summary>
  /// Initialises geometry from the UFS1 superblock. Must be called before any moves.
  /// Reads only the superblock (~1.4 KB) — no whole-image load.
  /// </summary>
  public void Init(Stream image) {
    Span<byte> sb = stackalloc byte[SuperblockSize];
    image.Position = SuperblockOffset;
    image.ReadExactly(sb);

    var magic = BinaryPrimitives.ReadUInt32LittleEndian(sb.Slice(FsMagicOffset, 4));
    if (magic != Ufs1Magic)
      throw new InvalidDataException($"UFS: invalid superblock magic 0x{magic:X8}.");

    _blockSize = BinaryPrimitives.ReadInt32LittleEndian(sb.Slice(48, 4));
    _fragSize = BinaryPrimitives.ReadInt32LittleEndian(sb.Slice(52, 4));
    _inodesPerGroup = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb.Slice(184, 4));
    _inodeTableFragNo = BinaryPrimitives.ReadInt32LittleEndian(sb.Slice(16, 4));
  }

  /// <summary>Filesystem block size in bytes.</summary>
  public int BlockSize => _blockSize;

  /// <summary>
  /// Byte offset where the file-data region begins, past the inode table.
  /// The defrag planner uses this as the lowest legal target offset; metadata
  /// regions (superblock, CG, inode bitmap, inode table) sit below it.
  /// </summary>
  public long DataOrigin {
    get {
      var inodeTableFrags = (_inodesPerGroup * (long)InodeSize + _fragSize - 1) / _fragSize;
      return (_inodeTableFragNo + inodeTableFrags) * (long)_fragSize;
    }
  }

  /// <summary>Converts a fragment number to a byte offset.</summary>
  public long FragToOffset(int frag) => (long)frag * _fragSize;

  /// <summary>Converts a byte offset to a fragment number.</summary>
  public int OffsetToFrag(long offset) => (int)(offset / _fragSize);

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    // Refuses a destination that holds something else.
    UfsModifier.MoveExtent(image, srcOffset, dstOffset, length, zeroSource);
  }

  /// <inheritdoc />
  /// <remarks>
  /// A file's last block may be a run of fragments whose neighbours belong to other files, so
  /// the free maps and their summaries are updated fragment by fragment, as an edit does.
  /// </remarks>
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
    => UfsModifier.Repoint(image, fileName, oldOffset, newOffset, length);
}
