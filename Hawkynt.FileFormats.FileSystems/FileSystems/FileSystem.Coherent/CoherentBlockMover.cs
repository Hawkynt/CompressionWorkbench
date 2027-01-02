#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.SysV;

namespace FileSystem.Coherent;

/// <summary>
/// Moves blocks of files inside a Coherent volume and points to them anew. Folders and pointer
/// blocks stay where they are.
/// </summary>
/// <remarks>
/// One instance serves the moves of one plan, in their order. The list of free blocks fits again
/// after <see cref="Finish"/>.
/// </remarks>
public sealed class CoherentBlockMover : IFilesystemBlockMover {
  private readonly S5Mover _blocks = new(S5Family.Coherent);

  /// <summary>Reads which pointer names which block.</summary>
  public void Init(Stream image) => this._blocks.Init(image);

  /// <summary>Builds the list of free blocks anew, once every move is done.</summary>
  public void Finish(Stream image) => this._blocks.Finish(image);

  /// <summary>Bytes of a block.</summary>
  public int BlockSize => this._blocks.BlockSize;

  /// <summary>First byte a file may occupy.</summary>
  public long FirstDataByte => this._blocks.FirstDataByte;

  /// <inheritdoc />
  public bool RepointsRunsIndependently => true;

  /// <inheritdoc />
  public bool SupportsHeldRuns => true;

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false)
    => this._blocks.MoveExtent(image, srcOffset, dstOffset, length, zeroSource);

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
    => this._blocks.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length);

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length, bool releaseOldSpace)
    => this._blocks.UpdateAllocationAfterMove(image, fileName, oldOffset, newOffset, length, releaseOldSpace);
}
