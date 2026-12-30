#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Numerics;
using Compression.Core.Checksums;

namespace FileSystem.Ext;

/// <summary>
/// The crc32c sums an ext4 volume with <c>metadata_csum</c> carries, and where in
/// each structure they sit.
/// </summary>
/// <remarks>
/// <para>Every one of them is salted with the volume's own seed, so a structure
/// lifted from one volume into another fails its sum rather than being read as
/// belonging there. The seed is derived from the volume's identity, or stored
/// outright when the volume declares <c>metadata_csum_seed</c> — which is what
/// lets the identity be changed later without rewriting every sum on the disk.</para>
///
/// <para>Two of them are salted twice over: an inode's and a directory block's are
/// seeded with the inode's number and generation as well, so neither can be moved
/// to another inode either.</para>
/// </remarks>
internal static class ExtChecksums {

  /// <summary>Byte in a directory tail's file-type slot that marks it as a sum, not an entry.</summary>
  internal const byte DirectoryTailMarker = 0xDE;

  /// <summary>Bytes a directory block gives up at its end to carry a sum.</summary>
  internal const int DirectoryTailBytes = 12;

  /// <summary>
  /// crc32c of <paramref name="data" />, continuing from <paramref name="seed" /> and
  /// left uninverted — which is the convention ext4 sums under, so that one sum can
  /// be fed straight into the next.
  /// </summary>
  internal static uint Crc32c(uint seed, ReadOnlySpan<byte> data) {
    var crc = seed;
    for (; data.Length >= sizeof(ulong); data = data[sizeof(ulong)..])
      crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
    foreach (var b in data)
      crc = BitOperations.Crc32C(crc, b);

    return crc;
  }

  private static uint Crc32c(uint seed, uint value) {
    Span<byte> bytes = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
    return Crc32c(seed, bytes);
  }

  /// <summary>The volume's seed, as derived from its identity when it is not stored.</summary>
  internal static uint SeedFromUuid(ReadOnlySpan<byte> uuid) => Crc32c(0xFFFFFFFFu, uuid);

  /// <summary>The seed an inode's own structures are salted with.</summary>
  internal static uint InodeSeed(uint volumeSeed, uint inode, uint generation)
    => Crc32c(Crc32c(volumeSeed, inode), generation);

  /// <summary>
  /// Stamps an inode with its own sum, over itself with the two halves of that sum
  /// blanked.
  /// </summary>
  internal static void StampInode(Span<byte> inode, int inodeSize, uint seed) {
    const int checksumLow = 0x7C;
    const int checksumHigh = 0x82;
    const int classicInodeSize = 128;

    BinaryPrimitives.WriteUInt16LittleEndian(inode[checksumLow..], 0);

    // The high half lives past the classic inode, and only counts when the inode
    // says it uses enough of the space there to reach it.
    var hasHigh = inodeSize > classicInodeSize
      && BinaryPrimitives.ReadUInt16LittleEndian(inode[classicInodeSize..]) >= 4;
    if (hasHigh) BinaryPrimitives.WriteUInt16LittleEndian(inode[checksumHigh..], 0);

    var crc = Crc32c(seed, inode[..inodeSize]);

    BinaryPrimitives.WriteUInt16LittleEndian(inode[checksumLow..], (ushort)(crc & 0xFFFF));
    if (hasHigh) BinaryPrimitives.WriteUInt16LittleEndian(inode[checksumHigh..], (ushort)(crc >> 16));
  }

  /// <summary>
  /// Writes the twelve-byte tail a directory block ends with: an entry shaped so no
  /// reader mistakes it for one, holding the sum of everything before it.
  /// </summary>
  internal static void StampDirectoryTail(Span<byte> block, int blockSize, uint inodeSeed) {
    var tail = blockSize - DirectoryTailBytes;
    BinaryPrimitives.WriteUInt32LittleEndian(block[tail..], 0);              // inode 0: not an entry
    BinaryPrimitives.WriteUInt16LittleEndian(block[(tail + 4)..], DirectoryTailBytes);
    block[tail + 6] = 0;                                                    // no name
    block[tail + 7] = DirectoryTailMarker;

    var crc = Crc32c(inodeSeed, block[..tail]);
    BinaryPrimitives.WriteUInt32LittleEndian(block[(blockSize - 4)..], crc);
  }

