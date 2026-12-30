#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Core.DiskImage;

namespace FileSystem.Ext;

/// <summary>
/// Reads ext2/ext3/ext4 filesystem images: superblock, group descriptors, inodes, folders,
/// block maps (ext2/3), extent trees (ext4) and contents kept inside the inode.
/// </summary>
/// <remarks>
/// <para>A damaged image is still read as far as it goes. What is wrong with the folder tree is in
/// <see cref="Damage" />; a file that cannot be given back whole is refused by
/// <see cref="EnsureReadable" />, <see cref="ExtractTo" /> and <see cref="Extract" />, never
/// returned short. As in the kernel, a structure whose checksum is wrong is not used.</para>
/// <para>The on-disk layout is that of <c>https://docs.kernel.org/filesystems/ext4/index.html</c>.</para>
/// </remarks>
public sealed class ExtReader : IDisposable {
  /// <summary>
  /// Random-access view. An ext2/3/4 volume is routinely far larger than an array,
  /// so the image is never copied into one.
  /// </summary>
  private readonly ImageAccessor _data;
  private readonly List<ExtEntry> _entries = [];

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<ExtEntry> Entries => _entries;

  /// <summary>What is wrong with the volume or its folder tree, or <see langword="null" /> when nothing is.</summary>
  /// <remarks>Files with damaged contents are not named here; see <see cref="EnsureReadable" />.</remarks>
  public string? Damage => _damageCount > 1 ? $"{_damage} (and {_damageCount - 1} more)" : _damage;

  /// <summary>Why a part of the folder tree cannot be read although it is sound, or <see langword="null" />.</summary>
  public string? Unsupported { get; private set; }

  private string? _damage;
  private int _damageCount;

  // Superblock fields
  private uint _inodesCount;
  private long _blocksCount;
  private int _blockSize;
  private uint _blocksPerGroup;
  private uint _inodesPerGroup;
  private ushort _inodeSize;
  private uint _featureCompat;
  private uint _featureIncompat;
  private uint _featureRoCompat;
  private uint _firstDataBlock;
  private uint _firstMetaGroup;
  private int _descriptorSize;
  private readonly uint[] _backupGroups = new uint[2];
  private readonly byte[] _uuid = new byte[16];
  private uint _checksumSeed;

  /// <summary>Where each group's inode table starts, once it was asked for; the text says why it is unusable.</summary>
  private readonly Dictionary<uint, (long Block, string? Problem)> _inodeTables = [];

  // Constants
  private const int SuperblockOffset = 1024;
  private const ushort ExtMagic = 0xEF53;
  private const ushort InodeModeDir = 0x4000;
  private const ushort InodeModeFile = 0x8000;
  private const ushort InodeModeSymlink = 0xA000;
  private const ushort InodeFormatMask = 0xF000;
  private const byte DirectoryFileType = 2;
  // Fast symlinks store the target inline in the 60-byte i_block[] area (inode
  // offset 40). ext uses the inline form whenever the target fits in that area,
  // i.e. i_size < 60; longer ("slow") targets live in the file's data blocks.
  private const int FastSymlinkMaxLen = 60;
  private const int BlockMapOffset = 40;
  private const int BlockMapBytes = 60;
  private const int ClassicInodeSize = 128;
  private const uint EncryptedFlag = 0x800;
  private const uint IndexedFolderFlag = 0x1000;
  private const uint ExtentsFlag = 0x80000;
  private const uint InlineDataFlag = 0x10000000;
  private const ushort ExtentMagic = 0xF30A;
  private const int MaxExtentDepth = 5;
  private const int MaxInitialisedExtent = 32768;
  private const uint RootInode = 2;

  private const uint CompatSparseSuper2 = 0x0200;
  private const uint IncompatJournalDevice = 0x0008;
  private const uint IncompatMetaGroups = 0x0010;
  private const uint IncompatExtents = 0x0040;
  private const uint Incompat64Bit = 0x0080;
  private const uint IncompatChecksumSeed = 0x2000;
  private const uint RoCompatSparseSuper = 0x0001;
  private const uint RoCompatGroupChecksums = 0x0010;
  private const uint RoCompatMetadataChecksums = 0x0400;

