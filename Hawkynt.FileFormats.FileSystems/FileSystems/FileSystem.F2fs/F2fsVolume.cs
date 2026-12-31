using System.Buffers.Binary;
using Compression.Core.DiskImage;

namespace FileSystem.F2fs;

/// <summary>What the node address table says about a node: whose it is and where it lies.</summary>
internal readonly record struct F2fsNatEntry(uint Ino, uint Block);

/// <summary>
/// A block an inode leads to. <see cref="Index"/> counts the blocks of the file, or is -1 for a node
/// block; <see cref="Field"/> is where in the image its address stands (0 for a node block).
/// </summary>
internal readonly record struct F2fsBlock(long Index, uint Address, long Field) {
  public bool IsNode => this.Index < 0;
}

/// <summary>
/// The state of an F2FS volume as its newest whole checkpoint gives it: where each node lies and
/// which blocks are in use.
/// </summary>
/// <remarks>
/// <para>The node address table (NAT) and the segment information table (SIT) are kept twice. A bitmap
/// in the checkpoint says which copy of each block counts, and the latest changes stand only in two
/// journals in the summary blocks of the checkpoint. Reading the first copy alone shows a volume as
/// it was made, not as it is.</para>
/// <para>Layout: <c>https://docs.kernel.org/filesystems/f2fs.html</c>; field offsets and flag values are
/// those of <c>include/linux/f2fs_fs.h</c>.</para>
/// </remarks>
internal sealed class F2fsVolume {
  public const int BlockSize = 4096;
  private const int BlocksPerSegment = 512;
  private const int NatEntrySize = 9;
  private const int NatEntriesPerBlock = BlockSize / NatEntrySize;
  private const int SitEntrySize = 74;
  private const int SitEntriesPerBlock = BlockSize / SitEntrySize;
  private const int ValidMapSize = BlocksPerSegment / 8;
  private const int SummarySize = 7;
  private const int SummariesSize = SummarySize * BlocksPerSegment;
  private const int JournalSize = 507;
  private const int SummaryFooterSize = 5;
  private const int FooterOffset = BlockSize - 24;
  private const int BitmapsOffset = 192;

  private const uint FlagUnmounted = 0x1, FlagOrphans = 0x2, FlagCompactSummaries = 0x4, FlagError = 0x8,
    FlagNeedsCheck = 0x10, FlagFastBoot = 0x20, FlagCrcInVersion = 0x40, FlagLargeNatBitmap = 0x400;

  public const uint FeatureInodeChecksum = 0x20, FeatureFlexibleInlineAttributes = 0x40;
  private const uint FeatureSuperblockChecksum = 0x800;

  private readonly ImageAccessor _image;
  private readonly byte[] _super;
  private readonly byte[] _checkpoint;
  private readonly long _pack;
  private readonly byte[] _natBitmap;
  private readonly byte[] _sitBitmap;
  private readonly Dictionary<uint, F2fsNatEntry> _natJournal = [];
  private readonly Dictionary<int, byte[]> _sitJournal = [];
  private readonly Dictionary<int, byte[]> _sitCache = [];
  private (int Segment, byte[]? Summaries) _summaryCache = (-1, []);

  public F2fsVolume(ImageAccessor image) {
    this._image = image;
    if (image.Length < F2fsWriter.SuperOffset + 200) throw new InvalidDataException("F2FS: image too small.");
    this._super = ReadSuperblock(image);

    this.Features = this.Super(2180);
    this.CheckpointBlock = this.Super(76);
    this.SitBlock = this.Super(80);
    this.NatBlock = this.Super(84);
    this.SummaryBlock = this.Super(88);
    this.MainBlock = this.Super(92);
    this.MainSegments = (int)this.Super(68);
    this.MainEnd = this.MainBlock + (long)this.MainSegments * BlocksPerSegment;
    // Eight devices of a path (64 bytes) and a number of segments.
    this.HasSeveralDevices = this.Super(2201 + 68 + 64) != 0;

    (this._pack, this._checkpoint, var torn) = this.ChooseCheckpoint();
    if (torn) this.Unsupported = "its newest checkpoint is not complete, so the state before it was read";
    (this._natBitmap, this._sitBitmap) = this.ReadBitmaps();
    this.ReadJournals();
    if (this.HasSyncedNodes()) this.Unsupported ??= "files synced after its last checkpoint are not replayed";

    var end = this.HasSeveralDevices
      ? this.Super(72) + (long)this.Super(2201 + 64) * BlocksPerSegment
      : (long)BinaryPrimitives.ReadUInt64LittleEndian(this._super.AsSpan(36));
    if (end > image.Length / BlockSize)
      this.Damage = $"the image ends after {image.Length:N0} bytes, the volume has {end:N0} blocks of {BlockSize}";
  }

