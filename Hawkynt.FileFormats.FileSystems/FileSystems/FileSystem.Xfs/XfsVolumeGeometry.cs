using System.Buffers.Binary;
using Compression.Core.Checksums;

namespace FileSystem.Xfs;

/// <summary>Turns the block numbers XFS stores into places in the image, and checks its checksums.</summary>
internal static class XfsVolumeGeometry {
  /// <summary>
  /// The place of a block counted from the start of the volume.
  /// </summary>
  /// <remarks>
  /// A stored block number is the number of an allocation group followed by
  /// <paramref name="agBlockLog" /> bits for the block inside it. Only when a group is a power of
  /// two blocks long is that the same as counting blocks.
  /// </remarks>
  /// <returns>-1 when the number names a block that no group has.</returns>
  public static long LinearBlock(ulong fsBlock, uint agBlocks, int agBlockLog) {
    var group = fsBlock >> agBlockLog;
    var block = fsBlock & ((1UL << agBlockLog) - 1);
    return block >= agBlocks || group > uint.MaxValue ? -1 : (long)(group * agBlocks + block);
  }

  /// <summary>The stored number of the block <paramref name="linear" /> blocks into the volume.</summary>
  public static ulong StoredBlock(long linear, uint agBlocks, int agBlockLog)
    => (ulong)(linear / agBlocks) << agBlockLog | (ulong)(linear % agBlocks);

  /// <summary>The hash under which the index of a folder lists a name.</summary>
  public static uint HashName(ReadOnlySpan<byte> name) {
    uint hash = 0;
    for (; name.Length >= 4; name = name[4..])
      hash = (uint)name[0] << 21 ^ (uint)name[1] << 14 ^ (uint)name[2] << 7 ^ name[3] ^ uint.RotateLeft(hash, 28);
    return name.Length switch {
      3 => (uint)name[0] << 14 ^ (uint)name[1] << 7 ^ name[2] ^ uint.RotateLeft(hash, 21),
      2 => (uint)name[0] << 7 ^ name[1] ^ uint.RotateLeft(hash, 14),
      1 => name[0] ^ uint.RotateLeft(hash, 7),
      _ => hash,
    };
  }

  /// <summary>Whether the CRC-32C at <paramref name="crcOffset" /> is that of the block with zeros in its place.</summary>
  public static bool ChecksumMatches(Span<byte> block, int crcOffset) {
    var field = block.Slice(crcOffset, sizeof(uint));
    var stored = BinaryPrimitives.ReadUInt32LittleEndian(field);
    field.Clear();
    var matches = Crc32.Compute(block, Crc32.Castagnoli) == stored;
    BinaryPrimitives.WriteUInt32LittleEndian(field, stored);
    return matches;
  }
}
