#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;

namespace FileSystem.BcacheFs;

/// <summary>
/// The on-disk vocabulary of a bcachefs volume: where its numbers live, how its
/// checksums are taken, and how its keys are shaped.
/// </summary>
/// <remarks>
/// <para>bcachefs keeps everything — inodes, directory entries, extents — in
/// b-trees, and a b-tree node is a header, a key format, and one or more sorted
/// runs of keys called bsets. A key is a position and a value; the position is a
/// triple of inode, offset and snapshot, and which of the three carries what
/// depends on the tree. This file holds the pieces every part of that shares.</para>
///
/// <para>The two checksums are not the same function. A metadata block's is
/// CRC-32C seeded with ones and inverted at the end — what the format calls
/// <c>crc32c_nonzero</c> — while an extent's is the same polynomial seeded with
/// zero and not inverted. Using one where the other belongs produces a number
/// that looks right and is refused.</para>
/// </remarks>
internal static class BcacheFsFormat {

  // ── Geometry ────────────────────────────────────────────────────────────

  internal const int SectorSize = 512;

  /// <summary>Sectors per bucket this package's writer lays a device out with (64 KiB), and so per b-tree node.</summary>
  internal const int WriterBucketSectors = 128;

  /// <summary>The most sectors one extent with a <c>bch_extent_crc32</c> entry can describe (7-bit size, stored minus one).</summary>
  internal const int MaxCrc32ExtentSectors = 128;

  /// <summary>
  /// Sectors per bucket of the volume being written: the writer's 64 KiB, or within
  /// <see cref="BcacheFsBucketGeometry.Use" /> the bucket size of the volume an edit works on.
  /// </summary>
  internal static int BucketSectors => BcacheFsBucketGeometry.Sectors;

  internal static int BucketBytes => BucketSectors * SectorSize;

  /// <summary>
  /// Sectors per b-tree node: a bucket in this writer's layout; a volume may choose a smaller
  /// node (<c>--btree_node_size</c>), and then a metadata bucket holds several.
  /// </summary>
  internal static int NodeSectors => BcacheFsBucketGeometry.NodeSectors;

  internal static int NodeBytes => NodeSectors * SectorSize;

  /// <summary>Where the primary superblock starts.</summary>
  internal const long PrimarySbSector = 8;

  /// <summary>Where the standalone copy of the layout lives.</summary>
  internal const long LayoutSector = 7;

  /// <summary>Base-2 log of the sectors a superblock slot may occupy.</summary>
  internal const byte SbMaxSizeBits = 11;

  internal const int SbSlotSectors = 1 << SbMaxSizeBits;

  // ── Superblock ──────────────────────────────────────────────────────────

  internal const int SbFixedBytes = 752;      // everything before start[0]
  internal const int SbLayoutOffset = 240;
  internal const int SbLayoutBytes = 16 + 8 + 61 * 8;

  internal static readonly byte[] Magic = [
    0xC6, 0x85, 0x73, 0xF6, 0x66, 0xCE, 0x90, 0xA9,
    0xD9, 0x6A, 0x60, 0xCF, 0x80, 0x3D, 0xF7, 0xEF,
  ];

  /// <summary>
  /// Metadata version 1.3 — <c>rebalance_work</c>.
  /// </summary>
  /// <remarks>
  /// The newest version the bcachefs-tools that Debian and Ubuntu ship (1.3.x)
  /// can open, and the version their <c>bcachefs format</c> writes; newer tools
  /// upgrade it as they open it. It is the version a third party can check a
  /// volume of this package against.
  /// </remarks>
  internal const ushort Version = (1 << 10) | 3;

  /// <summary>The oldest version anything on the volume was written at.</summary>
  internal const ushort VersionMin = Version;

  // Superblock section types.
  internal const uint FieldJournal = 0;
  internal const uint FieldMembersV1 = 1;
  /// <summary>
  /// Metadata version 1.39 (<c>per_dev_fragmentation_lru</c>), the newest bcachefs-tools 1.39.6
  /// writes: space accounting in the accounting tree, backpointers carrying the bucket generation,
  /// a fragmentation LRU per device. The one version past 1.4 an edit here re-publishes.
  /// </summary>
  internal const ushort VersionPerDevFragmentationLru = (1 << 10) | 39;