  public uint Features { get; }
  public uint CheckpointBlock { get; }
  public uint SitBlock { get; }
  public uint NatBlock { get; }
  public uint SummaryBlock { get; }
  public uint MainBlock { get; }
  public int MainSegments { get; }
  public long MainEnd { get; }
  public bool HasSeveralDevices { get; }

  /// <summary>What is wrong with the volume as a whole, or null. More may be found while files are read.</summary>
  public string? Damage { get; private set; }

  /// <summary>What of the volume is left out, or null.</summary>
  public string? Unsupported { get; }

  /// <summary>Inodes in use, the root folder and the quota files among them.</summary>
  public uint InodeCount => this.Checkpoint(148);

  /// <summary>Deleted files that were still open have no name but count as in use.</summary>
  public bool HasOrphans => (this.Flags & FlagOrphans) != 0;

  /// <summary>The inodes of the quota files, which no folder names.</summary>
  public IEnumerable<uint> QuotaInodes => Enumerable.Range(0, 3).Select(i => this.Super(2745 + i * 4)).Where(i => i != 0);

  /// <summary>Why a check is due before anything is changed, or null.</summary>
  public string? CheckDue => (this.Flags & (FlagError | FlagNeedsCheck)) != 0 ? "the volume is marked for a check" : null;

  private uint Flags => this.Checkpoint(132);
  private uint Super(int at) => BinaryPrimitives.ReadUInt32LittleEndian(this._super.AsSpan(at));
  private uint Checkpoint(int at) => BinaryPrimitives.ReadUInt32LittleEndian(this._checkpoint.AsSpan(at));

  /// <summary>The volume's own number, which seeds the checksums of its inodes.</summary>
  public ReadOnlySpan<byte> Uuid => this._super.AsSpan(108, 16);

  #region superblock and checkpoint