  private bool HasMetadataChecksums => (_featureRoCompat & RoCompatMetadataChecksums) != 0;

  /// <summary>
  /// Initializes a new instance of <see cref="ExtReader"/>.
  /// </summary>
  public ExtReader(Stream stream, bool leaveOpen = false) {
    ArgumentNullException.ThrowIfNull(stream);
    _data = new ImageAccessor(stream, leaveOpen: true);
    Parse();
  }

  private void Parse() {
    if (_data.Length < SuperblockOffset + 264)
      throw new InvalidDataException("ext: image too small for superblock.");

    // Read superblock at offset 1024
    var sb = _data.Read(SuperblockOffset, 1024).AsSpan();
    var magic = BinaryPrimitives.ReadUInt16LittleEndian(sb[56..]);
    if (magic != ExtMagic)
      throw new InvalidDataException($"ext: invalid magic 0x{magic:X4}, expected 0xEF53.");

    _featureCompat = BinaryPrimitives.ReadUInt32LittleEndian(sb[92..]);
    _featureIncompat = BinaryPrimitives.ReadUInt32LittleEndian(sb[96..]);
    _featureRoCompat = BinaryPrimitives.ReadUInt32LittleEndian(sb[100..]);
    if ((_featureIncompat & IncompatJournalDevice) != 0) {
      Unsupported = "the image is the external journal of another volume and holds no files";
      return;
    }

    _inodesCount = BinaryPrimitives.ReadUInt32LittleEndian(sb);
    _blocksCount = BinaryPrimitives.ReadUInt32LittleEndian(sb[4..]);
    if ((_featureIncompat & Incompat64Bit) != 0)
      _blocksCount |= (long)BinaryPrimitives.ReadUInt32LittleEndian(sb[0x150..]) << 32;
    var logBlockSize = BinaryPrimitives.ReadUInt32LittleEndian(sb[24..]);
    _blocksPerGroup = BinaryPrimitives.ReadUInt32LittleEndian(sb[32..]);
    _inodesPerGroup = BinaryPrimitives.ReadUInt32LittleEndian(sb[40..]);
    _inodeSize = BinaryPrimitives.ReadUInt16LittleEndian(sb[88..]);
    if (_inodeSize == 0) _inodeSize = ClassicInodeSize;
    _firstDataBlock = BinaryPrimitives.ReadUInt32LittleEndian(sb[20..]);
    if (logBlockSize > 6 || _blocksPerGroup == 0 || _inodesPerGroup == 0
        || _inodeSize < ClassicInodeSize || _inodeSize > 1024 << (int)logBlockSize
        || _blocksCount > long.MaxValue >> 16)
      throw new InvalidDataException("ext: the superblock describes an impossible volume.");
    _blockSize = 1024 << (int)logBlockSize;
    _firstMetaGroup = BinaryPrimitives.ReadUInt32LittleEndian(sb[0x104..]);
    _backupGroups[0] = BinaryPrimitives.ReadUInt32LittleEndian(sb[0x24C..]);
    _backupGroups[1] = BinaryPrimitives.ReadUInt32LittleEndian(sb[0x250..]);

    // A 64BIT volume writes wider group descriptors and says how wide in the
    // superblock; stepping through the table 32 bytes at a time then lands in the
    // middle of the second one.
    _descriptorSize = ExtBlockGroupGeometry.DescriptorSize(sb);
    if (_descriptorSize > _blockSize)
      throw new InvalidDataException("ext: the superblock describes an impossible volume.");

    sb.Slice(104, 16).CopyTo(_uuid);
    _checksumSeed = (_featureIncompat & IncompatChecksumSeed) != 0
      ? BinaryPrimitives.ReadUInt32LittleEndian(sb[0x270..])
      : ExtChecksums.SeedFromUuid(_uuid);

    if (HasMetadataChecksums && !ExtChecksums.SuperblockMatches(sb))
      ReportDamage("the checksum of the superblock is wrong");
    if (_data.Length / _blockSize < _blocksCount)
      ReportDamage($"it ends after {_data.Length / _blockSize} of its {_blocksCount} blocks");

    ReadTree();
  }

