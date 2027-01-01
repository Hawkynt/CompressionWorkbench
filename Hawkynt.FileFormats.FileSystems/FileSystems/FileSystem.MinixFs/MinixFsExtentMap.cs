#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.MinixFs;

/// <summary>
/// Reports where the bytes of a MINIX volume of any version are: its structures, folders and
/// pointer blocks as reserved, the blocks of each file and link under its first name, and what is
/// free. Each run of a file is an extent of its own, in the order of the file. A block that is
/// marked as in use but belongs to nothing is reserved, and so is what lies behind the volume.
/// </summary>
public static class MinixFsExtentMap {
  /// <summary>Enumerates the extents; none if the volume cannot be read.</summary>
  public static IEnumerable<DefragBlockInfo> Enumerate(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    return MinixOperations.Layout(image);
  }
}
