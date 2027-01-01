using System.Buffers.Binary;
using System.Text;
using Compression.Core.DiskImage;

namespace FileSystem.Nilfs2;

/// <summary>
/// What a NILFS2 driver keeps on a volume: the log in its segments, the newest checkpoint and the
/// files it leads to.
/// </summary>
/// <remarks>
/// <para>Everything is written as a chain of logs. The last block of a log that ends a checkpoint
/// is the super root, with the inodes of three files: the address table, which turns virtual block
/// numbers into places, the checkpoint file, which leads to the inode table, and the usage of the
/// segments.</para>
/// <para>Each log has a checksum over all of its blocks, so no block is used before the log it
/// lies in was found whole.</para>
/// <para>Structures, block maps and the numbering of the address table are converted from the
/// NILFS driver of NetBSD, see <c>THIRD-PARTY-NOTICE.NetBSD.txt</c>.</para>
/// </remarks>
internal sealed class Nilfs2Volume {
  internal const ulong RootInode = 2;
  private const ulong InodeTable = 6;

  private const int SmallestInode = 128, SmallestAddress = 32, SmallestCheckpoint = 192, SmallestUsage = 16;
  private const int CheckpointHeader = 48, UsageHeader = 24, SuperRootHeader = 16;
  private const int SummaryHeader = 64, FileInfoBytes = 24, BlockInfoBytes = 16;
  private const uint SummaryMagic = 0x1EAFFA11;
  private const int PointersInInode = 6, NodeHeader = 8, NodePad = 8;
  private const int HighestLevel = 14;
  private const int MinLogBlocks = 2;

  [Flags]
  private enum LogKind : ushort {
    Begins = 1, Ends = 2, HasSuperRoot = 4, DataOnly = 8,
  }

  /// <summary>One log: a summary, the blocks it describes and, at the end of a checkpoint, a super root.</summary>
  private sealed record Log(long Start, int Blocks, int SummaryBytes, LogKind Kind, ulong Sequence, long NextSegment, ulong Checkpoint, uint Files) {
    public long End => this.Start + this.Blocks;
    public bool? IsSound;
  }

  /// <summary>One copy of the superblock.</summary>
  private sealed record Superblock(long Offset, byte[] Bytes, bool IsSound) {
    private uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(this.Bytes.AsSpan(at));
    private ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(this.Bytes.AsSpan(at));
    private int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(this.Bytes.AsSpan(at));
    public uint Seed => this.U32(0x0C);
    public uint BlockShift => this.U32(0x14);
    public ulong Segments => this.U64(0x18);
    public ulong DeviceSize => this.U64(0x20);
    public ulong FirstBlock => this.U64(0x28);
    public uint BlocksPerSegment => this.U32(0x30);
    public ulong LastCheckpoint => this.U64(0x38);
    public ulong LastLog => this.U64(0x40);
    public ulong LastSequence => this.U64(0x48);
    public bool IsClean => (this.U16(0x74) & 1) != 0;
    public bool HasErrors => (this.U16(0x74) & 2) != 0;
    public int InodeSize => this.U16(0x90);
    public int AddressSize => this.U16(0x92);
    public int CheckpointSize => this.U16(0x94);
    public int UsageSize => this.U16(0x96);
    public ulong IncompatibleFeatures => this.U64(0x110);
  }

  private readonly ImageAccessor _image;
  private readonly Superblock _super;
  private readonly long _segments, _firstBlock, _blocksPerSegment;
  private readonly Dictionary<long, List<Log>> _logs = [];
  private readonly Dictionary<long, byte[]> _blocks = [];
  private readonly Dictionary<ulong, SortedDictionary<long, long>> _flushed = [];
  private readonly Nilfs2Inode _addresses, _checkpoints, _usage, _inodes;
  private readonly Log _last;

  /// <summary>The first thing found to be wrong with the volume, or null.</summary>
  public string? Damage { get; private set; }

  public int BlockSize { get; }

  /// <summary>The checkpoint that is read, the newest one.</summary>
  public ulong Checkpoint { get; }

