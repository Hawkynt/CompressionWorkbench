#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Core.DiskImage;

namespace FileSystem.Xfs;

/// <summary>
/// Reads the directory tree of an SGI XFS filesystem image (versions 4 and 5) and extracts the
/// files it holds.
/// </summary>
/// <remarks>
/// <para>A damaged image is still read as far as it goes. What is wrong with the folder tree is in
/// <see cref="Damage" />; a file that cannot be given back whole is refused by
/// <see cref="EnsureReadable" />, <see cref="ExtractTo" /> and <see cref="Extract" />, never
/// returned short. As in the kernel, a structure whose checksum is wrong is not used.</para>
/// <para>The on-disk layout is that of "XFS Algorithms &amp; Data Structures",
/// <c>https://mirrors.edge.kernel.org/pub/linux/utils/fs/xfs/docs/xfs_filesystem_structure.pdf</c>.</para>
/// </remarks>
public sealed class XfsReader : IDisposable {
  private const uint XfsMagic = 0x58465342; // "XFSB"
  private const ushort InodeMagic = 0x494E; // "IN"

  private const ushort ModeMask = 0xF000;
  private const ushort ModeFolder = 0x4000;
  private const ushort ModeFile = 0x8000;
  private const ushort ModeSymlink = 0xA000;

  private const byte FormatLocal = 1;
  private const byte FormatExtents = 2;
  private const byte FormatBtree = 3;

  private const uint IncompatFtype = 0x001;
  private const uint IncompatBigtime = 0x008;
  private const uint IncompatNeedsRepair = 0x010;
  private const uint IncompatKnown = 0x7FF; // up to ZONE_GAPS
  private const ushort VersionMoreBits = 0x8000;
  private const ushort VersionAsciiCi = 0x4000;
  private const uint Features2Ftype = 0x200;

  private const ushort FlagRealtime = 0x0001;
  private const ulong Flag2Bigtime = 0x08;
  private const ulong Flag2Nrext64 = 0x10;

  // XD2B/XDB3 is the only block of a folder; XD2D/XDD3 are the blocks with names of a larger one.
  private const uint Dir2BlockMagic = 0x58443242;
  private const uint Dir3BlockMagic = 0x58444233;
  private const uint Dir2DataMagic = 0x58443244;
  private const uint Dir3DataMagic = 0x58444433;
  private const uint BmapMagic = 0x424D4150;    // "BMAP"
  private const uint BmapCrcMagic = 0x424D4133; // "BMA3"
  private const uint SymlinkMagic = 0x58534C4D; // "XSLM"

  private const ushort Dir2Leaf1Magic = 0xD2F1; // the index of a folder in one block,
  private const ushort Dir2LeafNMagic = 0xD2FF; // in several,
  private const ushort DaNodeMagic = 0xFEBE;    // and a block that leads to those

  private const int BasicBlockShift = 9; // blocks know their own place in units of 512 bytes
  private const int ExtentSize = 16;
  private const int MaxBtreeLevel = 9;
  private const int MaxSymlinkLength = 1024;
  private const int MaxDirectoryBlock = 64 * 1024;

  /// <summary>Folder blocks from this byte of the folder on hold its index, not names.</summary>
  private const long LeafSpaceStart = 1L << 35;

  /// <summary>From here on it holds a table of the free space in the blocks with names.</summary>
  private const long FreeSpaceStart = 1L << 36;

  private readonly ImageAccessor _img;
  private readonly long _len;
  private readonly List<XfsEntry> _entries = [];

  private int _blockSize;
  private int _inodeSize;
  private int _inodesPerBlockLog;
  private ulong _rootIno;
  private uint _agBlocks;
  private int _agBlkLog;
  private long _blocks;
  private int _directoryBlockSize;
  private bool _isV5;
  private bool _hasFtype;
  private uint _featuresIncompat;

  /// <summary>Whether names must agree with the hashes in the index of their folder. Checksums make that needless.</summary>
  private bool _checkNames;

  /// <summary>Why an inode must not be read although nothing is wrong with the inode itself.</summary>
  private readonly Dictionary<ulong, string> _problems = [];

  /// <summary>What owns which blocks; kept for version 4 only, where nothing else shows that a file has the blocks of another.</summary>
  private readonly List<(long Start, long Count, string Owner, ulong Inode)> _claims = [];

  private string? _damage;
  private int _damageCount;

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<XfsEntry> Entries => _entries;

  /// <summary>What is wrong with the volume or its folder tree, or <see langword="null" /> when nothing is.</summary>
  /// <remarks>Files with damaged contents are not named here; see <see cref="EnsureReadable" />.</remarks>
  public string? Damage => _damageCount > 1 ? $"{_damage} (and {_damageCount - 1} more)" : _damage;