  internal const int BtreeLoggedOps = 17;
  internal const int BtreeSubvolumeChildren = 19;
  internal const int BtreeAccounting = 20;
  internal const byte KeyAccounting = 34;

  /// <summary>Where the per-device bucket fragmentation LRUs start (one id per member) from 1.39.</summary>
  internal const ulong LruBucketFragmentationStart = 1 << 13;

  /// <summary>A 1.39 <c>bch_alloc_v4</c>: eight words, <c>journal_seq_empty</c> and <c>stripe_sectors</c> after the original six.</summary>
  internal const int AllocV4BytesV139 = 64;

  internal const uint FieldReplicasV0 = 3;
  internal const uint FieldReplicasV1 = 7;
  internal const uint FieldClean = 6;
  internal const uint FieldJournalV2 = 9;
  internal const uint FieldMembersV2 = 11;
  internal const uint FieldErrors = 12;

  /// <summary>Bytes one member entry occupies in a members_v2 section, at version 1.3.</summary>
  internal const int MemberBytes = 120;

  /// <summary>Bytes one member entry occupies in the older members_v1 section.</summary>
  internal const int MemberV1Bytes = 56;

  // Feature bits.
  internal const ulong FeatureNewSiphash = 1UL << 7;
  internal const ulong FeatureNewExtentOverwrite = 1UL << 9;
  internal const ulong FeatureBtreePtrV2 = 1UL << 11;
  internal const ulong FeatureNewVarint = 1UL << 15;
  internal const ulong FeatureJournalNoFlush = 1UL << 16;
  internal const ulong FeatureAllocV2 = 1UL << 17;
  internal const ulong FeatureExtentsAcrossBtreeNodes = 1UL << 18;

  /// <summary>
  /// The incompatible features a cleanly shut down volume carries.
  /// </summary>
  /// <remarks>
  /// <c>extents_above_btree_updates</c> and <c>btree_updates_journalled</c> are
  /// set while a volume is mounted and cleared again when it is marked clean, so a
  /// volume written whole and never mounted claims neither.
  /// </remarks>
  internal const ulong Features = FeatureNewSiphash | FeatureNewExtentOverwrite | FeatureBtreePtrV2
    | FeatureNewVarint | FeatureJournalNoFlush | FeatureAllocV2 | FeatureExtentsAcrossBtreeNodes;

  /// <summary>Compat bits a clean volume carrying its allocation information claims.</summary>
  internal const ulong CompatAllocInfo = 1UL << 0;
  internal const ulong CompatAllocMetadata = 1UL << 1;
  internal const ulong CompatExtentsAboveBtreeUpdatesDone = 1UL << 2;
  internal const ulong CompatBformatOverflowDone = 1UL << 3;

  internal const ulong CompatFeatures = CompatAllocInfo | CompatAllocMetadata
    | CompatExtentsAboveBtreeUpdatesDone | CompatBformatOverflowDone;

  // Option values as the superblock stores them.
  internal const int StrHashSiphashOption = 2;
  internal const int ChecksumOptionCrc32C = 1;

  /// <summary>Largest extent the volume writes, as a power of two sectors: 64 KiB.</summary>
  internal const int EncodedExtentMaxBits = 7;

  /// <summary>How many nanoseconds one stored time unit is, with a time base of zero.</summary>
  internal const uint TimePrecisionNanoseconds = 100;

  /// <summary>The journal sequence a volume written whole records as its last.</summary>
  internal const ulong CleanJournalSeq = 1;

  /// <summary>What a journal entry's magic is the superblock's magic folded with.</summary>
  internal const ulong JsetMagic = 0x245235c1a3625032UL;

  // Journal entry types, as the clean section frames its contents.
  internal const byte JsetBtreeRoot = 1;
  internal const byte JsetUsage = 5;
  internal const byte JsetDataUsage = 6;
  internal const byte JsetClock = 7;
  internal const byte JsetDevUsage = 8;