  /// <summary>The sum of one of a group's two bitmaps, split across the descriptor.</summary>
  internal static void StampBitmap(Span<byte> descriptor, int descriptorSize,
                                   ReadOnlySpan<byte> bitmap, int meaningfulBytes, uint volumeSeed,
                                   bool isBlockBitmap) {
    var crc = Crc32c(volumeSeed, bitmap[..meaningfulBytes]);
    var low = isBlockBitmap ? 0x18 : 0x1A;
    var high = isBlockBitmap ? 0x38 : 0x3A;
    BinaryPrimitives.WriteUInt16LittleEndian(descriptor[low..], (ushort)(crc & 0xFFFF));
    if (descriptorSize >= 64)
      BinaryPrimitives.WriteUInt16LittleEndian(descriptor[high..], (ushort)(crc >> 16));
  }

  /// <summary>
  /// Stamps a group descriptor, over the group's number and then the descriptor
  /// itself with its own sum blanked.
  /// </summary>
  internal static void StampGroupDescriptor(Span<byte> descriptor, int descriptorSize,
                                            uint group, uint volumeSeed) {
    const int checksumOffset = 0x1E;
    BinaryPrimitives.WriteUInt16LittleEndian(descriptor[checksumOffset..], 0);
    var crc = Crc32c(Crc32c(volumeSeed, group), descriptor[..descriptorSize]);
    BinaryPrimitives.WriteUInt16LittleEndian(descriptor[checksumOffset..], (ushort)(crc & 0xFFFF));
  }

  /// <summary>What every block of the orphan file opens its tail with.</summary>
  internal const uint OrphanBlockMagic = 0x0B10CA04;

  /// <summary>
  /// Writes the tail of one orphan-file block: the magic that marks it as one, and
  /// a sum salted with the file's inode and the block's own place on the disk, so
  /// the block cannot be read as belonging anywhere else.
  /// </summary>
  internal static void StampOrphanBlock(Span<byte> block, int blockSize, uint volumeSeed,
                                        uint inode, long physicalBlock) {
    const int tailBytes = 8;
    var summed = (blockSize - tailBytes) / 4 * 4;

    BinaryPrimitives.WriteUInt32LittleEndian(block[(blockSize - tailBytes)..], OrphanBlockMagic);

    Span<byte> salt = stackalloc byte[16];
    BinaryPrimitives.WriteUInt64LittleEndian(salt, inode);
    BinaryPrimitives.WriteUInt64LittleEndian(salt[8..], (ulong)physicalBlock);
    var crc = Crc32c(Crc32c(volumeSeed, salt), block[..summed]);
    BinaryPrimitives.WriteUInt32LittleEndian(block[(blockSize - 4)..], crc);
  }

  /// <summary>Stamps a superblock, over everything ahead of the sum's own place.</summary>
  internal static void StampSuperblock(Span<byte> superblock) {
    const int checksumOffset = 0x3FC;
    var crc = Crc32c(0xFFFFFFFFu, superblock[..checksumOffset]);
    BinaryPrimitives.WriteUInt32LittleEndian(superblock[checksumOffset..], crc);
  }

  // ── Checking what a volume carries ──────────────────────────────────────

  /// <summary>Whether a superblock carries its right sum.</summary>
  internal static bool SuperblockMatches(ReadOnlySpan<byte> superblock) {
    var stamped = superblock.ToArray();
    StampSuperblock(stamped);
    return superblock.SequenceEqual(stamped);
  }

  /// <summary>Whether an inode carries its right sum.</summary>
  internal static bool InodeMatches(ReadOnlySpan<byte> inode, uint inodeSeed) {
    var stamped = inode.ToArray();
    StampInode(stamped, stamped.Length, inodeSeed);
    return inode.SequenceEqual(stamped);
  }