  /// <summary>Why a part of the folder tree cannot be trusted although nothing is damaged, or <see langword="null" />.</summary>
  public string? Unsupported { get; private set; }

  /// <summary>
  /// Initializes a new instance of <see cref="XfsReader"/>.
  /// </summary>
  public XfsReader(Stream stream, bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(stream);
    if (stream.CanSeek) stream.Position = 0;
    // Blocks are pulled on demand: an XFS volume's metadata is a small part
    // however many gigabytes of file extents lie between it.
    _img = new ImageAccessor(stream, leaveOpen);
    _len = _img.Length;
    Parse();
  }

  /// <summary>Total size of the backing image in bytes.</summary>
  public long Length => this._len;

  private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
  private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
  private static ulong U64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt64BigEndian(data[at..]);

  private void ReportDamage(string what) {
    _damage ??= what;
    ++_damageCount;
  }

  private static InvalidDataException Damaged(string what) => new($"XFS: {what}.");

  /// <summary>The text of one of our own errors, for use inside another.</summary>
  private static string Reason(InvalidDataException ex) => ex.Message["XFS: ".Length..].TrimEnd('.');

  private void Parse() {
    if (_len < 512)
      throw new InvalidDataException("XFS: image too small.");
    var sb = _img.Read(0, 512);
    if (U32(sb, 0) != XfsMagic)
      throw new InvalidDataException("XFS: invalid superblock magic.");

    var blockSize = U32(sb, 4);
    var blocks = U64(sb, 8);
    _rootIno = U64(sb, 56);
    _agBlocks = U32(sb, 84);
    var version = U16(sb, 100);
    var sectorSize = U16(sb, 102);
    _inodeSize = U16(sb, 104);
    _agBlkLog = sb[124];
    var dirBlkLog = sb[192];
    _isV5 = (version & 0xF) >= 5;
    if (_isV5) {
      _featuresIncompat = U32(sb, 216);
      _hasFtype = (_featuresIncompat & IncompatFtype) != 0;
    } else
      _hasFtype = (version & VersionMoreBits) != 0 && (U32(sb, 200) & Features2Ftype) != 0;
    // Volumes that ignore case hash their names in another way.
    _checkNames = !_isV5 && (version & VersionAsciiCi) == 0;

    if (blockSize == 0) blockSize = 4096;
    if (_inodeSize == 0) _inodeSize = 256;
    if (blockSize is < 512 or > 65536 || !IsPowerOfTwo(blockSize)
        || _inodeSize is < 256 or > 2048 || !IsPowerOfTwo((uint)_inodeSize) || _inodeSize > blockSize)
      throw new InvalidDataException("XFS: the superblock describes an impossible volume.");
    _blockSize = (int)blockSize;
    if (blocks == 0) blocks = (ulong)(_len / _blockSize);
    if (_agBlocks == 0) _agBlocks = (uint)Math.Min(uint.MaxValue, blocks);
    if (_agBlkLog == 0) _agBlkLog = CeilingLog(_agBlocks);
    _inodesPerBlockLog = CeilingLog((uint)(_blockSize / _inodeSize));
    if (blocks > (ulong)(long.MaxValue / _blockSize) || _agBlkLog != CeilingLog(_agBlocks)
        || dirBlkLog > 7 || (_directoryBlockSize = _blockSize << dirBlkLog) > MaxDirectoryBlock)
      throw new InvalidDataException("XFS: the superblock describes an impossible volume.");
    _blocks = (long)blocks;

    if (_isV5) {
      if (sectorSize is < 512 or > 32768 || !XfsVolumeGeometry.ChecksumMatches(_img.Read(0, sectorSize), 224))
        ReportDamage("the checksum of the superblock is wrong");
      if ((_featuresIncompat & IncompatNeedsRepair) != 0)
        ReportDamage("the volume is marked as in need of repair");
      if ((_featuresIncompat & ~IncompatKnown) is var unknown and not 0)
        Unsupported = $"the volume uses features this reader does not know (0x{unknown:X})";
    }
    if (_len / _blockSize < _blocks)
      ReportDamage($"it ends after {_len / _blockSize} of its {_blocks} blocks");

    ReadTree();
    if (!_isV5) FindSharedBlocks(U64(sb, 48), U32(sb, 96), Math.Max(sectorSize, (ushort)512));
  }

  private static bool IsPowerOfTwo(uint value) => (value & (value - 1)) == 0;

  private static int CeilingLog(uint value) {
    var log = 0;
    while (1UL << log < value) ++log;
    return log;
  }

  // ── Inodes ──────────────────────────────────────────────────────────────