  /// <summary>Whether files hold data that was flushed after the newest checkpoint.</summary>
  public bool HasFlushedData => this._flushed.Count > 0;

  /// <summary>Whether the last log is not whole: a crash cut it short, or it is damaged.</summary>
  public bool HasUnfinishedLog { get; private set; }

  /// <summary>Finds the newest checkpoint.</summary>
  /// <exception cref="InvalidDataException">There is none that can be read.</exception>
  /// <exception cref="NotSupportedException">The volume uses something this library does not know.</exception>
  public Nilfs2Volume(ImageAccessor image) {
    this._image = image;
    this._super = this.ChooseSuperblock();
    var super = this._super;
    if (super.IncompatibleFeatures != 0) throw new NotSupportedException($"the volume uses features that are not known here (0x{super.IncompatibleFeatures:X})");
    if (super.BlockShift > 6) throw new InvalidDataException("the superblock gives an impossible block size");
    this.BlockSize = 1024 << (int)super.BlockShift;
    if (super.InodeSize < SmallestInode || super.InodeSize > this.BlockSize || super.AddressSize < SmallestAddress || super.AddressSize > this.BlockSize
        || super.CheckpointSize < SmallestCheckpoint || super.CheckpointSize > this.BlockSize || super.UsageSize < SmallestUsage || super.UsageSize > this.BlockSize)
      throw new InvalidDataException("the superblock gives impossible sizes");
    var blocks = super.DeviceSize / (ulong)this.BlockSize;
    if (super.DeviceSize > long.MaxValue || super.BlocksPerSegment < MinLogBlocks || super.Segments == 0 || super.Segments > blocks / super.BlocksPerSegment || super.FirstBlock >= super.BlocksPerSegment)
      throw new InvalidDataException("the superblock gives segments that do not fit the volume");
    (this._segments, this._firstBlock, this._blocksPerSegment) = ((long)super.Segments, (long)super.FirstBlock, super.BlocksPerSegment);
    if (image.Length < (long)super.DeviceSize) this.Note("the image is shorter than its volume");
    if (super.HasErrors) this.Note("the driver has found errors on the volume");

    var root = this._last = this.FindSuperRoot();
    this.Checkpoint = root.Checkpoint;
    var bytes = this.SuperRoot = this.ReadBlock(root.End - 1);
    var length = U16(bytes, 4);
    if (length < SuperRootHeader + 3 * super.InodeSize || length > this.BlockSize || Nilfs2Superblock.Crc32Le(super.Seed, bytes.AsSpan(4, length - 4)) != U32(bytes, 0))
      throw new InvalidDataException("the super root of the newest checkpoint is damaged");
    Nilfs2Inode Inode(ulong number, int index) => new(number, bytes.AsSpan(SuperRootHeader + index * super.InodeSize, SmallestInode).ToArray());
    this._addresses = Inode(3, 0);
    this._checkpoints = Inode(4, 1);
    this._usage = Inode(5, 2);

    var entry = this.TableEntry(this._checkpoints, this.Checkpoint - 1, super.CheckpointSize, CheckpointHeader) ?? throw new InvalidDataException("the newest checkpoint is not recorded");
    if (U64(entry, 24) != this.Checkpoint || (U32(entry, 0) & 2) != 0) throw new InvalidDataException("the newest checkpoint is not recorded");
    this._inodes = new(InodeTable, entry.AsSpan(64, SmallestInode).ToArray());
  }

  /// <summary>Notes the first thing that is wrong with the volume.</summary>
  public void Note(string damage) => this.Damage ??= damage;

  // ── what an edit starts from ───────────────────────────────────────────

  /// <summary>The block that ends the newest checkpoint.</summary>
  public byte[] SuperRoot { get; }

  public Nilfs2Geometry Geometry => new(this.BlockSize, this._firstBlock, this._blocksPerSegment, this._super.InodeSize, this._super.AddressSize, this._super.CheckpointSize, this._super.UsageSize, this._super.Seed);