  private void ReportDamage(string what) {
    _damage ??= what;
    ++_damageCount;
  }

  private static InvalidDataException Damaged(string what) => new($"ext: {what}.");

  // ── Groups and inodes ───────────────────────────────────────────────────

  /// <summary>The block that holds the <paramref name="index" />th block of group descriptors.</summary>
  /// <remarks>
  /// All of them follow the superblock, unless the volume is laid out in meta groups: from
  /// <c>s_first_meta_bg</c> on, each lies in the first group it describes.
  /// </remarks>
  private long DescriptorBlock(uint index) {
    // Blocks of 1 KiB leave the boot block ahead of the superblock. Clusters (bigalloc) make
    // the volume count from block 0 all the same.
    var superblock = _firstDataBlock == 0 && _blockSize == 1024 ? 1L : _firstDataBlock;
    if ((_featureIncompat & IncompatMetaGroups) == 0 || index < _firstMetaGroup)
      return superblock + 1 + index;

    var group = (long)index * (_blockSize / _descriptorSize);
    if (group == 0) return superblock + 1;
    return _firstDataBlock + group * _blocksPerGroup + (HasSuperblock(group) ? 1 : 0);
  }

  private bool HasSuperblock(long group) {
    if (group == 0) return true;
    if ((_featureCompat & CompatSparseSuper2) != 0) return group == _backupGroups[0] || group == _backupGroups[1];
    if ((_featureRoCompat & RoCompatSparseSuper) == 0 || group == 1) return true;
    return IsPowerOf(3) || IsPowerOf(5) || IsPowerOf(7);

    bool IsPowerOf(long root) {
      var power = root;
      while (power < group) power *= root;
      return power == group;
    }
  }