  /// <summary>One inode as it is on the disk.</summary>
  private sealed record Inode(ulong Number, byte[] Raw, bool IsV5) {
    public ushort Type => (ushort)(U16(this.Raw, 2) & ModeMask);
    public byte Format => this.Raw[5];
    public ulong Size => U64(this.Raw, 56);
    /// <summary>How many blocks the contents own; 0 when the count may include those of the attributes.</summary>
    public ulong Blocks => this.Raw[82] != 0 && (this.Raw[83] is FormatExtents or FormatBtree) ? 0 : U64(this.Raw, 64);
    public uint Links => this.Raw[4] == 1 ? U16(this.Raw, 6) : U32(this.Raw, 16);
    public ulong Flags2 => this.IsV5 ? U64(this.Raw, 120) : 0;
    public bool IsRealtime => (U16(this.Raw, 90) & FlagRealtime) != 0;

    /// <summary>How many extents the contents have. The field moved when 32 bits became too few.</summary>
    public ulong Extents => (this.Flags2 & Flag2Nrext64) != 0 ? U64(this.Raw, 24) : U32(this.Raw, 76);

    /// <summary>The part that describes the contents; the attributes, if there are any, follow it.</summary>
    public ReadOnlySpan<byte> DataFork {
      get {
        var start = this.IsV5 ? 176 : 100;
        var length = this.Raw[82] == 0 ? this.Raw.Length - start : this.Raw[82] * 8;
        return length > this.Raw.Length - start
          ? throw Damaged($"the attributes of inode {this.Number} start outside of it")
          : this.Raw.AsSpan(start, length);
      }
    }
  }

  /// <exception cref="InvalidDataException">The inode is damaged or not in use.</exception>
  private Inode ReadInode(ulong number) {
    var block = XfsVolumeGeometry.LinearBlock(number >> _inodesPerBlockLog, _agBlocks, _agBlkLog);
    if (number == 0 || block < 0 || block >= _blocks)
      throw Damaged($"inode {number} does not exist");
    var offset = block * _blockSize + (long)(number & ((1UL << _inodesPerBlockLog) - 1)) * _inodeSize;
    if (offset + _inodeSize > _len)
      throw Damaged($"inode {number} lies past the end of the image");

    var inode = new Inode(number, _img.Read(offset, _inodeSize), _isV5);
    if (U16(inode.Raw, 0) != InodeMagic) throw Damaged($"inode {number} is not there");
    if (_isV5) {
      if (!XfsVolumeGeometry.ChecksumMatches(inode.Raw, 100)) throw Damaged($"the checksum of inode {number} is wrong");
      if (U64(inode.Raw, 152) != number) throw Damaged($"another inode is in the place of inode {number}");
    }
    if (inode.Type == 0) throw Damaged($"inode {number} is not in use");
    if (inode.Size > long.MaxValue) throw Damaged($"inode {number} has an impossible size");
    return inode;
  }

  private DateTime? Modified(Inode inode) {
    const long bigtimeStart = -(1L << 31); // bigtime counts from the first second the old form knew
    const long nanosecondsPerSecond = 1_000_000_000;
    if ((_featuresIncompat & IncompatBigtime) != 0 && (inode.Flags2 & Flag2Bigtime) != 0) {
      var stamp = U64(inode.Raw, 40);
      return DateTime.UnixEpoch
        .AddSeconds((long)(stamp / nanosecondsPerSecond) + bigtimeStart)
        .AddTicks((long)(stamp % nanosecondsPerSecond) / 100);
    }

    var seconds = (int)U32(inode.Raw, 40);
    var nanoseconds = U32(inode.Raw, 44);
    if (seconds == 0 && nanoseconds == 0) return null;
    return DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(nanoseconds < nanosecondsPerSecond ? nanoseconds / 100 : 0);
  }

  // ── Extents ─────────────────────────────────────────────────────────────

  /// <summary>Blocks of a file that lie one after another on the disk.</summary>
  /// <param name="Logical">The first block's place in the file.</param>
  /// <param name="Physical">Its place on the disk, counted from the start of the volume.</param>
  /// <param name="Count">How many blocks there are.</param>
  /// <param name="Unwritten">They are allocated and were never written, and read as zeros.
  /// Copying them would hand back somebody else's deleted data.</param>
  private readonly record struct Run(long Logical, long Physical, long Count, bool Unwritten);

