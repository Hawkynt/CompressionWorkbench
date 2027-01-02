#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.SysV;

/// <summary>
/// Reports where the bytes of a System V volume are: its structures, folders, pointer blocks and the
/// blocks that hold the free list as reserved, the blocks of each file under its first name, and
/// what is free. Each run of a file is an extent of its own, in the order of the file.
/// </summary>
public static class SysVExtentMap {
  /// <summary>Enumerates the extents; none if the volume cannot be read.</summary>
  public static IEnumerable<DefragBlockInfo> Enumerate(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    return S5Operations.Layout(image, S5Family.SystemV);
  }
}