  /// <summary>The superblock in use, whichever copy it is.</summary>
  public byte[] SuperblockBytes => this._super.Bytes;

  /// <summary>Features that allow reading but no writing by those who do not know them.</summary>
  public ulong ReadOnlyFeatures => U64(this._super.Bytes, 0x108) & ~1ul;

  public Nilfs2Inode Addresses => this._addresses;
  public Nilfs2Inode Checkpoints => this._checkpoints;
  public Nilfs2Inode Usage => this._usage;
  public Nilfs2Inode Inodes => this._inodes;

  /// <summary>Where the newest checkpoint ends, and where the log goes on when its segment is full.</summary>
  public (long End, ulong Sequence, long NextSegment) LogEnd => (this._last.End, this._last.Sequence, this._last.NextSegment);

  /// <summary>The pointers of a file by block number, and those to the blocks of its map.</summary>
  public (SortedDictionary<long, ulong> Blocks, List<ulong> Nodes) MapOf(Nilfs2Inode file) {
    var nodes = new List<ulong>();
    var blocks = new SortedDictionary<long, ulong>();
    foreach (var (logical, pointer) in this.Pointers(file, nodes)) blocks.Add(logical, pointer);
    return (blocks, nodes);
  }

  public byte[] ReadPointer(Nilfs2Inode file, ulong pointer) => this.ReadBlock(this.Translate(file, pointer));

  // ── superblocks ────────────────────────────────────────────────────────

  private Superblock ChooseSuperblock() {
    var first = this.ReadSuperblock(Nilfs2Superblock.PrimaryOffset);
    // The second copy lies at the end of the device, which the image can be longer or shorter than.
    long? told = first is { IsSound: true, DeviceSize: >= 8192 and <= long.MaxValue } ? Nilfs2Superblock.SecondaryOffset((long)first.DeviceSize) : null;
    var second = this.ReadSuperblock(told ?? Nilfs2Superblock.SecondaryOffset(this._image.Length));
    if (first is not { IsSound: true }) this.Note("the first superblock is damaged");
    else if (second is not { IsSound: true }) this.Note("the second superblock is damaged");
    return (first, second) switch {
      ({ IsSound: true } a, { IsSound: true } b) => b.LastCheckpoint > a.LastCheckpoint ? b : a,
      ({ IsSound: true } a, _) => a,
      (_, { IsSound: true } b) => b,
      _ => throw new InvalidDataException("both superblocks are damaged"),
    };
  }

  private Superblock? ReadSuperblock(long offset) {
    if (offset < Nilfs2Superblock.PrimaryOffset || offset + Nilfs2Superblock.Size > this._image.Length) return null;
    var bytes = this._image.Read(offset, Nilfs2Superblock.Size);
    var length = U16(bytes, 8);
    if (U16(bytes, 6) != Nilfs2Superblock.Magic || U32(bytes, 0) < 2) return null;
    if (length is < Nilfs2Superblock.SBytes or > Nilfs2Superblock.Size) return new(offset, bytes, false);
    var copy = bytes.AsSpan(0, length).ToArray();
    copy.AsSpan(0x10, 4).Clear();
    return new(offset, bytes, Nilfs2Superblock.Crc32Le(U32(bytes, 0x0C), copy) == U32(bytes, 0x10));
  }

  // ── logs ───────────────────────────────────────────────────────────────

  private long SegmentOf(long block) => block / this._blocksPerSegment;
  private long StartOf(long segment) => segment == 0 ? this._firstBlock : segment * this._blocksPerSegment;
  private long EndOf(long segment) => (segment + 1) * this._blocksPerSegment;
  private bool IsInSegment(long block) => block >= this._firstBlock && block < this._segments * this._blocksPerSegment;

