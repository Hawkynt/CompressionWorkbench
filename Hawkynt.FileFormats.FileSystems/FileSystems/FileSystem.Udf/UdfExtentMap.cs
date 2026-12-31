#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.Udf;

/// <summary>
/// Names what every block of a UDF (ECMA-167) image is used for: the volume structures, the File
/// Set Descriptor, every File Entry, directory and file extent, the blocks that hold continued
/// allocation descriptors, hidden files (extended attributes, streams) and the space sets. Blocks
/// the volume counts as used but nothing names, and everything outside the partitions, are
/// reported as reserved, so that what is left really is free.
/// </summary>
public static class UdfExtentMap {

  /// <summary>
  /// Lists the used byte ranges as <see cref="UdfReader"/> found them. A file's extent ends with
  /// the file, not with its block. An image that is not a readable UDF volume has none.
  /// </summary>
  public static IEnumerable<DefragBlockInfo> Enumerate(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    try {
      using var reader = new UdfReader(image, leaveOpen: true);
      return reader.Layout();
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException or OverflowException) {
      return [];
    }
  }
}
