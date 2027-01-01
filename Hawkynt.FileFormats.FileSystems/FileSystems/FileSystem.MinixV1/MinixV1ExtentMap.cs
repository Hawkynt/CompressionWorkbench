#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.MinixFs;

namespace FileSystem.MinixV1;

/// <summary>
/// Reports where a MINIX v1 volume's bytes are; see <see cref="MinixFsExtentMap"/>.
/// </summary>
public static class MinixV1ExtentMap {
  /// <summary>Enumerates the extents; none if the volume cannot be read.</summary>
  public static IEnumerable<DefragBlockInfo> Enumerate(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    return MinixOperations.Layout(image, MinixMountedVersion.V1);
  }
}