  /// <summary>Reads the summary of the log that starts at a block, or returns null when none does.</summary>
  private Log? LogAt(long block) {
    if (!this.IsInSegment(block)) return null;
    var head = this._image.Read(block * this.BlockSize, SummaryHeader);
    if (head.Length < SummaryHeader || U32(head, 8) != SummaryMagic) return null;
    var (blocks, summary) = (U32(head, 40), U32(head, 48));
    if (blocks < MinLogBlocks || block + blocks > this.EndOf(this.SegmentOf(block)) || U16(head, 12) < SummaryHeader || summary < U16(head, 12) || summary > (blocks - 1) * (long)this.BlockSize) return null;
    if (this.Checksum(block * this.BlockSize + 8, summary - 8) != U32(head, 4)) return null;
    return new(block, (int)blocks, (int)summary, (LogKind)U16(head, 14), U64(head, 16), (long)U64(head, 32), U64(head, 56), U32(head, 44));
  }

  private bool IsSound(Log log) => log.IsSound ??= this.Checksum(log.Start * this.BlockSize + 4, (long)log.Blocks * this.BlockSize - 4) == this._image.ReadUInt32(log.Start * this.BlockSize);

  /// <summary>The checksum of a part of the image, or null when the image ends before it.</summary>
  private uint? Checksum(long offset, long length) {
    if (offset + length > this._image.Length) return null;
    var crc = this._super.Seed;
    while (length > 0) {
      var piece = this._image.Read(offset, (int)Math.Min(length, 1 << 16));
      crc = Nilfs2Superblock.Crc32Le(crc, piece);
      offset += piece.Length;
      length -= piece.Length;
    }
    return crc;
  }

  /// <summary>
  /// Follows the logs from where the superblock points to the last one that ends a checkpoint. The
  /// superblock is only renewed now and then, so this is where changes after it are found.
  /// </summary>
  private Log FindSuperRoot() {
    Log? found = null;
    var flushed = new List<Log>();
    var (at, sequence) = ((long)Math.Min(this._super.LastLog, long.MaxValue), this._super.LastSequence);
    if (!this.IsInSegment(at)) throw new InvalidDataException("the superblock does not lead to a log");
    var following = 0L;
    for (var log = this.LogAt(at); ; log = this.LogAt(at)) {
      if (log?.Sequence != sequence) log = null;
      if (log == null || !this.IsSound(log)) {
        // The end, as a rule, or a write that a crash cut short; but not when the log goes on behind it.
        var later = this.LaterLog(at, sequence, log?.NextSegment ?? following);
        if (later == null) {
          this.HasUnfinishedLog = log != null && found != null;
          if (((log?.End ?? at + 1) * this.BlockSize) > this._image.Length) found = null; // cut off, and what is gone was newer
          break;
        }
        if (log != null || this.SegmentOf(later.Start) == this.SegmentOf(at)) this.Note($"the log at block {at:N0} is damaged");
        // Without a newer super root, the files of an older checkpoint would pass for the newest.
        if (log == null || log.Kind.HasFlag(LogKind.HasSuperRoot)) found = null;
        log = later;
        flushed.Clear();
      }

      if (log.Kind.HasFlag(LogKind.HasSuperRoot)) {
        found = log;
        flushed.Clear();
      } else if (log.Kind.HasFlag(LogKind.DataOnly)) {
        flushed.Add(log);
      }
      (at, sequence, following) = (log.End, log.Sequence, log.NextSegment);
      if (this.EndOf(this.SegmentOf(log.Start)) - at >= MinLogBlocks) continue;
      (at, sequence) = (following, sequence + 1);
      if (at <= 0) break;
    }
    if (found == null) throw new InvalidDataException("the newest checkpoint is damaged");
    if (!this._super.IsClean) this.Replay(flushed);
    return found;
  }

  /// <summary>The next whole log of the same run behind a block that should have started one.</summary>
  private Log? LaterLog(long at, ulong sequence, long nextSegment) {
    for (var block = at + 1; block < this.EndOf(this.SegmentOf(at)); ++block)
      if (this.LogAt(block) is { } log && log.Sequence == sequence && this.IsSound(log)) return log;
    return nextSegment > 0 && this.LogAt(nextSegment) is { } first && first.Sequence == sequence + 1 && this.IsSound(first) ? first : null;
  }