  // What a usage entry counts, in the slot a journal entry keeps its btree id in.
  internal const byte FsUsageReserved = 0;
  internal const byte FsUsageInodes = 1;
  internal const byte FsUsageKeyVersion = 2;

  // ── B-tree ids ──────────────────────────────────────────────────────────

  internal const int BtreeExtents = 0;
  internal const int BtreeInodes = 1;
  internal const int BtreeDirents = 2;
  internal const int BtreeXattrs = 3;
  internal const int BtreeAlloc = 4;
  internal const int BtreeReflink = 7;
  internal const int BtreeSubvolumes = 8;
  internal const int BtreeSnapshots = 9;
  internal const int BtreeLru = 10;
  internal const int BtreeFreespace = 11;
  internal const int BtreeBackpointers = 13;
  internal const int BtreeNeedDiscard = 12;
  internal const int BtreeBucketGens = 14;
  internal const int BtreeSnapshotTrees = 15;

  // ── Key types ───────────────────────────────────────────────────────────

  internal const byte KeyDeleted = 0;
  internal const byte KeyWhiteout = 1;
  internal const byte KeyExtent = 6;
  internal const byte KeyReservation = 7;
  internal const byte KeyInlineData = 17;
  /// <summary><c>KEY_TYPE_reflink_p</c>: a stretch of a file whose bytes are an indirect extent's; the value starts with <c>idx</c> (u64), then the front and back pads (u32 each).</summary>
  internal const byte KeyReflinkP = 15;
  /// <summary><c>KEY_TYPE_reflink_v</c>: an indirect extent in the reflink tree, a refcount (u64) and then an extent's entries.</summary>
  internal const byte KeyReflinkV = 16;
  /// <summary><c>KEY_TYPE_indirect_inline_data</c>: a refcount (u64) and then the bytes themselves.</summary>
  internal const byte KeyIndirectInlineData = 19;
  internal const byte KeyDirent = 10;
  internal const byte KeyXattr = 11;
  internal const byte KeyBtreePtrV2 = 18;
  internal const byte KeySubvolume = 21;
  internal const byte KeySnapshot = 22;
  internal const byte KeySet = 25;
  internal const byte KeyAllocV4 = 27;
  internal const byte KeyInodeV3 = 29;
  internal const byte KeyBucketGens = 30;
  internal const byte KeyBackpointer = 28;
  internal const byte KeySnapshotTree = 31;

  /// <summary>What a bucket holds, as the alloc key records it.</summary>
  internal const byte DataFree = 0;
  internal const byte DataSb = 1;
  internal const byte DataJournal = 2;
  internal const byte DataBtree = 3;
  internal const byte DataUser = 4;

  /// <summary>How many data types a dev_usage entry lists, free through need_discard.</summary>
  internal const int DataTypeCount = 10;

  /// <summary>
  /// How far a backpointer's position is shifted above the sector it names.
  /// </summary>
  /// <remarks>
  /// The room below the sector is for an offset into a compressed extent; at
  /// version 1.3 it is a fixed ten bits, <c>MAX_EXTENT_COMPRESS_RATIO_SHIFT</c>.
  /// </remarks>
  internal const int BackpointerShift = 10;

  /// <summary>An alloc_v4 value with its fragmentation index: seven words.</summary>
  internal const int AllocV4U64s = 7;
  internal const int AllocV4Bytes = AllocV4U64s * 8;

  /// <summary>The LRU id the fragmentation index sorts under, and where in a position the id starts.</summary>
  internal const ulong LruFragmentationId = 0xFFFF;
  internal const int LruTimeBits = 48;

  /// <summary>How many buckets one bucket_gens key covers.</summary>
  internal const int BucketGensNr = 256;

  /// <summary>A bkey header is five 64-bit words before the value starts.</summary>
  internal const int BkeyU64s = 5;
  internal const int BkeyBytes = BkeyU64s * 8;

  /// <summary>Keys written with this format carry their fields unpacked.</summary>
  internal const byte KeyFormatCurrent = 1;

  internal const uint SnapshotIdMax = uint.MaxValue;

