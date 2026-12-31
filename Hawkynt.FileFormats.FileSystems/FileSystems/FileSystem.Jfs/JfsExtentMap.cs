#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.Jfs;

/// <summary>
/// Reads a JFS volume's layout: which blocks are in use, and for the blocks a
/// file's own xtree names, which file they belong to.
/// </summary>
/// <remarks>
/// <para>The block map holds one bit per block, set when the block is
/// allocated. What it leaves clear is exactly the free space — including the
/// blocks a removed file used to occupy, which still hold its bytes. The pages
/// of the map are found through the extent tree of the map's own inode, and
/// each states which range it covers.</para>
///
/// <para>The bitmap alone says which blocks are taken and nothing about by
/// whom, which is enough to wipe a volume and not enough to lay one out again:
/// a run with no owner has nothing to repoint. So each file's extents are read
/// from its xtree and reported under its name, and what the bitmap claims
/// beyond them is the volume's own structures.</para>
/// </remarks>
public static class JfsExtentMap {

  /// <summary>
  /// Enumerates the value. A volume whose map cannot be read reports no extents at all.
  /// </summary>
  public static IEnumerable<DefragBlockInfo> Enumerate(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    try {
      using var reader = new JfsReader(image);
      return reader.Layout();
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      return [];
    }
  }
}