  private (long Block, string? Problem) InodeTable(uint group) {
    if (_inodeTables.TryGetValue(group, out var known)) return known;

    var perBlock = (uint)(_blockSize / _descriptorSize);
    var offset = DescriptorBlock(group / perBlock) * _blockSize + group % perBlock * _descriptorSize;
    (long, string?) result;
    if (offset + _descriptorSize > _data.Length)
      result = (0, $"the descriptor of group {group} lies past the end of the image");
    else {
      var descriptor = _data.Read(offset, _descriptorSize);
      var sound = HasMetadataChecksums
        ? ExtChecksums.GroupDescriptorMatches(descriptor, group, _checksumSeed)
        : (_featureRoCompat & RoCompatGroupChecksums) == 0 || ExtChecksums.GroupDescriptorMatchesCrc16(descriptor, group, _uuid);
      long block = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(8));
      if (_descriptorSize >= 64) block |= (long)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(0x28)) << 32;
      result = (block, !sound ? $"the checksum of the descriptor of group {group} is wrong"
        : block <= _firstDataBlock || block >= _blocksCount ? $"the inode table of group {group} lies outside the volume"
        : null);
    }

    return _inodeTables[group] = result;
  }

  /// <summary>One inode as it is on the disk.</summary>
  private sealed record Inode(uint Number, byte[] Raw) {
    public ushort Format => (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(this.Raw) & InodeFormatMask);
    public uint Flags => BinaryPrimitives.ReadUInt32LittleEndian(this.Raw.AsSpan(32));
    public uint Generation => BinaryPrimitives.ReadUInt32LittleEndian(this.Raw.AsSpan(100));
    public int Links => BinaryPrimitives.ReadUInt16LittleEndian(this.Raw.AsSpan(26));
    public bool Has(uint flag) => (this.Flags & flag) != 0;

    /// <summary>The length of the contents; only files use the upper half, which other inodes have for an ACL.</summary>
    public long Size => BinaryPrimitives.ReadUInt32LittleEndian(this.Raw.AsSpan(4))
      | (this.Format == InodeModeFile ? (long)BinaryPrimitives.ReadUInt32LittleEndian(this.Raw.AsSpan(108)) << 32 : 0);
  }

  /// <exception cref="InvalidDataException">The inode is damaged or not in use.</exception>
  private Inode ReadInode(uint number) {
    if (number == 0 || number > _inodesCount)
      throw Damaged($"inode {number} does not exist, the volume has {_inodesCount}");

    var (table, problem) = InodeTable((number - 1) / _inodesPerGroup);
    if (problem != null) throw Damaged(problem);
    var offset = table * _blockSize + (long)((number - 1) % _inodesPerGroup) * _inodeSize;
    if (offset + _inodeSize > _data.Length)
      throw Damaged($"inode {number} lies past the end of the image");

    var inode = new Inode(number, _data.Read(offset, _inodeSize));
    if (inode.Format == 0) throw Damaged($"inode {number} is not in use");
    if (HasMetadataChecksums && !ExtChecksums.InodeMatches(inode.Raw, ExtChecksums.InodeSeed(_checksumSeed, number, inode.Generation)))
      throw Damaged($"the checksum of inode {number} is wrong");
    if (inode.Size < 0) throw Damaged($"inode {number} has an impossible size");
    return inode;
  }

  // ── Block maps and extent trees ─────────────────────────────────────────

  /// <summary>Blocks of a file that lie one after another on the disk.</summary>
  /// <param name="Logical">The first block's place in the file.</param>
  /// <param name="Physical">Its place on the disk.</param>
  /// <param name="Count">How many blocks there are.</param>
  /// <param name="Unwritten">They are allocated and were never written, and read as zeros.
  /// Copying them would hand back somebody else's deleted data.</param>
  private readonly record struct Run(long Logical, long Physical, long Count, bool Unwritten);

  /// <summary>
  /// The runs of an inode's first <paramref name="blocks" /> blocks, in the order of the file.
  /// What no run covers is a hole and reads as zeros.
  /// </summary>
  /// <exception cref="InvalidDataException">The map is damaged; the runs given back so far are sound.</exception>
  private IEnumerable<Run> Runs(Inode inode, long blocks) {
    var map = inode.Raw.AsSpan(BlockMapOffset, BlockMapBytes).ToArray();
    var runs = inode.Has(ExtentsFlag) && (_featureIncompat & IncompatExtents) != 0
      ? ExtentRuns(inode, map, depth: -1)
      : PointerRuns(map, blocks);

    var next = 0L;
    foreach (var run in runs) {
      if (run.Logical < next) throw Damaged("its extents are not in order");
      if (run.Logical >= blocks) yield break;
      if (run.Physical <= _firstDataBlock || run.Physical + run.Count > _blocksCount)
        throw Damaged($"its block {run.Logical} lies outside the volume");
      next = run.Logical + run.Count;
      yield return run;
    }
  }

  private IEnumerable<Run> PointerRuns(byte[] map, long blocks) {
    const int directPointers = 12;
    for (var i = 0; i < directPointers && i < blocks; ++i)
      if (BinaryPrimitives.ReadUInt32LittleEndian(map.AsSpan(i * 4)) is var direct and not 0)
        yield return new Run(i, direct, 1, false);

    // One pointer each to a tree of one, two and three levels.
    long first = directPointers, span = 1;
    for (var level = 1; level <= 3 && first < blocks; ++level) {
      span *= _blockSize / 4;
      if (BinaryPrimitives.ReadUInt32LittleEndian(map.AsSpan((directPointers + level - 1) * 4)) is var root and not 0)
        foreach (var run in PointerBlockRuns(root, first, span, blocks))
          yield return run;
      first += span;
    }

    if (first < blocks) throw Damaged("it is longer than its block map can be");
  }

  /// <param name="span">How many blocks of the file the pointer block stands for.</param>
  private IEnumerable<Run> PointerBlockRuns(long block, long first, long span, long blocks) {
    var pointers = ReadMapBlock(block, first);
    var step = span / (_blockSize / 4);
    for (var i = 0; i < _blockSize / 4; ++i) {
      var logical = first + i * step;
      if (logical >= blocks) yield break;
      var pointer = BinaryPrimitives.ReadUInt32LittleEndian(pointers.AsSpan(i * 4));
      // A zero pointer does not end the file: everything it would address is a hole.
      if (pointer == 0) continue;
      if (step == 1)
        yield return new Run(logical, pointer, 1, false);
      else
        foreach (var run in PointerBlockRuns(pointer, logical, step, blocks))
          yield return run;
    }
  }

  private byte[] ReadMapBlock(long block, long first) {
    if (block <= _firstDataBlock || block >= _blocksCount)
      throw Damaged($"the map of its blocks from {first} on lies outside the volume");
    if ((block + 1) * _blockSize > _data.Length)
      throw Damaged($"the map of its blocks from {first} on lies past the end of the image");
    return _data.Read(block * _blockSize, _blockSize);
  }

  /// <summary>Walks a node of an extent tree.</summary>
  /// <remarks>
  /// An extent says at which block of the file it starts, which is how a file has holes: nothing
  /// covers them. Putting the extents one behind another instead gives the wrong length and moves
  /// the data.
  /// </remarks>
  /// <param name="depth">The depth the node must have; -1 for the root, which sets it.</param>
  private IEnumerable<Run> ExtentRuns(Inode inode, byte[] node, int depth) {
    const int recordSize = 12; // of the header, an extent and an index alike
    var entries = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
    var max = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(4));
    var found = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(6));
    if (BinaryPrimitives.ReadUInt16LittleEndian(node) != ExtentMagic
        || entries > max || (max + 1) * recordSize > node.Length
        || (depth < 0 ? found > MaxExtentDepth : found != depth))
      throw Damaged("its extent tree is damaged");
    if (depth >= 0 && HasMetadataChecksums
        && !ExtChecksums.ExtentBlockMatches(node, (max + 1) * recordSize, ExtChecksums.InodeSeed(_checksumSeed, inode.Number, inode.Generation)))
      throw Damaged("the checksum of its extent tree is wrong");

    for (var i = 1; i <= entries; ++i) {
      var record = node.AsMemory(i * recordSize, recordSize);
      long logical = BinaryPrimitives.ReadUInt32LittleEndian(record.Span);
      if (found == 0) {
        // ee_block(4), ee_len(2), ee_start_hi(2), ee_start_lo(4)
        var length = BinaryPrimitives.ReadUInt16LittleEndian(record.Span[4..]);
        var start = (long)BinaryPrimitives.ReadUInt16LittleEndian(record.Span[6..]) << 32
          | BinaryPrimitives.ReadUInt32LittleEndian(record.Span[8..]);
        if (length == 0) throw Damaged("its extent tree is damaged");
        var unwritten = length > MaxInitialisedExtent;
        yield return new Run(logical, start, unwritten ? length - MaxInitialisedExtent : length, unwritten);
      } else {
        // ei_block(4), ei_leaf_lo(4), ei_leaf_hi(2), ei_unused(2)
        var leaf = (long)BinaryPrimitives.ReadUInt16LittleEndian(record.Span[8..]) << 32
          | BinaryPrimitives.ReadUInt32LittleEndian(record.Span[4..]);
        foreach (var run in ExtentRuns(inode, ReadMapBlock(leaf, logical), found - 1))
          yield return run;
      }
    }
  }

  private long BlocksFor(long bytes) => bytes / _blockSize + (bytes % _blockSize == 0 ? 0 : 1);

  /// <summary>
  /// Copies an inode's contents into <paramref name="destination" />, or only checks that this
  /// is possible when there is none. Nothing larger than a buffer is held.
  /// </summary>
  /// <exception cref="InvalidDataException">The contents cannot be given back whole.</exception>
  private void Copy(Inode inode, Stream? destination) {
    var size = inode.Size;
    if (inode.Has(InlineDataFlag)) {
      var (body, rest) = InlineData(inode);
      if (destination == null) return;
      var kept = body.Concat(rest).Take((int)Math.Min(size, int.MaxValue)).ToArray();
      destination.Write(kept);
      // mke2fs writes files that are one hole this way, with a size their inode has no bytes for.
      WriteZeros(destination, size - kept.Length);
      return;
    }

    var at = 0L;
    foreach (var run in Runs(inode, BlocksFor(size))) {
      var start = run.Logical * _blockSize;
      var length = Math.Min(run.Count * _blockSize, size - start);
      if (destination != null) WriteZeros(destination, start - at);
      if (run.Unwritten) {
        if (destination != null) WriteZeros(destination, length);
      } else {
        var offset = run.Physical * _blockSize;
        if (offset + length > _data.Length)
          throw Damaged($"its block {run.Logical + Math.Max(0, (_data.Length - offset) / _blockSize)} lies past the end of the image");
        if (destination != null) _data.CopyTo(offset, destination, length);
      }
      at = start + length;
    }

    // A file may end in a hole, too.
    if (destination != null) WriteZeros(destination, size - at);
  }

  private static readonly byte[] Zeros = new byte[64 * 1024];

  /// <summary>
  /// Writes the zeros a hole reads as. At the end of a file the hole stays one where the host can
  /// do that: a size no checksum covers may claim terabytes.
  /// </summary>
  private static void WriteZeros(Stream destination, long count) {
    if (count <= 0) return;
    if (destination is FileStream file && file.Position == file.Length) {
      file.SetLength(file.Length + count);
      file.Position = file.Length;
      return;
    }

    for (; count > 0; count -= Zeros.Length)
      destination.Write(Zeros, 0, (int)Math.Min(count, Zeros.Length));
  }

  /// <summary>
  /// The contents an inode holds itself: the 60 bytes of its block map, and what follows them,
  /// which is the value of its attribute <c>system.data</c>.
  /// </summary>
  private static (byte[] Body, byte[] Tail) InlineData(Inode inode)
    => (inode.Raw.AsSpan(BlockMapOffset, BlockMapBytes).ToArray(), ExtExtendedAttributes.InlineDataRest(inode.Raw));

  // ── Folders ─────────────────────────────────────────────────────────────

  /// <summary>The directory e2fsck reconnects orphaned files into, which mkfs makes.</summary>
  private const string LostAndFoundName = "lost+found";

  private readonly record struct Name(string Text, uint Inode, byte FileType);

  /// <summary>Lists every folder ahead of what is in it. Not recursive: a volume can nest folders deeper than a stack goes.</summary>
  private void ReadTree() {
    var seen = new HashSet<uint> { RootInode };
    var names = new Dictionary<uint, int>();
    var open = new Stack<(string Path, IEnumerator<Name> Names, HashSet<string> Known)>();
    try {
      var root = ReadInode(RootInode);
      if (root.Format != InodeModeDir) throw Damaged("inode 2 is no folder");
      open.Push(("", ReadFolder(root, "the root folder").GetEnumerator(), []));
    } catch (InvalidDataException ex) {
      ReportDamage($"the root folder cannot be read: {Reason(ex)}");
    }

    while (open.TryPeek(out var folder)) {
      if (!folder.Names.MoveNext()) {
        open.Pop();
        continue;
      }

      // Skip . and .., and the lost+found every ext volume is made with — it
      // belongs to the volume rather than to whoever filled it, and surfacing it
      // would put a directory nobody added into every listing.
      var name = folder.Names.Current;
      if (name.Text is "." or ".." || (folder.Path.Length == 0 && name.Text == LostAndFoundName)) continue;

      var path = folder.Path.Length == 0 ? name.Text : $"{folder.Path}/{name.Text}";
      if (!folder.Known.Add(name.Text)) ReportDamage($"the name '{path}' is there twice");
      Inode? inode = null;
      string? problem = null;
      try {
        inode = ReadInode(name.Inode);
      } catch (InvalidDataException ex) {
        problem = Reason(ex);
      }

      var isFolder = inode == null ? name.FileType == DirectoryFileType : inode.Format == InodeModeDir;
      _entries.Add(MakeEntry(path, name.Inode, inode, isFolder));
      if (!isFolder) {
        // One name too many leads to the wrong file. Fewer than the inode counts do no harm
        // here, and are what a volume has that was not cleanly unmounted.
        if (inode != null && (names[name.Inode] = names.GetValueOrDefault(name.Inode) + 1) == inode.Links + 1)
          ReportDamage($"inode {name.Inode}, last seen as '{path}', has {inode.Links + 1} names and {inode.Links} link{(inode.Links == 1 ? "" : "s")}");
        continue;
      }

      if (inode == null)
        ReportDamage($"the folder '{path}' cannot be read: {problem}");
      else if (!seen.Add(name.Inode))
        ReportDamage($"the folder '{path}' is also a folder elsewhere");
      else
        open.Push((path, ReadFolder(inode, $"the folder '{path}'").GetEnumerator(), []));
    }
  }

  /// <summary>The text of one of our own errors, for use inside another.</summary>
  private static string Reason(InvalidDataException ex) => ex.Message["ext: ".Length..].TrimEnd('.');

  private ExtEntry MakeEntry(string path, uint number, Inode? inode, bool isFolder) {
    if (inode == null) return new ExtEntry { Name = path, IsDirectory = isFolder, Inode = number };

    // mtime at inode offset 16
    var mtime = BinaryPrimitives.ReadUInt32LittleEndian(inode.Raw.AsSpan(16));
    var isSymlink = inode.Format == InodeModeSymlink;
    return new ExtEntry {
      Name = path,
      // A symlink's own size is the target-path byte length (i_size).
      Size = isFolder ? 0 : inode.Size,
      IsDirectory = isFolder,
      IsSymlink = isSymlink,
      LinkTarget = isSymlink ? ReadSymlinkTarget(inode) : null,
      LastModified = mtime == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(mtime).UtcDateTime,
      Inode = number,
    };
  }

  /// <summary>
  /// The names in one folder, in the order of the disk. Damage is reported and costs the names
  /// of the block it is in.
  /// </summary>
  private IEnumerable<Name> ReadFolder(Inode folder, string what) {
    if (folder.Has(EncryptedFlag)) {
      Unsupported ??= $"{what} is encrypted";
      yield break;
    }

    if (folder.Has(InlineDataFlag)) {
      byte[] body = [], rest = [];
      try {
        (body, rest) = InlineData(folder);
      } catch (InvalidDataException ex) {
        ReportDamage($"{what} is damaged: {Reason(ex)}");
      }
      // The body starts with the number of the parent, which has no entry of its own.
      foreach (var part in new[] { body.Length > 4 ? body[4..] : [], rest })
        foreach (var name in ReadNames(part, what))
          yield return name;
      yield break;
    }

    var blocks = BlocksFor(folder.Size);
    var next = 0L;
    foreach (var run in SoundRuns(folder, blocks, what)) {
      if (run.Logical > next) ReportDamage($"{what} has a hole at block {next}");
      next = run.Logical + run.Count;
      for (var i = 0L; i < run.Count && run.Logical + i < blocks; ++i) {
        var offset = (run.Physical + i) * _blockSize;
        if (run.Unwritten || offset + _blockSize > _data.Length) {
          ReportDamage(run.Unwritten ? $"{what} has a hole at block {run.Logical + i}" : $"block {run.Logical + i} of {what} lies past the end of the image");
          continue;
        }

        var block = _data.Read(offset, _blockSize);
        if (HasMetadataChecksums && !ExtChecksums.FolderBlockMatches(block, folder.Has(IndexedFolderFlag), run.Logical + i == 0,
              ExtChecksums.InodeSeed(_checksumSeed, folder.Number, folder.Generation))) {
          ReportDamage($"the checksum of block {run.Logical + i} of {what} is wrong");
          continue;
        }

        foreach (var name in ReadNames(block, what))
          yield return name;
      }
    }

    if (next < blocks) ReportDamage($"{what} has {next} of its {blocks} blocks");
  }

  /// <summary>The runs of a folder up to the first damage in its map, which is reported.</summary>
  private List<Run> SoundRuns(Inode folder, long blocks, string what) {
    var result = new List<Run>();
    try {
      foreach (var run in Runs(folder, blocks)) result.Add(run);
    } catch (InvalidDataException ex) {
      ReportDamage($"{what} is damaged: {Reason(ex)}");
    }
    return result;
  }

  private List<Name> ReadNames(byte[] block, string what) {
    const int headerSize = 8;
    var result = new List<Name>();
    var offset = 0;
    while (offset + headerSize <= block.Length) {
      var inode = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset));
      var length = ExtChecksums.RecordLength(block.AsSpan(offset), block.Length);
      var nameLength = block[offset + 6];
      if (length < headerSize + 4 || length % 4 != 0 || length < headerSize + nameLength || offset + length > block.Length) {
        ReportDamage($"{what} has a damaged entry");
        break;
      }

      if (inode != 0 && nameLength > 0) {
        var name = block.AsSpan(offset + headerSize, nameLength);
        if (name.ContainsAny((byte)'/', (byte)0))
          ReportDamage($"{what} has a name that no file can have");
        else
          result.Add(new Name(Encoding.UTF8.GetString(name), inode, block[offset + 7]));
      }
      offset += length;
    }
    return result;
  }

  // Decodes an S_IFLNK inode's target path. Fast symlinks (i_size < 60) store the
  // target inline in the 60-byte i_block[] area at inode offset 40; slow symlinks
  // store it in the file's data block(s), reached through the normal block/extent
  // walk. References: linux fs/ext4/symlink.c, e2fsprogs "fast symlink" handling.
  private string? ReadSymlinkTarget(Inode inode) {
    if (inode.Has(EncryptedFlag) || inode.Size > _blockSize) return null;
    byte[] target;
    if (inode.Size < FastSymlinkMaxLen && !inode.Has(ExtentsFlag | InlineDataFlag))
      target = inode.Raw.AsSpan(BlockMapOffset, (int)inode.Size).ToArray();
    else
      try {
        using var contents = new MemoryStream();
        Copy(inode, contents);
        target = contents.ToArray();
      } catch (InvalidDataException) {
        return null; // EnsureReadable says why
      }

    // No path has a zero in it: this was block numbers, or nothing at all.
    return target.Contains((byte)0) ? null : Encoding.UTF8.GetString(target);
  }

  // ── Contents ────────────────────────────────────────────────────────────

  /// <summary>Checks, without reading the contents, that <paramref name="entry" /> can be given back whole.</summary>
  /// <remarks>ext has no checksums over file contents, so changed bytes inside a file stay unnoticed.</remarks>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  /// <exception cref="NotSupportedException">The entry is sound, but encrypted.</exception>
  public void EnsureReadable(ExtEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    CopyEntry(entry, null);
  }

  private void CopyEntry(ExtEntry entry, Stream? destination) {
    if (entry.IsDirectory) return;
    try {
      var inode = ReadInode(entry.Inode);
      if (inode.Has(EncryptedFlag)) throw new NotSupportedException($"ext: '{entry.Name}' is encrypted.");
      if (entry.IsSymlink) {
        // A symlink's contents are its target path.
        if (entry.LinkTarget == null) {
          // The blocks first: that they are lost says more than that nothing came of them.
          Copy(inode, null);
          throw Damaged("its target is no path");
        }
        destination?.Write(Encoding.UTF8.GetBytes(entry.LinkTarget));
      } else if (inode.Format == InodeModeFile)
        Copy(inode, destination);
    } catch (InvalidDataException ex) {
      throw Damaged($"'{entry.Name}' is damaged: {Reason(ex)}");
    }
  }

  /// <summary>
  /// Copies <paramref name="entry" />'s bytes into <paramref name="destination" />
  /// without buffering the whole file.
  /// </summary>
  /// <exception cref="InvalidDataException">The entry is damaged; a part may have been written.</exception>
  /// <exception cref="NotSupportedException">The entry is encrypted.</exception>
  public void ExtractTo(ExtEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    CopyEntry(entry, destination);
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  /// <exception cref="NotSupportedException">The entry is encrypted.</exception>
  public byte[] Extract(ExtEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    using var contents = new MemoryStream();
    CopyEntry(entry, contents);
    return contents.ToArray();
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() { }
}