  /// <summary>
  /// Takes over what <c>fdatasync</c> wrote after the newest checkpoint: data of files whose inode
  /// did not change. A run of logs that was not finished is left out, as the driver leaves it out.
  /// </summary>
  private void Replay(List<Log> logs) {
    var pending = new List<(ulong Inode, long Logical, long Physical)>();
    foreach (var log in logs) {
      if (log.Kind.HasFlag(LogKind.Begins)) pending.Clear();
      var at = (long)this._image.ReadUInt16(log.Start * this.BlockSize + 12);
      var physical = log.Start + (log.SummaryBytes + this.BlockSize - 1) / this.BlockSize;
      ReadOnlySpan<byte> Next(int length) { // no record goes across the end of a block
        if (at % this.BlockSize + length > this.BlockSize) at += this.BlockSize - at % this.BlockSize;
        if (at + length > log.SummaryBytes) throw new InvalidDataException($"the log at block {log.Start:N0} does not list its blocks");
        at += length;
        return this._image.Read(log.Start * this.BlockSize + at - length, length);
      }
      for (var file = 0u; file < log.Files; ++file) {
        var info = Next(FileInfoBytes);
        var (inode, blocks, data) = (U64(info, 0), U32(info, 16), U32(info, 20));
        for (var i = 0u; i < data; ++i) pending.Add((inode, (long)U64(Next(BlockInfoBytes), 8), physical + i));
        if (blocks != data) throw new InvalidDataException($"the log at block {log.Start:N0} does not list its blocks");
        physical += blocks;
      }
      if (!log.Kind.HasFlag(LogKind.Ends)) continue;
      foreach (var (inode, logical, place) in pending) {
        if (!this._flushed.TryGetValue(inode, out var file)) this._flushed.Add(inode, file = []);
        file[logical] = place;
      }
      pending.Clear();
    }
  }

  /// <summary>The logs of a segment that follow one another, from its start.</summary>
  private List<Log> LogsOf(long segment) {
    if (this._logs.TryGetValue(segment, out var logs)) return logs;
    logs = [];
    ulong? sequence = null;
    for (var at = this.StartOf(segment); at < this.EndOf(segment);) {
      if (this.LogAt(at) is { } log && (sequence == null || log.Sequence >= sequence)) {
        // What a segment held before it was used again has a lower number.
        if (sequence < log.Sequence) logs.Clear();
        sequence = log.Sequence;
        logs.Add(log);
        at = log.End;
      } else {
        ++at; // the end, or a damaged summary with whole logs behind it
      }
    }
    this._logs.Add(segment, logs);
    return logs;
  }

  /// <summary>Throws unless a block lies in a log whose checksum is right. Returns where that log ends.</summary>
  private long RequireSound(long block) {
    if (!this.IsInSegment(block)) throw new InvalidDataException("it lies outside the volume");
    if ((block + 1) * this.BlockSize > this._image.Length) throw new InvalidDataException("it lies past the end of the image");
    var log = this.LogsOf(this.SegmentOf(block)).Find(l => l.Start <= block && block < l.End);
    if (log == null || !this.IsSound(log)) throw new InvalidDataException($"block {block:N0} is in a part of the log that is damaged");
    return log.End;
  }

  /// <summary>Checks the logs of every segment in use, those of earlier checkpoints too.</summary>
  public void VerifyLogs() {
    for (var segment = 0L; segment < this._segments; ++segment) {
      var (used, _) = this.UsageOf(segment);
      if (used == 0) continue;
      var at = this.StartOf(segment);
      var end = at + used;
      foreach (var log in this.LogsOf(segment)) {
        if (at >= end || log.Start != at || !this.IsSound(log)) break;
        at = log.End;
      }
      if (at < end) this.Note($"the log at block {at:N0} is damaged");
    }
  }

  // ── blocks and maps ────────────────────────────────────────────────────