  /// <summary>All runs of an inode in the order of the file. What no run covers is a hole and reads as zeros.</summary>
  /// <exception cref="InvalidDataException">The map is damaged.</exception>
  private List<Run> Runs(Inode inode) {
    var runs = new List<Run>();
    var fork = inode.DataFork;
    switch (inode.Format) {
      case FormatExtents:
        if (inode.Extents > (ulong)(fork.Length / ExtentSize)) throw Damaged("it has more extents than its inode can hold");
        AddExtents(fork, (int)inode.Extents, runs);
        break;
      case FormatBtree: {
        // The root in the inode has a short header: level(2), number of records(2).
        int level = U16(fork, 0), records = U16(fork, 2);
        var room = (fork.Length - 4) / ExtentSize;
        if (level is 0 or > MaxBtreeLevel || records == 0 || records > room) throw Damaged("its extent tree is damaged");
        for (var i = 0; i < records; ++i)
          AddTreeBlock(inode, U64(fork, 4 + room * 8 + i * 8), level - 1, runs);
        break;
      }
      default:
        throw Damaged("its contents are kept in a way that no file has");
    }

    if ((ulong)runs.Count != inode.Extents) throw Damaged($"it has {runs.Count} of its {inode.Extents} extents");
    return runs;
  }

  private void AddTreeBlock(Inode inode, ulong stored, int level, List<Run> runs) {
    var header = _isV5 ? 72 : 24;
    var block = ReadBlocks(stored, _blockSize, "a block of its extent tree");
    if (_isV5) CheckBlock(block, stored, inode.Number, crcOffset: 64, ownerOffset: 56, placeOffset: 24, "a block of its extent tree");
    int records = U16(block, 6), room = (_blockSize - header) / ExtentSize;
    if (U32(block, 0) != (_isV5 ? BmapCrcMagic : BmapMagic) || U16(block, 4) != level || records > room || records == 0)
      throw Damaged("its extent tree is damaged");
    if (level == 0)
      AddExtents(block.AsSpan(header), records, runs);
    else
      for (var i = 0; i < records; ++i)
        AddTreeBlock(inode, U64(block, header + room * 8 + i * 8), level - 1, runs);
  }

  /// <summary>
  /// Reads packed extents: 1 bit unwritten, 54 bits place in the file, 52 bits place on the
  /// disk, 21 bits length.
  /// </summary>
  private void AddExtents(ReadOnlySpan<byte> records, int count, List<Run> runs) {
    for (var i = 0; i < count; ++i) {
      ulong high = U64(records, i * ExtentSize), low = U64(records, i * ExtentSize + 8);
      var logical = (long)(high >> 9 & (1UL << 54) - 1);
      var length = (long)(low & 0x1FFFFF);
      var physical = Place((high & 0x1FF) << 43 | low >> 21, length);
      if (length == 0 || physical < 0) throw Damaged($"its block {logical} lies outside the volume");
      if (runs.Count > 0 && logical < runs[^1].Logical + runs[^1].Count) throw Damaged("its extents are not in order");
      runs.Add(new Run(logical, physical, length, high >> 63 != 0));
    }
  }

  /// <summary>Where <paramref name="count" /> blocks start, or -1 when they do not all lie in one group of the volume.</summary>
  private long Place(ulong stored, long count) {
    var linear = XfsVolumeGeometry.LinearBlock(stored, _agBlocks, _agBlkLog);
    return linear < 0 || linear + count > _blocks || linear % _agBlocks + count > _agBlocks ? -1 : linear;
  }

  private byte[] ReadBlocks(ulong stored, int length, string what) {
    var linear = Place(stored, length / _blockSize);
    if (linear < 0) throw Damaged($"{what} lies outside the volume");
    if (linear * _blockSize + length > _len) throw Damaged($"{what} lies past the end of the image");
    return _img.Read(linear * _blockSize, length);
  }

  private void CheckBlock(byte[] block, ulong stored, ulong owner, int crcOffset, int ownerOffset, int placeOffset, string what)
    => CheckBlock(block, Place(stored, 1), owner, crcOffset, ownerOffset, placeOffset, what);

  /// <summary>A block of version 5 has a checksum and knows its place and its inode, so that a stray one is noticed.</summary>
  private void CheckBlock(byte[] block, long linear, ulong owner, int crcOffset, int ownerOffset, int placeOffset, string what) {
    if (!XfsVolumeGeometry.ChecksumMatches(block, crcOffset)) throw Damaged($"the checksum of {what} is wrong");
    if (U64(block, ownerOffset) != owner || U64(block, placeOffset) != (ulong)(linear * _blockSize >> BasicBlockShift))
      throw Damaged($"{what} belongs elsewhere");
  }

  // ── Folders ─────────────────────────────────────────────────────────────

  private readonly record struct Name(string Text, ulong Inode, byte FileType);

  /// <summary>The type a folder entry must give for an inode.</summary>
  private static byte FileTypeOf(ushort mode) => mode switch {
    ModeFile => 1, ModeFolder => 2, 0x2000 => 3, 0x6000 => 4, 0x1000 => 5, 0xC000 => 6, ModeSymlink => 7, _ => 0,
  };

