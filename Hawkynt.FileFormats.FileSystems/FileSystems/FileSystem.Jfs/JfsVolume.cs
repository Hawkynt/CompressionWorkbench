using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Compression.Core.DiskImage;

namespace FileSystem.Jfs;

/// <summary>A run of blocks an extent tree names. An unrecorded one is reserved and reads as zeros.</summary>
internal readonly record struct JfsExtent(long Logical, long Address, long Count, bool IsRecorded, long DescriptorOffset);

/// <summary>The extents of a file and the blocks that hold their tree.</summary>
internal sealed record JfsExtentTree(List<JfsExtent> Extents, List<long> Pages);

/// <summary>A name in a folder and the inode it stands for.</summary>
internal readonly record struct JfsName(string Text, uint Inode);

/// <summary>The names of a folder and the blocks that hold them.</summary>
internal sealed record JfsFolder(List<JfsName> Names, List<long> Pages);

/// <summary>A disk inode as it was read, 512 bytes.</summary>
internal sealed class JfsInode(uint number, long position, byte[] bytes) {
  public uint Number { get; } = number;
  public long Position { get; } = position;
  public byte[] Bytes { get; } = bytes;

  public uint Stamp => this.U32(0);
  public uint Fileset => this.U32(4);
  public uint RecordedNumber => this.U32(8);
  public (long Address, long Count) Home => JfsVolume.ReadRun(this.Bytes.AsSpan(16));
  public long Size => BinaryPrimitives.ReadInt64LittleEndian(this.Bytes.AsSpan(24));
  public long BlockCount => BinaryPrimitives.ReadInt64LittleEndian(this.Bytes.AsSpan(32));
  public uint Links => this.U32(40);
  public uint Kind => this.U32(52) & 0xF000;
  public uint Modified => this.U32(72);
  public uint NextIndex => this.U32(120);

  public bool IsDirectory => this.Kind == 0x4000;
  public bool IsFile => this.Kind == 0x8000;
  public bool IsLink => this.Kind == 0xA000;

  /// <summary>A target shorter than 256 bytes stands in the inode itself.</summary>
  public bool IsShortLink => this.IsLink && this.Size < JfsVolume.InlineLinkBytes;

  /// <summary>Whether the 288 bytes at <see cref="JfsVolume.TreeOffset"/> are an extent tree.</summary>
  public bool HasExtents => this.IsFile || this.IsLink && !this.IsShortLink;

  private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(this.Bytes.AsSpan(offset));
}

/// <summary>
/// The structures of a JFS volume as "JFS Layout" (Best and Kleikamp, IBM, 2000) describes them:
/// superblocks, aggregate and fileset inodes, extent trees, folder trees and the block map. Field
/// offsets and flag values are those of volumes <c>mkfs.jfs</c> and Linux write.
/// </summary>
/// <remarks>
/// JFS keeps no checksums. What stands in for them is what it records twice: every inode and tree
/// page names its own place, inodes count their blocks and names, folders are sorted.
/// </remarks>
internal sealed class JfsVolume : IDisposable {
  public const int BlockSize = 4096;
  public const int InodeSize = 512;
  public const int TreeOffset = 224;
  public const int IndexTreeOffset = 128;
  public const int InlineLinkOffset = 256;
  public const int InlineLinkBytes = 256;
  public const int InodesPerExtent = 32;
  public const int BlocksPerInodeExtent = InodesPerExtent * InodeSize / BlockSize;
  public const int ExtentsPerGroup = 128;
  public const int InodesPerGroup = ExtentsPerGroup * InodesPerExtent;
  public const int BlocksPerMapPage = 8192;
  public const uint RootInode = 2;

  private const int FirstSuperblock = 0x8000;
  private const int SecondSuperblock = 0xF000;
  private const int SuperblockSize = 184;
  private const int InodeTableOffset = 0xB000;
  private const uint Magic = 0x3153464A; // "JFS1"
  private const uint FlagInlineLog = 0x00000800;
  private const uint FlagFolderIndex = 0x00200000;
  private const uint FlagOs2 = 0x40000000;
  private const uint AggregateFileset = 1;
  private const uint UserFileset = 16;
  private const int BlockMapInode = 2;
  private const int FilesetInode = 16;
  private const byte NodeRoot = 1, NodeLeaf = 2, NodeInternal = 4;
  private const byte ExtentCompressed = 4, ExtentNotRecorded = 8;
  private const int SlotSize = 32;
  private const int MaxDepth = 12;