  private byte[] ReadBlock(long block) {
    if (this._blocks.TryGetValue(block, out var bytes)) return bytes;
    this.RequireSound(block);
    if (this._blocks.Count >= 4096) this._blocks.Clear();
    bytes = this._image.Read(block * this.BlockSize, this.BlockSize);
    this._blocks.Add(block, bytes);
    return bytes;
  }

  /// <summary>Copies a run of blocks, or the start of it.</summary>
  public void CopyTo(long block, long length, Stream destination) => this._image.CopyTo(block * this.BlockSize, destination, length);

  /// <summary>Where a block of a file lies; the pointers of the address table itself are places already.</summary>
  private long Translate(Nilfs2Inode file, ulong pointer) {
    if (ReferenceEquals(file, this._addresses)) return pointer <= long.MaxValue ? (long)pointer : -1;
    var entry = this.PooledEntry(this._addresses, pointer, this._super.AddressSize);
    return entry != null && U64(entry, 0) is > 0 and <= long.MaxValue and var place ? (long)place : throw new InvalidDataException("one of its blocks has no address");
  }

  private (int Level, int Count, int Keys, int Pointers) ReadNode(ReadOnlySpan<byte> node, bool isRoot, int? level) {
    var start = isRoot ? NodeHeader : NodeHeader + NodePad;
    var room = (node.Length - start) / 16;
    var count = U16(node, 2);
    if (node[1] is < 1 or >= HighestLevel || level != null && node[1] != level || (node[0] & 1) != 0 != isRoot || count > room || count == 0 && !isRoot)
      throw new InvalidDataException("its block map is damaged");
    return (node[1], count, start, start + room * 8);
  }

  /// <summary>Finds one block of a file of the volume itself, or null when it was never written.</summary>
  private byte[]? ReadMapped(Nilfs2Inode file, long key) {
    var map = file.Map;
    ulong pointer;
    if ((map[0] & 1) == 0) {
      pointer = key < PointersInInode ? U64(map, (int)(1 + key) * 8) : 0;
      return pointer == 0 ? null : this.ReadBlock(this.Translate(file, pointer));
    }
    var node = map;
    for (int? level = null; ;) {
      var shape = this.ReadNode(node, level == null, level);
      var child = -1;
      for (int low = 0, high = shape.Count - 1; low <= high;) {
        var middle = (low + high) / 2;
        if (U64(node, shape.Keys + middle * 8) <= (ulong)key) (child, low) = (middle, middle + 1);
        else high = middle - 1;
      }
      if (child < 0 || shape.Level == 1 && U64(node, shape.Keys + child * 8) != (ulong)key) return null;
      node = this.ReadBlock(this.Translate(file, U64(node, shape.Pointers + child * 8)));
      if (shape.Level == 1) return node;
      level = shape.Level - 1;
    }
  }

  /// <summary>The pointers of a file in order, as its map lists them, and those to the blocks of the map.</summary>
  private IEnumerable<(long Logical, ulong Pointer)> Pointers(Nilfs2Inode file, List<ulong>? nodes) {
    if ((file.Map[0] & 1) == 0) {
      for (var i = 0; i < PointersInInode; ++i)
        if (U64(file.Map, (1 + i) * 8) is not 0 and var direct) yield return (i, direct);
      yield break;
    }
    var last = -1L;
    var pending = new Stack<(byte[] Node, int Level, int Count, int Keys, int Pointers, int Next)>();
    void Push(byte[] node, int? level) {
      var shape = this.ReadNode(node, level == null, level);
      pending.Push((node, shape.Level, shape.Count, shape.Keys, shape.Pointers, 0));
    }
    Push(file.Map, null);
    while (pending.TryPop(out var top)) {
      if (top.Next >= top.Count) continue;
      pending.Push(top with { Next = top.Next + 1 });
      var pointer = U64(top.Node, top.Pointers + top.Next * 8);
      if (top.Level > 1) {
        nodes?.Add(pointer);
        Push(this.ReadPointer(file, pointer), top.Level - 1);
        continue;
      }
      var key = U64(top.Node, top.Keys + top.Next * 8);
      if (key > long.MaxValue / (ulong)this.BlockSize || (long)key <= last) throw new InvalidDataException("its block map is damaged");
      last = (long)key;
      yield return (last, pointer);
    }
  }

