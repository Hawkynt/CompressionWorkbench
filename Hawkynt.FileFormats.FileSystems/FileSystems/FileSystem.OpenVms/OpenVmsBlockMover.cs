#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.OpenVms;

/// <summary>
/// Moves a file's blocks inside an OpenVMS volume and repoints its file header.
/// </summary>
/// <remarks>
/// <para>Files-11 describes a file with retrieval pointers in its header, and a
/// file laid out in one run has exactly one. The header knows how to serialise
/// itself — checksum included — so moving a file is the copy, a new start block
/// in that pointer, and writing the header back.</para>
///
/// <para>A file described by more than one pointer is refused: repointing the
/// first would leave the rest of the file where it was.</para>
/// </remarks>
public sealed class OpenVmsBlockMover : IFilesystemBlockMover {

  private int _clusterBlocks = 1;

  /// <summary>Reads how many blocks the volume allocates at a time.</summary>
  public void Init(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    this._clusterBlocks = OpenVmsInPlaceModifier.ReadClusterBlocks(image);
  }

  /// <summary>Allocation unit in bytes: one cluster.</summary>
  public int BlockSize => this._clusterBlocks * OpenVmsLayout.BlockSize;

  /// <summary>First byte a file may occupy: the first cluster past the volume's own structures.</summary>
  public long FirstDataByte => (OpenVmsLayout.MetadataBytes + (long)this.BlockSize - 1) / this.BlockSize * this.BlockSize;

  /// <inheritdoc />
  public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) {
    if (length <= 0 || srcOffset == dstOffset) return;

    // Overlap-safe: a run shifted forward by less than its own length
    // overwrites its own tail, and copying that front to back reads bytes
    // the copy has already replaced.
    Compression.Core.DiskImage.ExtentCopy.Move(image, srcOffset, dstOffset, length);
    if (zeroSource)
      Compression.Core.DiskImage.ExtentCopy.Zero(image, srcOffset, length);
  }

  /// <inheritdoc />
  public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(fileName);

    var oldLbn = (int)(oldOffset / OpenVmsLayout.BlockSize);
    var newLbn = (int)(newOffset / OpenVmsLayout.BlockSize);
    if (oldLbn == newLbn) return;

    var block = new byte[OpenVmsLayout.BlockSize];
    for (var fid = OpenVmsLayout.FirstUserFileId; fid <= OpenVmsLayout.MaxFiles; ++fid) {
      var at = OpenVmsLayout.FileHeaderByteOffset(fid);
      if (at + OpenVmsLayout.BlockSize > image.Length) break;

      image.Position = at;
      image.ReadExactly(block);

      OpenVmsFileHeader header;
      try {
        header = OpenVmsFileHeader.Deserialize(block);
      } catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException) {
        continue;
      }
      if (!header.InUse || header.Extents.Count == 0) continue;

      // The header is found by the block it still names rather than by the
      // file's name, so a duplicate name cannot send the wrong file somewhere.
      if (header.Extents[0].StartLbn != oldLbn) continue;
      if (header.Extents.Count > 1)
        throw new NotSupportedException(
          $"OpenVMS: '{fileName}' is described by {header.Extents.Count} retrieval pointers, " +
          "which this pass cannot restate.");

      var pointer = header.Extents[0];
      // Blocks past the ones that were copied would be taken from whoever holds them at the
      // new place.
      if (pointer.Count > (length + OpenVmsLayout.BlockSize - 1) / OpenVmsLayout.BlockSize)
        throw new NotSupportedException(
          $"OpenVMS: '{fileName}' holds {pointer.Count} blocks, more than were moved.");
      header.Extents[0] = new OpenVmsFileHeader.RetrievalPointer(newLbn, pointer.Count);

      // Serialize rewrites the header's checksum along with the pointer.
      image.Position = at;
      image.Write(header.Serialize());

      // BITMAP.SYS: what the file left first, so that the blocks both runs share stay taken.
      var bitmap = OpenVmsInPlaceModifier.ReadBitmap(image);
      bitmap.FreeRun(oldLbn, pointer.Count);
      for (var i = 0; i < pointer.Count; ++i) bitmap.MarkAllocated(newLbn + i);
      OpenVmsInPlaceModifier.WriteBitmap(image, bitmap);
      image.Flush();
      return;
    }

    throw new InvalidOperationException(
      $"OpenVMS: no file header names block {oldLbn}, so '{fileName}' cannot be repointed.");
  }
}