  /// <summary>Lists every folder ahead of what is in it. Not recursive: a volume can nest folders deeper than a stack goes.</summary>
  private void ReadTree() {
    var seen = new HashSet<ulong> { _rootIno };
    var names = new Dictionary<ulong, uint>();
    var open = new Stack<(string Path, IEnumerator<Name> Names, HashSet<string> Known)>();
    try {
      var root = ReadInode(_rootIno);
      if (root.Type != ModeFolder) throw Damaged($"inode {_rootIno} is no folder");
      open.Push(("", ReadFolder(root, "the root folder").GetEnumerator(), []));
    } catch (InvalidDataException ex) {
      ReportDamage($"the root folder cannot be read: {Reason(ex)}");
    }

    while (open.TryPeek(out var folder)) {
      if (!folder.Names.MoveNext()) {
        open.Pop();
        continue;
      }

      var name = folder.Names.Current;
      var path = folder.Path.Length == 0 ? name.Text : $"{folder.Path}/{name.Text}";
      if (!folder.Known.Add(name.Text)) ReportDamage($"the name '{path}' is there twice");
      Inode? inode = null;
      string? problem = null;
      try {
        inode = ReadInode(name.Inode);
      } catch (InvalidDataException ex) {
        problem = Reason(ex);
      }

      var isFolder = inode == null ? name.FileType == FileTypeOf(ModeFolder) : inode.Type == ModeFolder;
      _entries.Add(new XfsEntry {
        Name = path,
        Size = inode == null || inode.Type is not (ModeFile or ModeSymlink) ? 0 : (long)inode.Size,
        IsDirectory = isFolder,
        LastModified = inode == null ? null : Modified(inode),
        InodeNumber = (long)name.Inode,
      });
      if (inode != null && _hasFtype && name.FileType != 0 && name.FileType != FileTypeOf(inode.Type)) {
        ReportDamage($"'{path}' leads to an inode of another type");
        _problems.TryAdd(name.Inode, "its folder knows it as another type");
      }
      if (!isFolder) {
        // One name too many leads to the wrong file. Fewer than the inode counts do no harm
        // here, and are what a volume has that was not cleanly unmounted.
        if (inode is { Links: > 0 } && (names[name.Inode] = names.GetValueOrDefault(name.Inode) + 1) == inode.Links + 1)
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

  /// <summary>
  /// The names in one folder, in the order of the disk. Damage is reported and costs the names
  /// of the block it is in.
  /// </summary>
  private IEnumerable<Name> ReadFolder(Inode folder, string what) {
    if (folder.Format == FormatLocal) {
      foreach (var name in ReadShortFolder(folder, what))
        yield return name;
      yield break;
    }

    var runs = new List<Run>();
    try {
      runs = Runs(folder);
    } catch (InvalidDataException ex) {
      ReportDamage($"{what} is damaged: {Reason(ex)}");
    }

    foreach (var run in runs) Claim(run, what, folder.Number);
    var index = _checkNames ? ReadIndex(runs, what) : null;

    // A folder block can be several blocks of the volume that do not lie together. Whole ones
    // may be missing: a folder gives back a block that has no names left.
    var perBlock = _directoryBlockSize / _blockSize;
    var end = LeafSpaceStart / _blockSize;
    var next = 0L;
    var found = 0;
    foreach (var run in runs) {
      for (var at = Math.Max(next, run.Logical / perBlock * perBlock); at < run.Logical + run.Count && at < end; at += perBlock) {
        next = at + perBlock;
        ++found;
        foreach (var name in ReadFolderBlock(folder, runs, at, index, what))
          yield return name;
      }
    }

    if (found == 0 && runs.Count > 0) ReportDamage($"{what} has no block with names");
  }

  private List<Name> ReadFolderBlock(Inode folder, List<Run> runs, long logical, Dictionary<long, uint>? index, string what) {
    var result = new List<Name>();
    var label = $"block {logical * _blockSize / _directoryBlockSize} of {what}";
    try {
      var block = ReadWhole(runs, logical, label, out var first);
      if (_isV5) CheckBlock(block, first, folder.Number, crcOffset: 4, ownerOffset: 40, placeOffset: 8, label);
      ReadNames(block, logical * _blockSize, index, label, result);
    } catch (InvalidDataException ex) {
      ReportDamage(Reason(ex));
    }
    return result;
  }

  /// <summary>Puts a folder block together, which can be several blocks of the volume that do not lie together.</summary>
  private byte[] ReadWhole(List<Run> runs, long logical, string label, out long first) {
    var block = new byte[_directoryBlockSize];
    first = -1;
    for (var i = 0; i < _directoryBlockSize / _blockSize; ++i) {
      var run = runs.Find(r => logical + i >= r.Logical && logical + i < r.Logical + r.Count);
      if (run.Count == 0 || run.Unwritten) throw Damaged($"{label} is not whole");
      var linear = run.Physical + logical + i - run.Logical;
      if (i == 0) first = linear;
      if ((linear + 1) * _blockSize > _len) throw Damaged($"{label} lies past the end of the image");
      _img.Read(linear * _blockSize, block.AsSpan(i * _blockSize, _blockSize));
    }
    return block;
  }

  /// <summary>The hash of each name by its place in the folder, from the blocks that hold only the index.</summary>
  /// <returns><see langword="null" /> when the index is damaged, which is reported.</returns>
  private Dictionary<long, uint>? ReadIndex(List<Run> runs, string what) {
    var index = new Dictionary<long, uint>();
    var perBlock = _directoryBlockSize / _blockSize;
    var next = LeafSpaceStart / _blockSize;
    try {
      foreach (var run in runs)
        for (var at = Math.Max(next, run.Logical / perBlock * perBlock); at < run.Logical + run.Count && at < FreeSpaceStart / _blockSize; at += perBlock) {
          next = at + perBlock;
          var block = ReadWhole(runs, at, $"the index of {what}", out _);
          // neighbours(4+4), magic(2), padding(2), number of names(2), number of those no longer used(2)
          var magic = U16(block, 8);
          if (magic == DaNodeMagic) continue;
          int count = U16(block, 12);
          if (magic is not (Dir2Leaf1Magic or Dir2LeafNMagic) || 16 + count * 8 > block.Length) throw Damaged($"the index of {what} is damaged");
          AddHashes(block.AsSpan(16, count * 8), index);
        }
    } catch (InvalidDataException ex) {
      ReportDamage(Reason(ex));
      return null;
    }
    return index;
  }

  /// <summary>Adds index entries: hash(4), place in the folder in units of 8 bytes(4), which is 0 for one no longer used.</summary>
  private static void AddHashes(ReadOnlySpan<byte> entries, Dictionary<long, uint> index) {
    for (var i = 0; i < entries.Length; i += 8)
      if (U32(entries, i + 4) is var place and not 0)
        index[(long)place * 8] = U32(entries, i);
  }

  private void ReadNames(byte[] block, long place, Dictionary<long, uint>? index, string label, List<Name> result) {
    const int freeTag = 0xFFFF;
    var magic = U32(block, 0);
    var isOnly = magic == (_isV5 ? Dir3BlockMagic : Dir2BlockMagic);
    if (!isOnly && magic != (_isV5 ? Dir3DataMagic : Dir2DataMagic)) throw Damaged($"{label} is no block of a folder");

    var end = block.Length;
    var expected = -1L;
    if (isOnly) {
      // Its index is at its end: 8 bytes for each name, then the number of them and of those no longer used.
      long count = U32(block, end - 8), stale = U32(block, end - 4);
      if (stale > count || count * 8 > end - 8 - 64) throw Damaged($"{label} has a damaged index");
      expected = count - stale;
      end -= (int)(8 + count * 8);
      if (index != null) AddHashes(block.AsSpan(end, (int)count * 8), index);
    }

    var at = _isV5 ? 64 : 16;
    var seen = 0;
    while (at < end) {
      int length;
      if (end - at >= 8 && U16(block, at) == freeTag) {
        length = U16(block, at + 2);
        if (length < 8) throw Damaged($"{label} has a damaged entry");
      } else {
        // inode(8), length of the name(1), name, type(1) if the volume keeps it, own place(2), padded to 8
        var nameLength = end - at >= 16 ? block[at + 8] : 0;
        var used = 9 + nameLength + (_hasFtype ? 1 : 0) + 2;
        length = used + 7 & ~7;
        if (nameLength == 0 || length > end - at || U16(block, at + length - 2) != at) throw Damaged($"{label} has a damaged entry");
        ++seen;
        if (index != null && (!index.TryGetValue(place + at, out var hash) || hash != XfsVolumeGeometry.HashName(block.AsSpan(at + 9, nameLength))))
          ReportDamage($"a name in {label} is not the one its index knows");
        AddName(block.AsSpan(at + 9, nameLength), U64(block, at), _hasFtype ? block[at + 9 + nameLength] : (byte)0, label, result);
      }

      if (length % 8 != 0 || length > end - at) throw Damaged($"{label} has a damaged entry");
      at += length;
    }

    if (expected >= 0 && expected != seen) throw Damaged($"{label} has {seen} of its {expected} names");
  }

  private void AddName(ReadOnlySpan<byte> name, ulong inode, byte fileType, string label, List<Name> result) {
    if (name.SequenceEqual("."u8) || name.SequenceEqual(".."u8)) return;
    if (name.ContainsAny((byte)'/', (byte)0))
      ReportDamage($"{label} has a name that no file can have");
    else
      result.Add(new Name(Encoding.UTF8.GetString(name), inode, fileType));
  }

  /// <summary>A folder small enough to be kept in its inode.</summary>
  private List<Name> ReadShortFolder(Inode folder, string what) {
    var result = new List<Name>();
    try {
      var fork = folder.DataFork;
      if (folder.Size > (ulong)fork.Length || folder.Size < 6) throw Damaged($"{what} has an impossible size");
      fork = fork[..(int)folder.Size];

      // number of names(1), how many need 8 bytes for an inode(1), parent; one that does makes all of them wide.
      int count = fork[0], inodeSize = fork[1] == 0 ? 4 : 8;
      var at = 2 + inodeSize;
      for (var i = 0; i < count; ++i) {
        // length of the name(1), its place in a larger folder(2), name, type(1) if the volume keeps it, inode
        var nameLength = at < fork.Length ? fork[at] : 0;
        var inodeAt = at + 3 + nameLength + (_hasFtype ? 1 : 0);
        if (nameLength == 0 || inodeAt + inodeSize > fork.Length) throw Damaged($"{what} has a damaged entry");
        AddName(fork.Slice(at + 3, nameLength), inodeSize == 4 ? U32(fork, inodeAt) : U64(fork, inodeAt),
          _hasFtype ? fork[inodeAt - 1] : (byte)0, what, result);
        at = inodeAt + inodeSize;
      }
      if (at != fork.Length) throw Damaged($"{what} has a damaged entry");
    } catch (InvalidDataException ex) {
      ReportDamage(Reason(ex));
    }
    return result;
  }

  // ── Owners of blocks ────────────────────────────────────────────────────

  private void Claim(Run run, string owner, ulong inode) {
    if (!_isV5) _claims.Add((run.Physical, run.Count, owner, inode));
  }

  /// <summary>
  /// Finds blocks that have two owners. Version 4 has no way to share blocks, so one of the two
  /// has the wrong contents, and nothing says which.
  /// </summary>
  private void FindSharedBlocks(ulong log, uint logBlocks, int sectorSize) {
    // Each group starts with four sectors that describe it.
    var headBlocks = (4 * sectorSize + _blockSize - 1) / _blockSize;
    for (var start = 0L; start < _blocks; start += _agBlocks) _claims.Add((start, headBlocks, "the volume", 0));
    if (log != 0 && Place(log, logBlocks) is var logStart and >= 0) _claims.Add((logStart, logBlocks, "the log", 0));

    var inodes = new Dictionary<ulong, string>();
    foreach (var entry in _entries)
      inodes.TryAdd((ulong)entry.InodeNumber, $"'{entry.Name}'");
    foreach (var block in inodes.Keys.Append(_rootIno).Select(i => i >> _inodesPerBlockLog).Distinct())
      if (XfsVolumeGeometry.LinearBlock(block, _agBlocks, _agBlkLog) is var linear and >= 0 && linear < _blocks)
        _claims.Add((linear, 1, "the inodes", 0));

    foreach (var (number, name) in inodes)
      try {
        var inode = ReadInode(number);
        if (inode.Type is not (ModeFile or ModeSymlink) || inode.IsRealtime || inode.Format == FormatLocal) continue;
        foreach (var run in Runs(inode)) Claim(run, name, number);
      } catch (InvalidDataException) {
        // Whoever asks for the file is told.
      }

    _claims.Sort((a, b) => a.Start.CompareTo(b.Start));
    var last = _claims[0];
    foreach (var claim in _claims.Skip(1)) {
      if (claim.Start < last.Start + last.Count) {
        ReportDamage($"block {claim.Start} belongs to both {last.Owner} and {claim.Owner}");
        _problems.TryAdd(last.Inode, $"it shares blocks with {claim.Owner}");
        _problems.TryAdd(claim.Inode, $"it shares blocks with {last.Owner}");
      }
      if (claim.Start + claim.Count > last.Start + last.Count) last = claim;
    }
    _claims.Clear();
  }

  // ── Contents ────────────────────────────────────────────────────────────

  /// <summary>Checks, without reading the contents, that <paramref name="entry" /> can be given back whole.</summary>
  /// <remarks>XFS has no checksums over file contents, so changed bytes inside a file stay unnoticed.</remarks>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  /// <exception cref="NotSupportedException">The entry is sound, but kept on a realtime device.</exception>
  public void EnsureReadable(XfsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    CopyEntry(entry, null);
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  /// <exception cref="NotSupportedException">The entry is kept on a realtime device.</exception>
  public byte[] Extract(XfsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.Size > Array.MaxLength)
      throw new IOException(
        $"XFS: '{entry.Name}' is {entry.Size:N0} bytes, past the array limit; use ExtractTo.");

    using var ms = new MemoryStream();
    CopyEntry(entry, ms);
    return ms.ToArray();
  }

  /// <summary>
  /// Writes <paramref name="entry" />'s contents into <paramref name="destination" />,
  /// extent by extent. Returns the number of bytes written.
  /// </summary>
  /// <exception cref="InvalidDataException">The entry is damaged; a part may have been written.</exception>
  /// <exception cref="NotSupportedException">The entry is kept on a realtime device.</exception>
  public long ExtractTo(XfsEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    return CopyEntry(entry, destination);
  }

  private long CopyEntry(XfsEntry entry, Stream? destination) {
    if (entry.IsDirectory) return 0;
    try {
      var inode = ReadInode((ulong)entry.InodeNumber);
      if (_problems.TryGetValue(inode.Number, out var problem)) throw Damaged(problem);
      if (inode.Type is not (ModeFile or ModeSymlink)) return 0;
      if (inode.Format == FormatLocal) {
        var fork = inode.DataFork;
        if (inode.Size > (ulong)fork.Length) throw Damaged("it is longer than its inode can hold");
        destination?.Write(fork[..(int)inode.Size]);
      } else if (inode.Type == ModeSymlink)
        destination?.Write(ReadSymlink(inode));
      else if (inode.IsRealtime)
        throw new NotSupportedException($"XFS: the contents of '{entry.Name}' are on a realtime device.");
      else
        CopyFile(inode, destination);
      // The target is read all the same, so that a damaged one is found.
      if (destination == null && inode.Type == ModeSymlink && inode.Format != FormatLocal) _ = ReadSymlink(inode);
      return (long)inode.Size;
    } catch (InvalidDataException ex) {
      throw Damaged($"'{entry.Name}' is damaged: {Reason(ex)}");
    }
  }

  private void CopyFile(Inode inode, Stream? destination) {
    var size = (long)inode.Size;
    var blocks = size / _blockSize + (size % _blockSize == 0 ? 0 : 1);
    var at = 0L;
    var runs = Runs(inode);
    // A file that is all hole owns no block.
    if (runs.Count == 0 && inode.Blocks != 0) throw Damaged($"it has none of its {inode.Blocks} blocks");
    foreach (var run in runs) {
      if (run.Logical >= blocks) break; // set aside past the end of the file
      var start = run.Logical * _blockSize;
      var length = Math.Min(run.Count * _blockSize, size - start);
      if (run.Unwritten) continue;
      var offset = run.Physical * _blockSize;
      if (offset + length > _len)
        throw Damaged($"its block {run.Logical + Math.Max(0, (_len - offset) / _blockSize)} lies past the end of the image");
      if (destination != null) {
        WriteZeros(destination, start - at);
        _img.CopyTo(offset, destination, length);
      }
      at = start + length;
    }

    // A file may end in a hole, too.
    if (destination != null) WriteZeros(destination, size - at);
  }

  /// <summary>The target of a symbolic link that does not fit into its inode.</summary>
  private byte[] ReadSymlink(Inode inode) {
    if (inode.Size is 0 or > MaxSymlinkLength) throw Damaged("its target has an impossible length");
    var target = new byte[(int)inode.Size];
    var at = 0;
    foreach (var run in Runs(inode)) {
      if (at == target.Length) break;
      var room = run.Count * _blockSize;
      if (room > MaxDirectoryBlock || run.Unwritten) throw Damaged("its target is not whole");
      if (run.Physical * _blockSize + room > _len) throw Damaged("its target lies past the end of the image");
      var data = _img.Read(run.Physical * _blockSize, (int)room);
      var header = 0;
      if (_isV5) {
        header = 56;
        CheckBlock(data, run.Physical, inode.Number, crcOffset: 12, ownerOffset: 32, placeOffset: 40, "its target");
        if (U32(data, 0) != SymlinkMagic || U32(data, 4) != at) throw Damaged("its target is not whole");
      }
      var length = Math.Min(target.Length - at, data.Length - header);
      data.AsSpan(header, length).CopyTo(target.AsSpan(at));
      at += length;
    }

    // No path has a zero in it: these blocks are something else.
    return at == target.Length && !target.Contains((byte)0) ? target : throw Damaged("its target is not whole");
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

  /// <summary>Where the contents of a file lie in the image, in the order of the file.</summary>
  /// <remarks>
  /// Nothing for a symbolic link: its blocks start with a header, so that the length of the
  /// target does not say where the unused part of them begins.
  /// </remarks>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  internal IEnumerable<(long Offset, long Length)> Extents(XfsEntry entry) {
    var inode = ReadInode((ulong)entry.InodeNumber);
    return inode.Type != ModeFile || inode.Format == FormatLocal || inode.IsRealtime
      ? []
      : Runs(inode).Select(r => (r.Physical * _blockSize, r.Count * _blockSize));
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => this._img.Dispose();
}