  private readonly ImageAccessor _image;
  private readonly uint _flags;
  private readonly List<JfsExtent> _inodeMap;
  private readonly List<JfsExtent> _blockMap;
  private readonly uint _stamp;
  private (long Number, byte[] Bytes) _group = (-1, []);

  public JfsVolume(Stream stream, bool leaveOpen) {
    this._image = new ImageAccessor(stream, leaveOpen);
    try {
      if (this._image.Length < FirstSuperblock + SuperblockSize)
        throw new InvalidDataException("JFS: the image is too small.");

      var first = this._image.Read(FirstSuperblock, SuperblockSize);
      var second = this._image.Read(SecondSuperblock, SuperblockSize);
      var firstProblem = CheckSuperblock(first);
      var secondProblem = CheckSuperblock(second);
      if (firstProblem != null && secondProblem != null)
        throw new InvalidDataException($"JFS: {firstProblem}.");

      var super = firstProblem == null ? first : second;
      if (firstProblem != null) this.Note("the first superblock is damaged");
      else if (secondProblem != null) this.Note("the second superblock is damaged");
      else if (!SameGeometry(first, second)) {
        this.Note("the two superblocks differ");
        if (this.CountsBlocks(second) && !this.CountsBlocks(first)) super = second;
      }

      var bytesPerBlock = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(16));
      if (bytesPerBlock != BlockSize)
        throw new NotSupportedException($"JFS: volumes with blocks of {bytesPerBlock} bytes are not supported.");

      this.Blocks = BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(8)) / (BlockSize / BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(24)));
      this._flags = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(36));
      this.IsClean = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(40)) == 0;

      var end = this.Blocks;
      var (checkStart, checkCount) = ReadRun(super.AsSpan(80));
      end = Math.Max(end, checkStart + checkCount);
      if ((this._flags & FlagInlineLog) != 0) {
        var (logStart, logCount) = ReadRun(super.AsSpan(72));
        end = Math.Max(end, logStart + logCount);
      }
      if (end * BlockSize > this._image.Length)
        this.Note($"the image ends after {this._image.Length:N0} of {end * BlockSize:N0} bytes");

      // The aggregate inode table and its map exist twice, the second copy anywhere.
      var (tableCopy, tableCopyCount) = ReadRun(super.AsSpan(48));
      var (mapCopy, mapCopyCount) = ReadRun(super.AsSpan(56));
      var map = this.AggregateInode(BlockMapInode, tableCopy);
      var fileset = this.AggregateInode(FilesetInode, tableCopy);
      this.AggregateInode(1, tableCopy);
      this.AggregateInode(4, tableCopy);

      var blockMap = this.ReadExtents(map);
      var inodeMap = this.ReadExtents(fileset);
      this._blockMap = blockMap.Extents;
      this._inodeMap = inodeMap.Extents;
      this._stamp = fileset.Stamp;
      this.GroupCount = fileset.Size / BlockSize - 1;
      if (this.GroupCount < 1 || this.GroupCount > this.Blocks)
        throw new InvalidDataException("JFS: the inode map has no pages.");

      this.Reserved = [(0, FirstSuperblock / BlockSize + 1), (SecondSuperblock / BlockSize, 1),
        (InodeTableOffset / BlockSize, BlocksPerInodeExtent), (FirstSuperblock / BlockSize + 1, 2),
        (tableCopy, tableCopyCount), (mapCopy, mapCopyCount),
        .. blockMap.Extents.Concat(inodeMap.Extents).Select(e => (e.Address, e.Count)),
        .. blockMap.Pages.Concat(inodeMap.Pages).Select(p => (p, 1L))];
      if (this.ReadPage(this._blockMap, 0) is var control && BinaryPrimitives.ReadInt64LittleEndian(control) != this.Blocks)
        this.Note("the block map is not as large as the volume");
    } catch {
      this._image.Dispose();
      throw;
    }
  }

  /// <summary>Blocks of the aggregate. The workspace of <c>fsck</c> and the log lie behind them.</summary>
  public long Blocks { get; }

  public long Length => this._image.Length;

  /// <summary>Whether the volume was unmounted; otherwise its log can hold changes that are not in their places yet.</summary>
  public bool IsClean { get; }

  /// <summary>Inode allocation groups of the fileset, 4096 inodes each.</summary>
  public long GroupCount { get; }

  /// <summary>The first thing that was found to be wrong, or null.</summary>
  public string? Damage { get; private set; }

  /// <summary>Where the structures of the volume itself lie.</summary>
  public IReadOnlyList<(long Address, long Count)> Reserved { get; } = [];

  /// <summary><see cref="JfsWriter"/> stamps its inodes with a fixed number where others put the time.</summary>
  public bool HasStampOfThisLibrary => this._stamp == unchecked((uint)JfsWriter.InostampFixed);

  /// <summary>
  /// Whether the maps lie where <see cref="JfsMutator"/> looks for them: one inode group whose
  /// table is contiguous, and no more blocks than two map pages describe.
  /// </summary>
  public bool HasFixedPlaces {
    get {
      if (this.Blocks > 2 * BlocksPerMapPage || this.GroupCount != 1 || this._inodeMap[0].Address != 28 || this._blockMap[0].Address != 16)
        return false;
      return this.InodeExtents(0).All(e => e.Address == 30 + e.Index * BlocksPerInodeExtent);
    }
  }

  public void Note(string damage) => this.Damage ??= damage;

  public void Dispose() => this._image.Dispose();

  /// <summary>A length of 24 bits and an address of 40, packed into eight bytes.</summary>
  public static (long Address, long Count) ReadRun(ReadOnlySpan<byte> run) {
    var low = BinaryPrimitives.ReadUInt32LittleEndian(run);
    return ((long)(low >> 24) << 32 | BinaryPrimitives.ReadUInt32LittleEndian(run[4..]), low & 0xFFFFFF);
  }

  private static string? CheckSuperblock(byte[] super) {
    if (BinaryPrimitives.ReadUInt32LittleEndian(super) != Magic) return "there is no superblock";
    var block = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(16));
    var sector = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(24));
    return BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(4)) is not (1 or 2)
      || !BitOperations.IsPow2(block) || block is < 512 or > 4096
      || !BitOperations.IsPow2(sector) || sector < 512 || sector > block
      || BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(20)) != BitOperations.Log2(block)
      || BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(28)) != BitOperations.Log2(sector)
      || BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(22)) != BitOperations.Log2(block / sector)
      || BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(8)) is <= 0 or > 1L << 52
      ? "the superblock is damaged" : null;
  }

  // State, log serial, times and labels are only kept up to date in the first one.
  private static bool SameGeometry(byte[] first, byte[] second)
    => first.AsSpan(0, 40).SequenceEqual(second.AsSpan(0, 40))
      && first.AsSpan(48, 16).SequenceEqual(second.AsSpan(48, 16))
      && first.AsSpan(72, 16).SequenceEqual(second.AsSpan(72, 16));

  /// <summary>Whether the block map, where it lies on a new volume, describes as many blocks as this superblock.</summary>
  private bool CountsBlocks(byte[] super)
    => this._image.ReadInt64(16L * BlockSize) == BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(8)) / 8;

  private byte[] ReadBlock(long address) {
    if (address <= 0 || address >= this.Blocks) throw Damaged($"block {address} is not in the volume");
    if ((address + 1) * BlockSize > this._image.Length) throw Damaged($"block {address} lies past the end of the image");
    return this._image.Read(address * BlockSize, BlockSize);
  }

  private static InvalidDataException Damaged(string message) => new(message);

  private JfsInode AggregateInode(uint number, long tableCopy) {
    JfsInode? Read(long table) {
      var position = table * BlockSize + number * InodeSize;
      if (table <= 0 || position + InodeSize > this._image.Length) return null;
      var inode = new JfsInode(number, position, this._image.Read(position, InodeSize));
      return inode.RecordedNumber == number && inode.Fileset == AggregateFileset && inode.Home == (table, BlocksPerInodeExtent) ? inode : null;
    }

    var first = Read(InodeTableOffset / BlockSize);
    var second = Read(tableCopy);
    if ((first ?? second) is not { } any)
      throw new InvalidDataException($"JFS: the volume's own inode {number} is damaged.");
    if (first == null || second == null) this.Note($"one of the two copies of the volume's own inode {number} is damaged");
    // Each copy names its own place, and that of the inode map it belongs to; a part of the
    // rest is scratch space of the driver.
    else if (!first.Bytes.AsSpan(0, 16).SequenceEqual(second.Bytes.AsSpan(0, 16)) || !first.Bytes.AsSpan(24, 104).SequenceEqual(second.Bytes.AsSpan(24, 104))
      || number != 1 && !first.Bytes.AsSpan(TreeOffset).SequenceEqual(second.Bytes.AsSpan(TreeOffset))) {
      this.Note($"the two copies of the volume's own inode {number} differ");
      // The one whose tree and block count agree is the sound one.
      if (!this.IsConsistent(first) && this.IsConsistent(second)) return second;
    }
    return any;
  }

  private bool IsConsistent(JfsInode inode) {
    try {
      var tree = this.ReadExtents(inode);
      return tree.Extents.Sum(e => e.Count) + tree.Pages.Count == inode.BlockCount && inode.Size == tree.Extents.Sum(e => e.Count) * BlockSize;
    } catch (InvalidDataException) {
      return false;
    }
  }

  private byte[] ReadPage(List<JfsExtent> map, long page) {
    foreach (var extent in map)
      if (page >= extent.Logical && page < extent.Logical + extent.Count)
        return this.ReadBlock(extent.Address + page - extent.Logical);
    throw Damaged($"page {page} of a map is missing");
  }

  // ── inodes ─────────────────────────────────────────────────────────────

  private byte[] Group(long number) {
    if (this._group.Number == number) return this._group.Bytes;
    if (number < 0 || number >= this.GroupCount) throw Damaged($"there is no inode group {number}");
    var page = this.ReadPage(this._inodeMap, number + 1);
    if (BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(8)) != number) throw Damaged($"inode group {number} is damaged");
    this._group = (number, page);
    return page;
  }

  /// <summary>The pieces of the inode table a group has, 32 inodes each.</summary>
  public List<(int Index, long Address)> InodeExtents(long group) {
    var page = this.Group(group);
    var result = new List<(int, long)>();
    for (var i = 0; i < ExtentsPerGroup; ++i) {
      var (address, count) = ReadRun(page.AsSpan(3072 + i * 8));
      var isMarked = (BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(48 + i / 32 * 4)) & 0x80000000u >> i % 32) != 0;
      if (address == 0 && count == 0 && !isMarked) continue;
      if (count != BlocksPerInodeExtent || !isMarked || address <= 0 || address + count > this.Blocks)
        this.Note($"inode group {group} is damaged");
      else
        result.Add((i, address));
    }
    return result;
  }

  /// <summary>Which of the 32 inodes of a piece are in use, the first one in the highest bit.</summary>
  public uint UsedInodes(long group, int extent)
    => BinaryPrimitives.ReadUInt32LittleEndian(this.Group(group).AsSpan(2560 + extent * 4));

  public int CountedFreeInodes(long group) => BinaryPrimitives.ReadInt32LittleEndian(this.Group(group).AsSpan(64));

  /// <summary>Reads an inode in use.</summary>
  /// <exception cref="InvalidDataException">There is none with this number, or it is damaged.</exception>
  public JfsInode ReadInode(uint number) {
    var page = this.Group(number / InodesPerGroup);
    var extent = (int)(number % InodesPerGroup / InodesPerExtent);
    var (address, count) = ReadRun(page.AsSpan(3072 + extent * 8));
    if (count != BlocksPerInodeExtent || address <= 0) throw Damaged($"there is no inode {number}");
    if ((BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(2560 + extent * 4)) & 0x80000000u >> (int)(number % InodesPerExtent)) == 0)
      throw Damaged($"inode {number} counts as free");

    var slot = number % InodesPerExtent;
    var position = address * BlockSize + slot * InodeSize;
    var inode = new JfsInode(number, position, this.ReadBlock(address + slot * InodeSize / BlockSize).AsSpan((int)(slot * InodeSize % BlockSize), InodeSize).ToArray());
    if (inode.RecordedNumber != number || inode.Fileset != UserFileset || inode.Stamp != this._stamp || inode.Home != (address, count)
        || inode.Size is < 0 or > 1L << 52)
      throw Damaged($"inode {number} is damaged");
    return inode;
  }

  /// <summary>Where the extended attributes and the access list of an inode lie, when not in the inode.</summary>
  public static IEnumerable<(long Address, long Count)> AttributeRuns(JfsInode inode) {
    const byte InBlocks = 0x20;
    foreach (var offset in new[] { 88, 104 })
      if ((inode.Bytes[offset] & InBlocks) != 0)
        yield return ReadRun(inode.Bytes.AsSpan(offset + 8));
  }

  public static bool HasAttributes(JfsInode inode) => (inode.Bytes[88] | inode.Bytes[104]) != 0;

  // ── extent trees ───────────────────────────────────────────────────────

  /// <summary>The extents of a file, a long link or one of the volume's own inodes, in order.</summary>
  public JfsExtentTree ReadExtents(JfsInode inode) => this.ReadExtents(inode, TreeOffset, InodeSize - TreeOffset);

  /// <summary>
  /// The extents of a folder's index table. The first 12 positions stand in the inode; beyond
  /// them the same 96 bytes are the root of an extent tree.
  /// </summary>
  public JfsExtentTree ReadFolderIndex(JfsInode inode)
    => (this._flags & FlagFolderIndex) != 0 && inode.NextIndex > 13
      ? this.ReadExtents(inode, IndexTreeOffset, TreeOffset - IndexTreeOffset) : new([], []);

  private JfsExtentTree ReadExtents(JfsInode inode, int offset, int size) {
    var tree = new JfsExtentTree([], []);
    this.ReadExtentNode(tree, inode.Bytes.AsMemory(offset, size), inode.Position + offset, NodeRoot, 0, 1L << 40, 0);
    return tree;
  }

  private void ReadExtentNode(JfsExtentTree tree, ReadOnlyMemory<byte> memory, long position, byte root, long from, long to, int depth) {
    var node = memory.Span;
    var kind = node[16] & (NodeRoot | NodeLeaf | NodeInternal);
    var next = BinaryPrimitives.ReadUInt16LittleEndian(node[18..]);
    var room = BinaryPrimitives.ReadUInt16LittleEndian(node[20..]);
    if (kind != (root | NodeLeaf) && kind != (root | NodeInternal) || room > node.Length / 16 || next < 2 || next > room || depth > MaxDepth)
      throw Damaged("its extent tree is damaged");

    for (var i = 2; i < next; ++i) {
      var entry = memory.Span.Slice(i * 16, 16);
      var logical = (long)entry[3] << 32 | BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
      var (address, count) = ReadRun(entry[8..]);
      if ((entry[0] & ExtentCompressed) != 0) throw new NotSupportedException("compressed extents are not supported");
      if (count == 0 || address <= 0 || address + count > this.Blocks || logical >= to) throw Damaged("its extent tree is damaged");

      if ((kind & NodeLeaf) != 0) {
        if (logical < from || logical + count > to) throw Damaged("its extent tree is damaged");
        tree.Extents.Add(new(logical, address, count, (entry[0] & ExtentNotRecorded) == 0, position + i * 16 + 8));
        from = logical + count;
        continue;
      }
      // The first key of a node may be out of date; the others divide the file between the pages.
      var upper = i + 1 < next ? (long)memory.Span[i * 16 + 19] << 32 | BinaryPrimitives.ReadUInt32LittleEndian(memory.Span[(i * 16 + 20)..]) : to;
      var lower = i == 2 ? from : logical;
      if (count != 1 || lower < from || upper <= lower || upper > to) throw Damaged("its extent tree is damaged");
      var page = this.ReadBlock(address);
      if (ReadRun(page.AsSpan(24)) != (address, 1)) throw Damaged("its extent tree is damaged");
      tree.Pages.Add(address);
      this.ReadExtentNode(tree, page, address * BlockSize, 0, lower, upper, depth + 1);
      from = upper;
    }
  }

  // ── folders ────────────────────────────────────────────────────────────

  /// <summary>The parent a folder names.</summary>
  public static uint ParentOf(JfsInode folder) => BinaryPrimitives.ReadUInt32LittleEndian(folder.Bytes.AsSpan(TreeOffset + 20));

  /// <summary>
  /// Reads the names of a folder. A page that is damaged is left out and noted, the others are
  /// still read.
  /// </summary>
  public JfsFolder ReadFolder(JfsInode inode, string path) {
    var folder = new JfsFolder([], []);
    string? last = null;
    this.ReadFolderNode(folder, inode.Bytes.AsSpan(TreeOffset), NodeRoot, path, ref last, null, 0);
    return folder;
  }

  private void ReadFolderNode(JfsFolder folder, ReadOnlySpan<byte> node, byte root, string path, ref string? last, string? key, int depth) {
    var damage = $"the folder '{(path.Length == 0 ? "/" : path)}' is damaged";
    var kind = node[16] & (NodeRoot | NodeLeaf | NodeInternal);
    int count = node[17], slots, first, table;
    if (root != 0) {
      (slots, first, table) = (node.Length / SlotSize, 1, 24);
    } else {
      slots = node[20];
      table = node[21] * SlotSize;
      first = 1;
    }
    var tableSlots = root != 0 ? 0 : (slots + SlotSize - 1) / SlotSize;
    if (kind != (root | NodeLeaf) && kind != (root | NodeInternal) || depth > MaxDepth || slots * SlotSize != node.Length
        || root == 0 && (table < SlotSize || table + tableSlots * SlotSize > node.Length) || count > slots - 1 - tableSlots) {
      this.Note(damage);
      return;
    }

    var used = new bool[slots];
    var taken = 0;
    for (var i = 0; i < count; ++i) {
      int slot = node[table + i];
      if (this.ReadName(node, slot, first, slots, (kind & NodeLeaf) != 0, used, ref taken) is not { } name) {
        this.Note(damage);
        continue;
      }
      if ((kind & NodeInternal) != 0) {
        var (address, length) = ReadRun(node.Slice(slot * SlotSize, 8));
        try {
          if (length != 1 || folder.Pages.Contains(address)) throw Damaged(damage);
          var page = this.ReadBlock(address);
          if (ReadRun(page.AsSpan(24)) != (address, 1)) throw Damaged(damage);
          folder.Pages.Add(address);
          // The key of the first page may be anything.
          this.ReadFolderNode(folder, page, 0, path, ref last, i == 0 ? key : name, depth + 1);
        } catch (InvalidDataException) {
          this.Note(damage);
        }
        continue;
      }

      if (last != null && this.Compare(last, name) >= 0 || key != null && (this.Compare(key, name) > 0 || last != null && this.Compare(last, key) >= 0))
        this.Note(damage);
      key = null;
      last = name;
      if (name.Length == 0 || name.AsSpan().ContainsAny('/', '\0') || name is "." or "..") {
        this.Note(damage);
        continue;
      }
      folder.Names.Add(new(Decode(name), BinaryPrimitives.ReadUInt32LittleEndian(node[(slot * SlotSize)..])));
    }
    if (node[18] + taken != slots - 1 - tableSlots) this.Note(damage);
  }

  /// <summary>
  /// Follows a name through its slots: 11 characters in the first one (13 on OS/2 volumes, whose
  /// folders have no index, and in the pages above the names), 15 in each further one.
  /// </summary>
  private string? ReadName(ReadOnlySpan<byte> node, int slot, int first, int slots, bool isLeaf, bool[] used, ref int taken) {
    if (slot < first || slot >= slots) return null;
    var entry = node.Slice(slot * SlotSize, SlotSize);
    int next, length = isLeaf ? entry[5] : entry[9], inFirst = !isLeaf ? 11 : (this._flags & FlagFolderIndex) != 0 ? 11 : 13;
    next = (sbyte)(isLeaf ? entry[4] : entry[8]);
    var text = new StringBuilder(length);
    Append(text, entry[(isLeaf ? 6 : 10)..], Math.Min(length, inFirst));
    if (used[slot]) return null;
    used[slot] = true;
    ++taken;
    while (next >= 0) {
      if (next < first || next >= slots || used[next] || text.Length >= length) return null;
      used[next] = true;
      ++taken;
      entry = node.Slice(next * SlotSize, SlotSize);
      Append(text, entry[2..], Math.Min(length - text.Length, 15));
      next = (sbyte)entry[0];
    }
    return text.Length == length ? text.ToString() : null;

    static void Append(StringBuilder text, ReadOnlySpan<byte> units, int count) {
      for (var i = 0; i < count; ++i) text.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(units[(i * 2)..]));
    }
  }

  /// <summary>
  /// Names are sorted by their 16-bit units. OS/2 volumes ignore case, by a table of their own,
  /// which is only followed here for ASCII: where it would decide, a pair counts as sorted.
  /// </summary>
  private int Compare(string a, string b) {
    if ((this._flags & FlagOs2) == 0) return string.CompareOrdinal(a, b);
    for (var i = 0; i < Math.Min(a.Length, b.Length); ++i) {
      char x = char.IsAsciiLetterLower(a[i]) ? (char)(a[i] - 32) : a[i], y = char.IsAsciiLetterLower(b[i]) ? (char)(b[i] - 32) : b[i];
      if (x == y) continue;
      return x > 127 && y > 127 ? -1 : x - y;
    }
    return a.Length - b.Length;
  }

  private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

  /// <summary>
  /// Linux stores each byte of a name as a unit of its own unless the volume is mounted with
  /// <c>iocharset</c>, so a name in UTF-8 reads as Latin-1. Such a name is taken as UTF-8.
  /// </summary>
  private static string Decode(string units) {
    if (Ascii.IsValid(units) || units.Any(c => c > 0xFF)) return units;
    try {
      return StrictUtf8.GetString(Encoding.Latin1.GetBytes(units));
    } catch (DecoderFallbackException) {
      return units;
    }
  }

  // ── the block map ──────────────────────────────────────────────────────

  /// <summary>
  /// The words of the block map, 32 blocks each, the first one in the highest bit; a set bit is a
  /// block in use. The map keeps what is on disk and what the driver plans apart: a block counts
  /// as used when either says so.
  /// </summary>
  /// <remarks>After every 1024 pages of the map, and every 1024 of those, stands a page of summaries.</remarks>
  public IEnumerable<(long FirstBlock, uint[] Words, bool CountsAreRight)> ReadBlockMap() {
    for (var start = 0L; start < this.Blocks; start += BlocksPerMapPage) {
      var number = (start >> 13) + (start >> 23) + (start >> 33) + 4;
      var page = this.ReadPage(this._blockMap, number);
      var expected = (int)Math.Min(BlocksPerMapPage, this.Blocks - start);
      if (BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(8)) != start || BinaryPrimitives.ReadInt32LittleEndian(page) != expected)
        throw Damaged("the block map is damaged");
      var words = new uint[(expected + 31) / 32];
      var used = 0;
      for (var i = 0; i < words.Length; ++i) {
        var onDisk = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(3072 + i * 4));
        words[i] = onDisk | BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(2048 + i * 4));
        if (i == words.Length - 1 && expected % 32 != 0) words[i] &= uint.MaxValue << 32 - expected % 32;
        used += BitOperations.PopCount(words[i]);
      }
      yield return (start, words, expected - used == BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(4)));
    }
  }

  // ── contents ───────────────────────────────────────────────────────────

  /// <summary>Whether all of a run is in the image.</summary>
  public bool Holds(long address, long count) => (address + count) * BlockSize <= this._image.Length;

  public void CopyTo(long offset, Stream destination, long count) => this._image.CopyTo(offset, destination, count);
}