  /// <summary>The runs of blocks a file is made of; what no run covers is a hole.</summary>
  public List<Nilfs2Run> Runs(Nilfs2Inode file) {
    var runs = new List<Nilfs2Run>();
    void Add(long logical, long physical) {
      if (runs.Count > 0 && runs[^1] is var last && last.Logical + last.Count == logical && last.Physical + last.Count == physical) runs[^1] = last with { Count = last.Count + 1 };
      else runs.Add(new(logical, physical, 1));
    }
    var blocks = this.Pointers(file, null).Select(b => (b.Logical, Physical: this.Translate(file, b.Pointer)));
    if (this._flushed.TryGetValue(file.Number, out var flushed))
      blocks = blocks.Where(b => !flushed.ContainsKey(b.Logical)).Concat(flushed.Select(f => (f.Key, f.Value))).OrderBy(b => b.Item1);
    foreach (var (logical, physical) in blocks) Add(logical, physical);
    return runs;
  }

  /// <summary>Throws unless every block of a run lies in a log whose checksum is right.</summary>
  public void RequireSound(Nilfs2Run run) {
    for (var block = run.Physical; block < run.Physical + run.Count;) block = this.RequireSound(block);
  }

  // ── tables ─────────────────────────────────────────────────────────────

  /// <summary>An entry of a file that is a header and then a plain table.</summary>
  private byte[]? TableEntry(Nilfs2Inode file, ulong index, int size, int header) {
    var perBlock = (ulong)(this.BlockSize / size);
    index += (ulong)((header + size - 1) / size);
    if (index / perBlock > long.MaxValue) return null;
    return this.ReadMapped(file, (long)(index / perBlock))?.AsSpan((int)(index % perBlock) * size, size).ToArray();
  }

  /// <summary>
  /// An entry of a file that is cut into groups. A block counts the free entries of many groups;
  /// each group is a block that marks which entries are taken, and the entries.
  /// </summary>
  private byte[]? PooledEntry(Nilfs2Inode file, ulong index, int size) {
    var perBlock = (ulong)(this.BlockSize / size);
    var perGroup = (ulong)this.BlockSize * 8;
    var blocksPerGroup = (perGroup - 1) / perBlock + 2;
    var groupsPerDescription = (ulong)this.BlockSize / 4;
    var (group, inGroup) = (index / perGroup, index % perGroup);
    var bitmap = group / groupsPerDescription * (groupsPerDescription * blocksPerGroup + 1) + 1 + group % groupsPerDescription * blocksPerGroup;
    if (this.ReadMapped(file, (long)bitmap) is not { } marks || (marks[inGroup / 8] >> (int)(inGroup % 8) & 1) == 0) return null;
    return this.ReadMapped(file, (long)(bitmap + 1 + inGroup / perBlock))?.AsSpan((int)(inGroup % perBlock) * size, size).ToArray();
  }

  /// <summary>Reads the inode of a file, folder or link.</summary>
  public Nilfs2Inode ReadInode(ulong number)
    => new(number, this.PooledEntry(this._inodes, number, this._super.InodeSize) is { } bytes && U16(bytes, 50) > 0 ? bytes
      : throw new InvalidDataException("its inode is not in use"));

  /// <summary>How many blocks of a segment are in use, and whether it is free.</summary>
  private (long Blocks, bool IsFree) UsageOf(long segment) {
    var entry = this.TableEntry(this._usage, (ulong)segment, this._super.UsageSize, UsageHeader);
    if (entry == null) return (0, true);
    var used = U32(entry, 8);
    if (used > this.EndOf(segment) - this.StartOf(segment)) throw new InvalidDataException($"segment {segment:N0} counts more blocks than it has");
    return (used, U32(entry, 12) == 0);
  }