  /// <summary>The first of the two copies that is whole.</summary>
  private static byte[] ReadSuperblock(ImageAccessor image) {
    Exception? first = null;
    for (var copy = 0; copy < 2; ++copy) {
      var bytes = new byte[3072];
      image.Read(copy * BlockSize + F2fsWriter.SuperOffset, bytes);
      try {
        CheckSuperblock(bytes);
        return bytes;
      } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
        first ??= e;
      }
    }
    throw first!;
  }

  private static void CheckSuperblock(byte[] super) {
    uint At(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(offset));
    if (At(0) != F2fsWriter.F2fsMagic) throw new InvalidDataException("F2FS: invalid superblock magic.");
    if ((At(2180) & FeatureSuperblockChecksum) != 0 && At(3068) != F2fsWriter.F2fsCrc32(F2fsWriter.F2fsMagic, super.AsSpan(0, 3068)))
      throw new InvalidDataException("F2FS: the checksum of the superblock is wrong.");
    if (At(16) is 13 or 14 or 15 or 16) throw new NotSupportedException($"F2FS: volumes with blocks of {1 << (int)At(16)} bytes are not supported.");
    if (At(16) != 12 || At(20) != 9) throw new InvalidDataException("F2FS: the superblock gives impossible sizes.");

    // The areas follow each other without a gap.
    long next = At(76);
    foreach (var (start, segments) in new[] { (80, 52), (84, 56), (88, 60), (92, 64) }) {
      next += (long)At(segments) * BlocksPerSegment;
      if (At(start) != next) throw new InvalidDataException("F2FS: the areas the superblock gives do not follow each other.");
    }
    if (At(52) != 2 || At(56) is 0 || At(60) is 0 || At(56) % 2 != 0 || At(60) % 2 != 0
        || At(68) is 0 or > int.MaxValue / BlocksPerSegment
        || next + (long)At(68) * BlocksPerSegment > At(72) + (long)At(48) * BlocksPerSegment
        || (long)At(56) / 2 * BlocksPerSegment * SitEntriesPerBlock < At(68))
      throw new InvalidDataException("F2FS: the superblock gives impossible sizes.");
  }

  /// <summary>
  /// The newer of the two checkpoint packs that is whole. A pack begins and ends with the same
  /// checkpoint; one that was not finished differs there.
  /// </summary>
  private (long Pack, byte[] Checkpoint, bool Torn) ChooseCheckpoint() {
    (long Pack, byte[] Checkpoint)? best = null;
    var torn = false;
    for (var i = 0; i < 2; ++i) {
      var pack = this.CheckpointBlock + (long)i * BlocksPerSegment;
      if (this.ReadPack(pack) is not { } checkpoint) {
        torn = true;
        continue;
      }
      if (best is null || (long)(Version(checkpoint) - Version(best.Value.Checkpoint)) > 0) best = (pack, checkpoint);
    }
    return best is { } b ? (b.Pack, b.Checkpoint, torn) : throw new InvalidDataException("F2FS: neither checkpoint is whole.");
  }

  private static ulong Version(byte[] checkpoint) => BinaryPrimitives.ReadUInt64LittleEndian(checkpoint);

  private byte[]? ReadPack(long pack) {
    var first = this.ReadBlock(pack);
    if (first is null || !HasChecksum(first)) return null;
    var blocks = BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(136));
    if (blocks is < 2 or > BlocksPerSegment) return null;
    var last = this.ReadBlock(pack + blocks - 1);
    return last is not null && HasChecksum(last) && Version(first) == Version(last) ? first : null;
  }

  private static bool HasChecksum(byte[] checkpoint) {
    var at = BinaryPrimitives.ReadInt32LittleEndian(checkpoint.AsSpan(164));
    if (at is < BitmapsOffset or > BlockSize - 4) return false;
    var sum = F2fsWriter.F2fsCrc32(F2fsWriter.F2fsMagic, checkpoint.AsSpan(0, at));
    if (at < BlockSize - 4) sum = F2fsWriter.F2fsCrc32(sum, checkpoint.AsSpan(at + 4));
    return sum == BinaryPrimitives.ReadUInt32LittleEndian(checkpoint.AsSpan(at));
  }

  private (byte[] Nat, byte[] Sit) ReadBitmaps() {
    var sitSize = this.Checkpoint(156);
    var natSize = this.Checkpoint(160);
    // One bit for every block of one copy.
    if (sitSize < this.Super(56) / 2 * (BlocksPerSegment / 8) || natSize < this.Super(60) / 2 * (BlocksPerSegment / 8))
      throw new InvalidDataException("F2FS: the checkpoint is too short for its tables.");

    var payload = this.Super(1664);
    if ((this.Flags & FlagLargeNatBitmap) != 0) return (Take(BitmapsOffset + 4, natSize), Take(BitmapsOffset + 4L + natSize, sitSize));
    return payload > 0
      ? (Take(BitmapsOffset, natSize), Take(BlockSize, sitSize))
      : (Take(BitmapsOffset + (long)sitSize, natSize), Take(BitmapsOffset, sitSize));

    byte[] Take(long at, uint size) {
      if (at + size > (1L + payload) * BlockSize) throw new InvalidDataException("F2FS: the tables of the checkpoint do not fit into it.");
      return this.ReadWhole(this._pack * BlockSize + at, (int)size, "checkpoint");
    }
  }

  private static bool IsSet(byte[] bitmap, long bit) => (bitmap[bit / 8] & 0x80 >> (int)(bit % 8)) != 0;

  #endregion

  #region journals and summaries

  private bool IsCompact => (this.Flags & FlagCompactSummaries) != 0;
  private uint PackBlocks => this.Checkpoint(136);
  private uint SummariesStart => this.Checkpoint(140);

  /// <summary>Where the summary block of an open data segment (0 to 2) lies when they are not compact.</summary>
  private long DataSummaryBlock(int type)
    => this._pack + this.PackBlocks - (this.HasNodeSummaries ? 7 : 4) + type;

  private bool HasNodeSummaries => (this.Flags & (FlagUnmounted | FlagFastBoot)) != 0;

  private byte[] ReadSummaryBlock(long block)
    => block > this._pack && block < this._pack + this.PackBlocks && this.ReadBlock(block) is { } bytes
      ? bytes : throw new InvalidDataException("F2FS: the checkpoint gives an impossible place for its summaries.");

  private void ReadJournals() {
    ReadOnlySpan<byte> nat, sit;
    if (this.IsCompact) {
      var block = this.ReadSummaryBlock(this._pack + this.SummariesStart);
      nat = block.AsSpan(0, JournalSize);
      sit = block.AsSpan(JournalSize, JournalSize);
    } else {
      nat = this.ReadSummaryBlock(this.DataSummaryBlock(0)).AsSpan(SummariesSize, JournalSize);
      sit = this.ReadSummaryBlock(this.DataSummaryBlock(2)).AsSpan(SummariesSize, JournalSize);
    }

    const int natSize = 4 + NatEntrySize, sitSize = 4 + SitEntrySize;
    var nats = BinaryPrimitives.ReadUInt16LittleEndian(nat);
    var sits = BinaryPrimitives.ReadUInt16LittleEndian(sit);
    if (nats > (JournalSize - 2) / natSize || sits > (JournalSize - 2) / sitSize)
      throw new InvalidDataException("F2FS: a journal of the checkpoint claims more entries than fit.");
    for (var i = 0; i < nats; ++i) {
      var entry = nat.Slice(2 + i * natSize, natSize);
      this._natJournal[BinaryPrimitives.ReadUInt32LittleEndian(entry)] = ToNatEntry(entry[4..]);
    }
    for (var i = 0; i < sits; ++i) {
      var entry = sit.Slice(2 + i * sitSize, sitSize);
      var segment = BinaryPrimitives.ReadUInt32LittleEndian(entry);
      if (segment >= this.MainSegments) throw new InvalidDataException("F2FS: a journal of the checkpoint names an impossible segment.");
      this._sitJournal[(int)segment] = entry.Slice(4, SitEntrySize).ToArray();
    }
  }

  private static F2fsNatEntry ToNatEntry(ReadOnlySpan<byte> entry)
    => new(BinaryPrimitives.ReadUInt32LittleEndian(entry[1..]), BinaryPrimitives.ReadUInt32LittleEndian(entry[5..]));

  /// <summary>
  /// The node a block belongs to and, for data, its place among the addresses there; null when that
  /// is not written down.
  /// </summary>
  private (uint Nid, int Slot)? OwnerOf(uint block) {
    var segment = (int)((block - this.MainBlock) / BlocksPerSegment);
    if (this._summaryCache.Segment != segment) this._summaryCache = (segment, this.ReadSummaries(segment));
    if (this._summaryCache.Summaries is not { } summaries) return null;
    var entry = summaries.AsSpan((int)((block - this.MainBlock) % BlocksPerSegment) * SummarySize, SummarySize);
    return (BinaryPrimitives.ReadUInt32LittleEndian(entry), BinaryPrimitives.ReadUInt16LittleEndian(entry[5..]));
  }

  /// <summary>
  /// The summaries of a segment; those of the open segments stand in the checkpoint, except that a
  /// volume in use keeps none for its open node segments.
  /// </summary>
  private byte[]? ReadSummaries(int segment) {
    for (var type = 0; type < 3; ++type) {
      if (this.Checkpoint(84 + type * 4) != segment) continue;
      return this.IsCompact ? this.ReadCompactSummaries(type) : this.ReadSummaryBlock(this.DataSummaryBlock(type));
    }
    for (var type = 0; type < 3; ++type)
      if (this.Checkpoint(36 + type * 4) == segment)
        return this.HasNodeSummaries ? this.ReadSummaryBlock(this._pack + this.PackBlocks - 4 + type) : null;
    return this.ReadBlock(this.SummaryBlock + (long)segment) ?? throw new InvalidDataException("F2FS: the image ends before its segment summaries.");
  }

  private byte[] ReadCompactSummaries(int wanted) {
    var result = new byte[SummariesSize];
    var block = this._pack + this.SummariesStart;
    var bytes = this.ReadSummaryBlock(block);
    var at = 2 * JournalSize;
    for (var type = 0; type <= wanted; ++type) {
      // A segment that is filled into its gaps has summaries for all of its blocks.
      var count = this._checkpoint[176 + type] != 0 ? BlocksPerSegment
        : Math.Min(BlocksPerSegment, (int)BinaryPrimitives.ReadUInt16LittleEndian(this._checkpoint.AsSpan(116 + type * 2)));
      for (var i = 0; i < count; ++i) {
        if (at + SummarySize > BlockSize - SummaryFooterSize) {
          bytes = this.ReadSummaryBlock(++block);
          at = 0;
        }
        if (type == wanted) bytes.AsSpan(at, SummarySize).CopyTo(result.AsSpan(i * SummarySize));
        at += SummarySize;
      }
    }
    return result;
  }

  #endregion

  #region synced files

  /// <summary>
  /// Whether files were synced after the checkpoint. Their nodes are chained from the next free place
  /// of the open segment for file nodes and carry the version of the checkpoint they follow.
  /// </summary>
  private bool HasSyncedNodes() {
    if ((this.Flags & FlagUnmounted) != 0) return false;
    var version = Version(this._checkpoint);
    if ((this.Flags & FlagCrcInVersion) != 0)
      version |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(this._checkpoint.AsSpan((int)this.Checkpoint(164))) << 32;

    var block = this.MainBlock + this.Checkpoint(36 + 4) * BlocksPerSegment + BinaryPrimitives.ReadUInt16LittleEndian(this._checkpoint.AsSpan(68 + 2));
    var seen = new HashSet<uint>();
    while (this.IsInMain(block) && seen.Add(block) && this.ReadBlock(block) is { } node) {
      var footer = node.AsSpan(FooterOffset);
      if (BinaryPrimitives.ReadUInt64LittleEndian(footer[12..]) != version) return false;
      if ((footer[8] & 2) != 0) return true;
      block = BinaryPrimitives.ReadUInt32LittleEndian(footer[20..]);
    }
    return false;
  }

  #endregion

  #region blocks and nodes

  public bool IsInMain(uint block) => block >= this.MainBlock && block < this.MainEnd;

  /// <summary>A whole block, or null when the image has none there.</summary>
  public byte[]? ReadBlock(long block)
    => block >= 0 && (block + 1) * BlockSize <= this._image.Length ? this._image.Read(block * BlockSize, BlockSize) : null;

  private byte[] ReadWhole(long at, int count, string where)
    => at + count <= this._image.Length ? this._image.Read(at, count) : throw new InvalidDataException($"F2FS: the image ends inside the {where}.");

  public F2fsNatEntry Locate(uint nid) => this._natJournal.TryGetValue(nid, out var entry) ? entry : this.LocateInTable(nid);

  private F2fsNatEntry LocateInTable(uint nid) {
    var block = nid / NatEntriesPerBlock;
    if (block >= this.Super(60) / 2 * BlocksPerSegment) return default;
    // The two copies take turns, a segment each.
    var at = this.NatBlock + 2L * block - block % BlocksPerSegment + (IsSet(this._natBitmap, block) ? BlocksPerSegment : 0);
    return ToNatEntry(this.ReadWhole(at * BlockSize + nid % NatEntriesPerBlock * NatEntrySize, NatEntrySize, "table of nodes"));
  }

  /// <summary>The table's entry for a segment: its number of blocks in use and type, then a bit for each block.</summary>
  private byte[] SegmentEntry(int segment) {
    if (this._sitJournal.TryGetValue(segment, out var entry) || this._sitCache.TryGetValue(segment, out entry)) return entry;
    entry = this.SegmentEntryInTable(segment);
    var used = 0;
    foreach (var b in entry.AsSpan(2, ValidMapSize)) used += int.PopCount(b);
    if (used != (BinaryPrimitives.ReadUInt16LittleEndian(entry) & 0x3FF))
      throw new InvalidDataException($"F2FS: the table of segments contradicts itself about segment {segment}.");
    return this._sitCache[segment] = entry;
  }

  private byte[] SegmentEntryInTable(int segment) {
    var block = segment / SitEntriesPerBlock;
    var at = this.SitBlock + block + (IsSet(this._sitBitmap, block) ? this.Super(56) / 2L * BlocksPerSegment : 0);
    return this.ReadWhole(at * BlockSize + segment % SitEntriesPerBlock * SitEntrySize, SitEntrySize, "table of segments");
  }

  /// <summary>Whether the table of segments counts a block as in use.</summary>
  public bool IsInUse(uint block) {
    var (segment, bit) = Math.DivRem((int)(block - this.MainBlock), BlocksPerSegment);
    return (this.SegmentEntry(segment)[2 + bit / 8] & 0x80 >> bit % 8) != 0;
  }

  /// <summary>All blocks in use, in order.</summary>
  public IEnumerable<uint> BlocksInUse() {
    for (var segment = 0; segment < this.MainSegments; ++segment) {
      var entry = this.SegmentEntry(segment);
      for (var bit = 0; bit < BlocksPerSegment; ++bit)
        if ((entry[2 + bit / 8] & 0x80 >> bit % 8) != 0)
          yield return this.MainBlock + (uint)segment * BlocksPerSegment + (uint)bit;
    }
  }

  /// <summary>Reads a node and holds it against the tables that led to it.</summary>
  public (uint Block, byte[] Bytes) ReadNode(uint nid, uint owner) {
    var (ino, block) = this.Locate(nid);
    if (block == 0) throw new InvalidDataException($"F2FS: node {nid} is not in the table of nodes.");
    this.CheckAddress(block, $"node {nid}");
    var bytes = this.ReadBlock(block)!;
    var footer = bytes.AsSpan(FooterOffset);
    if (ino != owner || BinaryPrimitives.ReadUInt32LittleEndian(footer) != nid || BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != owner)
      throw new InvalidDataException($"F2FS: block {block} does not hold node {nid} of inode {owner}.");
    if (this.OwnerOf(block) is { } summary && summary.Nid != nid)
      throw new InvalidDataException($"F2FS: block {block} holds node {nid}, but its segment says otherwise.");
    this.CheckInUse(block, $"node {nid}");
    return (block, bytes);
  }

  /// <summary>Notes a block that a file holds although it counts as free: the file is whole, the volume is not.</summary>
  private void CheckInUse(uint block, string what) {
    if (this.Damage is null && !this.IsInUse(block)) this.Damage = $"{what} lies at block {block}, which counts as free";
  }

  /// <summary>Checks that an address leads to a block of the image.</summary>
  private void CheckAddress(uint block, string what) {
    if (!this.IsInMain(block)) throw new InvalidDataException($"F2FS: {what} lies outside the volume, at block {block}.");
    if ((block + 1L) * BlockSize > this._image.Length)
      throw this.HasSeveralDevices && this.Damage is null
        ? new NotSupportedException($"F2FS: {what} lies on another device.")
        : new InvalidDataException($"F2FS: {what} lies past the end of the image.");
  }

  /// <summary>
  /// Checks that the block at an address belongs to the node that names it. Earlier versions of this
  /// library wrote down the inode and the place in the file for every block; those files are whole.
  /// </summary>
  public void CheckData(uint block, uint nid, int slot, uint inode, long index) {
    this.CheckAddress(block, $"a block of node {nid}");
    if (this.OwnerOf(block) is { } owner && owner != (nid, slot) && owner != (inode, (ushort)index))
      throw new InvalidDataException($"F2FS: block {block} is named by node {nid} but belongs to another.");
    this.CheckInUse(block, $"a block of node {nid}");
  }

  #endregion

  /// <summary>
  /// Why the in-place edits cannot work on this volume, or null. They know the layout this library
  /// writes: the first copy of each table, and journals that only repeat it.
  /// </summary>
  public string? EditObstacle {
    get {
      const string foreign = "only volumes this library wrote can be changed in place";
      if ((this.Damage ?? this.Unsupported) is { } reason) return reason;
      if (this.Features != 0 || this.Super(1664) != 0 || this.Super(56) != 2 || this.Super(60) != 2 || this.Super(24) != 1 || this.Super(28) != 1
          || (this.Flags, this.PackBlocks) is not ((FlagUnmounted | FlagCompactSummaries, F2fsModifier.CompactPackBlocks) or (FlagUnmounted, F2fsModifier.NormalPackBlocks))
          || this.SummariesStart != 1
          || this._natBitmap.AsSpan().ContainsAnyExcept((byte)0) || this._sitBitmap.AsSpan().ContainsAnyExcept((byte)0))
        return foreign;
      foreach (var (nid, entry) in this._natJournal)
        if (this.LocateInTable(nid) != entry) return foreign;
      foreach (var (segment, entry) in this._sitJournal)
        if (!this.SegmentEntryInTable(segment).AsSpan(0, 2 + ValidMapSize).SequenceEqual(entry.AsSpan(0, 2 + ValidMapSize))) return foreign;
      return null;
    }
  }
}