  /// <summary>The first inode number a file may take; below it is reserved.</summary>
  internal const ulong FirstUserInode = 4096;

  /// <summary>
  /// Where a volume's own structures end and its files may begin: the two front
  /// superblock slots, the journal, and one bucket for each b-tree.
  /// </summary>
  internal static long MetadataEndBytes => (33L + 16 + 64) * BucketBytes;

  /// <summary>The root directory's inode number.</summary>
  internal const ulong RootInode = 4096;

  /// <summary>The only subvolume a volume written here has.</summary>
  internal const uint RootSubvolume = 1;

  // Directory entry types, as in POSIX d_type.
  internal const byte DtDir = 4;
  internal const byte DtReg = 8;
  internal const byte DtLnk = 10;

  // ── Checksums ───────────────────────────────────────────────────────────

  private static readonly uint[] Crc32CTable = BuildCrc32CTable();

  private static uint[] BuildCrc32CTable() {
    var table = new uint[256];
    for (var i = 0u; i < 256; ++i) {
      var c = i;
      for (var bit = 0; bit < 8; ++bit)
        c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : c >> 1;
      table[i] = c;
    }

    return table;
  }

  /// <summary>CRC-32C over <paramref name="data" />, continuing from <paramref name="crc" />.</summary>
  internal static uint Crc32C(uint crc, ReadOnlySpan<byte> data) {
    foreach (var b in data)
      crc = (crc >> 8) ^ Crc32CTable[(crc ^ b) & 0xFF];
    return crc;
  }