  // ── folders ────────────────────────────────────────────────────────────

  /// <summary>Reads the names in a folder; what cannot be read is noted.</summary>
  public List<(string Name, ulong Inode)> ReadFolder(Nilfs2Inode folder, string path) {
    var names = new List<(string, ulong)>();
    void Damaged(string why) => this.Note($"the folder '{(path.Length == 0 ? "/" : path)}' is damaged: {why}");
    var next = 0L;
    try {
      foreach (var run in this.Runs(folder))
        for (var i = 0; i < run.Count && (run.Logical + i) * this.BlockSize < folder.Size; ++i) {
          if (run.Logical + i != next++) throw new InvalidDataException("a part of it is missing");
          byte[] block;
          try {
            block = this.ReadBlock(run.Physical + i);
          } catch (InvalidDataException e) {
            Damaged(e.Message);
            continue;
          }
          for (var at = 0; at < block.Length;) {
            var length = at + 12 <= block.Length ? U16(block, at + 8) : 0;
            if (length == ushort.MaxValue) length++; // a block of 64 KiB with one name
            if (length < 12 || length % 8 != 0 || at + length > block.Length || block[at + 10] > length - 12) throw new InvalidDataException("its names do not follow one another");
            var inode = U64(block, at);
            var name = block.AsSpan(at + 12, block[at + 10]);
            at += length;
            if (inode == 0 || name.SequenceEqual("."u8) || name.SequenceEqual(".."u8)) continue;
            if (name.IsEmpty || name.ContainsAny((byte)0, (byte)'/')) throw new InvalidDataException("it has an impossible name");
            names.Add((Encoding.UTF8.GetString(name), inode));
          }
        }
      if (next * this.BlockSize < folder.Size) throw new InvalidDataException("a part of it is missing");
    } catch (InvalidDataException e) {
      Damaged(e.Message);
    }
    return names;
  }

  // ── what is in use ─────────────────────────────────────────────────────

  /// <summary>
  /// The parts of the image that hold something: the superblocks, and the part of each segment that
  /// logs fill. Earlier checkpoints and snapshots live there too.
  /// </summary>
  public List<(long Offset, long Length)> UsedParts() {
    var parts = new List<(long Offset, long Length)> { (0, this._firstBlock * this.BlockSize) };
    for (var segment = 0L; segment < this._segments; ++segment) {
      var (used, isFree) = this.UsageOf(segment);
      if (!isFree && used > 0) parts.Add((this.StartOf(segment) * this.BlockSize, used * this.BlockSize));
    }
    // Volumes of this library had the second superblock inside their last segment once.
    var second = Nilfs2Superblock.SecondaryOffset((long)this._super.DeviceSize);
    var last = parts[^1].Offset + parts[^1].Length;
    if (last < this._image.Length) parts.Add((Math.Max(second, last), this._image.Length - Math.Max(second, last)));
    return parts;
  }

  private static int U16(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);
  private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
  private static ulong U64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);
}

/// <summary>Neighbouring blocks of a file that are neighbours on the volume too.</summary>
internal readonly record struct Nilfs2Run(long Logical, long Physical, long Count);

/// <summary>The inode of a file, as it is on the volume.</summary>
internal sealed class Nilfs2Inode(ulong number, byte[] bytes) {
  private const int KindMask = 0xF000, Folder = 0x4000, File = 0x8000, Link = 0xA000;

  public ulong Number => number;

  /// <summary>The inode without what a later driver may have put behind it.</summary>
  public ReadOnlySpan<byte> Bytes => bytes.AsSpan(0, 128);
  public long Size { get; } = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8));
  public long Modified { get; } = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24));
  private int Kind { get; } = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(48)) & KindMask;
  public bool IsFolder => this.Kind == Folder;
  public bool HasContent => this.Kind is File or Link;

  /// <summary>Pointers to blocks, or the root of a tree of them.</summary>
  public byte[] Map { get; } = bytes.AsSpan(56, 56).ToArray();
}
