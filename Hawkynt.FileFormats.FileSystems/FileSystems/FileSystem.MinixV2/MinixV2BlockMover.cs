#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.MinixFs;

namespace FileSystem.MinixV2;

/// <summary>
/// Moves blocks of files inside a MINIX v2 volume, points to them anew and keeps the
/// zone bitmap with them. Folders and pointer blocks stay where they are.
/// </summary>
/// <remarks>One instance serves the moves of one plan, in their order.</remarks>
public sealed class MinixV2BlockMover : IFilesystemBlockMover {
  private readonly MinixZoneMover _zones = new();

  /// <summary>Reads which pointer names which block.</summary>
  public void Init(Stream image) => this._zones.Init(image);

  /// <summary>Bytes of a block, which is also a zone.</summary>
  public int BlockSize => this._zones.BlockSize;

  /// <summary>First byte a file may occupy.</summary>
  public long FirstDataByte => this._zones.FirstDataByte;

  /// <inheritdoc />
  public bool RepointsRunsIndependently => true;

  /// <inheritdoc />
  public bool SupportsHeldRuns => true;

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false)
    => MinixZoneMover.Move(image, srcOffset, dstOffset, length, zeroSource);

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
    => this.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length, releaseOldSpace: true);

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length, bool releaseOldSpace)
    => this._zones.Repoint(image, fileName, oldOffset, newOffset, length, held: !releaseOldSpace);
}