  /// <summary>Whether a group descriptor of a volume with <c>metadata_csum</c> carries its right sum.</summary>
  internal static bool GroupDescriptorMatches(ReadOnlySpan<byte> descriptor, uint group, uint volumeSeed) {
    var stamped = descriptor.ToArray();
    StampGroupDescriptor(stamped, stamped.Length, group, volumeSeed);
    return descriptor.SequenceEqual(stamped);
  }

  /// <summary>
  /// Whether a group descriptor of a volume with <c>uninit_bg</c> alone carries its right sum:
  /// a crc16 over the volume's identity, the group's number and the descriptor without the sum.
  /// </summary>
  internal static bool GroupDescriptorMatchesCrc16(ReadOnlySpan<byte> descriptor, uint group, ReadOnlySpan<byte> uuid) {
    const int checksumOffset = 0x1E;
    Span<byte> number = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(number, group);
    var crc = new Crc16(initialValue: 0xFFFF);
    crc.Update(uuid);
    crc.Update(number);
    crc.Update(descriptor[..checksumOffset]);
    crc.Update(descriptor[(checksumOffset + 2)..]);
    return BinaryPrimitives.ReadUInt16LittleEndian(descriptor[checksumOffset..]) == crc.Value;
  }

  /// <summary>Whether a block of an extent tree carries its right sum, which follows the room for its entries.</summary>
  internal static bool ExtentBlockMatches(ReadOnlySpan<byte> block, int checksumOffset, uint inodeSeed)
    => checksumOffset + 4 <= block.Length
      && BinaryPrimitives.ReadUInt32LittleEndian(block[checksumOffset..]) == Crc32c(inodeSeed, block[..checksumOffset]);

  /// <summary>The length of a directory entry; blocks of 64 KiB need more than the 16 bits it has.</summary>
  internal static int RecordLength(ReadOnlySpan<byte> entry, int blockSize) {
    var stored = BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]);
    if (blockSize < 65536) return stored;
    return stored is 0 or 65535 ? 65536 : (stored & 0xFFFC) | (stored & 3) << 16;
  }

  /// <summary>
  /// Whether a block of a folder carries its right sum: in its last twelve bytes, or behind the
  /// hash table when the block belongs to a folder's index.
  /// </summary>
  internal static bool FolderBlockMatches(ReadOnlySpan<byte> block, bool isIndexed, bool isFirst, uint inodeSeed) {
    if (isIndexed && (isFirst || RecordLength(block, block.Length) == block.Length))
      return IndexBlockMatches(block, inodeSeed);

    var tail = block[^DirectoryTailBytes..];
    return BinaryPrimitives.ReadUInt32LittleEndian(tail) == 0
      && BinaryPrimitives.ReadUInt16LittleEndian(tail[4..]) == DirectoryTailBytes
      && tail[6] == 0 && tail[7] == DirectoryTailMarker
      && BinaryPrimitives.ReadUInt32LittleEndian(tail[8..]) == Crc32c(inodeSeed, block[..^DirectoryTailBytes]);
  }

  private static bool IndexBlockMatches(ReadOnlySpan<byte> block, uint inodeSeed) {
    // The table starts behind "." and ".." and eight bytes about the hash in the first block, and
    // behind one empty entry in the others. It opens with its room and its length, in entries.
    var table = RecordLength(block, block.Length) == block.Length ? 8 : 32;
    const int entrySize = 8;
    var room = BinaryPrimitives.ReadUInt16LittleEndian(block[table..]);
    var count = BinaryPrimitives.ReadUInt16LittleEndian(block[(table + 2)..]);
    var tail = table + room * entrySize;
    if (count > room || tail + entrySize > block.Length) return false;

    // The sum covers the entries in use and the tail, with its own place read as zeros.
    var crc = Crc32c(inodeSeed, block[..(table + count * entrySize)]);
    crc = Crc32c(Crc32c(crc, block.Slice(tail, 4)), 0u);
    return BinaryPrimitives.ReadUInt32LittleEndian(block[(tail + 4)..]) == crc;
  }
}