  /// <summary>
  /// The checksum a metadata block carries: CRC-32C seeded with ones and inverted.
  /// </summary>
  internal static ulong MetadataChecksum(ReadOnlySpan<byte> data)
    => Crc32C(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

  /// <summary>The checksum an extent carries: the same polynomial, seeded with zero.</summary>
  internal static uint DataChecksum(ReadOnlySpan<byte> data) => Crc32C(0, data);

  /// <summary>Checksum type 1: CRC-32C with the seed and the final inversion.</summary>
  internal const int CsumTypeCrc32CNonzero = 1;

  /// <summary>Checksum type 5: CRC-32C with neither.</summary>
  internal const int CsumTypeCrc32C = 5;

  // ── SipHash-2-4 ─────────────────────────────────────────────────────────

  /// <summary>
  /// The hash a directory entry's position is taken from.
  /// </summary>
  /// <remarks>
  /// The key is the directory inode's own hash seed in the first half and zero in
  /// the second, and the result is shifted right by one — the top bit of a
  /// directory entry's offset is not the hash's to use.
  /// </remarks>
  internal static ulong SipHash24(ulong k0, ulong k1, ReadOnlySpan<byte> data) {
    var v0 = 0x736f6d6570736575UL ^ k0;
    var v1 = 0x646f72616e646f6dUL ^ k1;
    var v2 = 0x6c7967656e657261UL ^ k0;
    var v3 = 0x7465646279746573UL ^ k1;

    void Round() {
      v0 += v1; v1 = System.Numerics.BitOperations.RotateLeft(v1, 13); v1 ^= v0;
      v0 = System.Numerics.BitOperations.RotateLeft(v0, 32);
      v2 += v3; v3 = System.Numerics.BitOperations.RotateLeft(v3, 16); v3 ^= v2;
      v0 += v3; v3 = System.Numerics.BitOperations.RotateLeft(v3, 21); v3 ^= v0;
      v2 += v1; v1 = System.Numerics.BitOperations.RotateLeft(v1, 17); v1 ^= v2;
      v2 = System.Numerics.BitOperations.RotateLeft(v2, 32);
    }

    var length = data.Length;
    var whole = length & ~7;
    for (var i = 0; i < whole; i += 8) {
      var m = BinaryPrimitives.ReadUInt64LittleEndian(data[i..]);
      v3 ^= m;
      Round(); Round();
      v0 ^= m;
    }

    var tail = ((ulong)length & 0xFF) << 56;
    for (var i = 0; i < length - whole; ++i)
      tail |= (ulong)data[whole + i] << (8 * i);

    v3 ^= tail;
    Round(); Round();
    v0 ^= tail;

    v2 ^= 0xFF;
    Round(); Round(); Round(); Round();
    return v0 ^ v1 ^ v2 ^ v3;
  }

  /// <summary>Where a directory entry sits inside its directory.</summary>
  internal static ulong DirentHash(ulong hashSeed, string name) {
    var bytes = Encoding.UTF8.GetBytes(name);
    var hash = SipHash24(hashSeed, 0, bytes) >> 1;
    // Offsets zero and one are the directory's own two dots.
    return Math.Max(hash, 2);
  }

  // ── Varints ─────────────────────────────────────────────────────────────

  /// <summary>
  /// Writes one inode field, in the encoding the inode's field list uses.
  /// </summary>
  /// <remarks>
  /// The length is in the low bits of the first byte: <c>n - 1</c> set bits then a
  /// clear one, with the value shifted up above them. Nine bytes is the escape,
  /// where the first byte is all ones and the value follows whole.
  /// </remarks>
  internal static int WriteVarint(Span<byte> destination, ulong value) {
    var bits = 64 - System.Numerics.BitOperations.LeadingZeroCount(value | 1);
    var bytes = (bits + 6) / 7;

    if (bytes < 9) {
      var shifted = value << bytes;
      if (bytes > 1) shifted |= ~(~0UL << (bytes - 1));
      Span<byte> word = stackalloc byte[8];
      BinaryPrimitives.WriteUInt64LittleEndian(word, shifted);
      word[..bytes].CopyTo(destination);
      return bytes;
    }

    destination[0] = 0xFF;
    BinaryPrimitives.WriteUInt64LittleEndian(destination[1..], value);
    return 9;
  }

  /// <summary>Reads one inode field back, returning how many bytes it took.</summary>
  internal static int ReadVarint(ReadOnlySpan<byte> source, out ulong value) {
    if (source.IsEmpty) { value = 0; return 0; }

    var first = source[0];
    if (first == 0xFF) {
      value = source.Length >= 9 ? BinaryPrimitives.ReadUInt64LittleEndian(source[1..]) : 0;
      return 9;
    }

    var bytes = System.Numerics.BitOperations.TrailingZeroCount((uint)~first) + 1;
    if (bytes > source.Length) { value = 0; return source.Length; }

    Span<byte> word = stackalloc byte[8];
    source[..bytes].CopyTo(word);
    value = BinaryPrimitives.ReadUInt64LittleEndian(word) >> bytes;
    return bytes;
  }

  // ── Keys ────────────────────────────────────────────────────────────────

  /// <summary>A position in a b-tree: which inode, where in it, and in which snapshot.</summary>
  internal readonly record struct Bpos(ulong Inode, ulong Offset, uint Snapshot) {
    internal static readonly Bpos Min = new(0, 0, 0);
    internal static readonly Bpos Max = new(ulong.MaxValue, ulong.MaxValue, uint.MaxValue);
  }

  /// <summary>Writes a position where a structure embeds one: snapshot first, then offset, then inode.</summary>
  internal static void WriteBpos(Span<byte> destination, Bpos position) {
    BinaryPrimitives.WriteUInt32LittleEndian(destination, position.Snapshot);
    BinaryPrimitives.WriteUInt64LittleEndian(destination[4..], position.Offset);
    BinaryPrimitives.WriteUInt64LittleEndian(destination[12..], position.Inode);
  }

  /// <summary>The position immediately after this one.</summary>
  /// <remarks>
  /// It is what separates one b-tree node from the next: a node's range ends at a
  /// key it holds, and its neighbour's begins at the position after it, so that no
  /// position falls in both or in neither.
  /// </remarks>
  internal static Bpos Successor(Bpos position) {
    if (position.Snapshot != uint.MaxValue)
      return position with { Snapshot = position.Snapshot + 1 };
    if (position.Offset != ulong.MaxValue)
      return new Bpos(position.Inode, position.Offset + 1, 0);
    return new Bpos(position.Inode + 1, 0, 0);
  }

  internal static Bpos ReadBpos(ReadOnlySpan<byte> source) => new(
    BinaryPrimitives.ReadUInt64LittleEndian(source[12..]),
    BinaryPrimitives.ReadUInt64LittleEndian(source[4..]),
    BinaryPrimitives.ReadUInt32LittleEndian(source));

  /// <summary>One key and its value, ready to be laid into a b-tree node.</summary>
  /// <param name="Type">Which of the key types the value is.</param>
  /// <param name="Position">Where the key sorts.</param>
  /// <param name="Size">For an extent, how many sectors it covers; otherwise zero.</param>
  /// <param name="Value">The value's bytes, which are padded out to a whole number of words.</param>
  internal readonly record struct Key(byte Type, Bpos Position, uint Size, byte[] Value) {

    /// <summary>
    /// The key's version: zero, except for an encrypted extent, whose nonce it is part of and
    /// which therefore gets a fresh one from the volume's key-version counter.
    /// </summary>
    internal BcacheFsKeyVersion Version { get; init; }

    /// <summary>How many 64-bit words the key and its value occupy together.</summary>
    internal int U64s => BkeyU64s + (this.Value.Length + 7) / 8;

    internal int Bytes => this.U64s * 8;
  }

  /// <summary>Lays one key into <paramref name="destination" /> and returns its length.</summary>
  internal static int WriteKey(Span<byte> destination, Key key) {
    var bytes = key.Bytes;
    destination[..bytes].Clear();
    destination[0] = (byte)key.U64s;
    destination[1] = KeyFormatCurrent;
    destination[2] = key.Type;
    // bversion: zero but for an encrypted extent.
    BinaryPrimitives.WriteUInt64LittleEndian(destination[4..], key.Version.Lo);
    BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], key.Version.Hi);
    BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], key.Size);
    WriteBpos(destination[20..], key.Position);
    key.Value.CopyTo(destination[BkeyBytes..]);
    return bytes;
  }

  /// <summary>Orders keys the way a b-tree node must have them.</summary>
  internal static int Compare(Bpos a, Bpos b) {
    if (a.Inode != b.Inode) return a.Inode < b.Inode ? -1 : 1;
    if (a.Offset != b.Offset) return a.Offset < b.Offset ? -1 : 1;
    return a.Snapshot == b.Snapshot ? 0 : a.Snapshot < b.Snapshot ? -1 : 1;
  }

  // ── Extent pointers ─────────────────────────────────────────────────────

  /// <summary>
  /// The word that says where an extent's bytes are.
  /// </summary>
  /// <remarks>
  /// The low bit marks the word as a pointer rather than a checksum, and the
  /// position is a sector on the device, not a byte.
  /// </remarks>
  internal static ulong ExtentPointer(long sector, byte device = 0, byte generation = 0)
    => 1UL | ((ulong)sector << 4) | ((ulong)device << 48) | ((ulong)generation << 56);

  /// <summary>The sector an extent pointer names.</summary>
  internal static long PointerSector(ulong pointer) => (long)((pointer >> 4) & ((1UL << 44) - 1));

  /// <summary>Whether a word in an extent's value is a pointer.</summary>
  internal static bool IsPointer(ulong entry) => (entry & 1) != 0;

  /// <summary>
  /// The word pair that describes an extent's checksum and its size.
  /// </summary>
  /// <remarks>
  /// The sizes are stored one less than they are, so a one-sector extent records
  /// zero; the entry type is two, which is the second bit rather than the second
  /// value. Each size field is seven bits wide, so one such extent covers at most
  /// <see cref="MaxCrc32ExtentSectors" />.
  /// </remarks>
  internal static ulong ExtentCrc32(int sectors, uint checksum) {
    if (sectors is < 1 or > MaxCrc32ExtentSectors)
      throw new ArgumentOutOfRangeException(nameof(sectors), sectors, "a crc32 extent entry holds 1 to 128 sectors.");
    var word = 2UL;                                   // entry type: crc32
    word |= (ulong)(sectors - 1) << 2;                // compressed size
    word |= (ulong)(sectors - 1) << 9;                // uncompressed size
    word |= (ulong)CsumTypeCrc32C << 24;
    return word | ((ulong)checksum << 32);
  }
}
